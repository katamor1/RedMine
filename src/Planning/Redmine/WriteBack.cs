using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Planning.Redmine;

public sealed record TicketState(int Id, int ProjectId, int StatusId, int? Progress, int? WorkerId,
    DateOnly? Start, DateOnly? Due, decimal? Planned, DateTimeOffset UpdatedOn)
{
    public static TicketState From(RemoteIssue issue) => new(issue.Id, issue.ProjectId, issue.StatusId,
        issue.Progress, issue.WorkerId, issue.Start, issue.Due, issue.Planned, issue.UpdatedOn ??
        throw new InvalidOperationException($"#{issue.Id} の更新日時を取得できません。再同期してください。"));
}

public sealed record TicketChange(TicketState Before, TicketState After);
public sealed record WriteScope(RedmineReader Reader, ReadScope Scope, RedmineData Snapshot);
public enum WriteState { Pending, Sending, Applied, Unchanged, Restoring, Restored, Uncertain }
public sealed record WriteEntry(TicketChange Change, WriteState State = WriteState.Pending,
    TicketState? Verified = null, DateTimeOffset? CheckedAt = null);
public sealed record BatchReceipt(int Version, string Source, DateTimeOffset Started, DateTimeOffset LastAction,
    WriteEntry[] Entries, bool Success, string Message)
{
    [JsonIgnore] public bool NeedsReview => Entries.Any(e => e.State is WriteState.Uncertain or WriteState.Sending or WriteState.Restoring);
    [JsonIgnore] public bool CanUndo => !NeedsReview && Entries.Any(e => e.State == WriteState.Applied);
    [JsonIgnore] public string Revision => WriteBack.Revision(this);
}

// A store-and-forward journal, not a server transaction. We never replay a PUT
// after a lost response. Interrupted changes must be checked against Redmine.
public static class WriteBack
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<WriteState>(allowIntegerValues: false) }
    };

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string ServerId(Uri root) => Hash(Encoding.UTF8.GetBytes(root.AbsoluteUri.TrimEnd('/')));
    private static string Source(ITicketGateway gateway) => gateway is RedmineWriter w ? ServerId(w.Root) : "simulation";
    internal static string Revision(BatchReceipt data) => Hash(JsonSerializer.SerializeToUtf8Bytes(data, Json));

    public static BatchReceipt Read(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 32 * 1024 * 1024) throw new InvalidDataException("履歴ファイルが大きすぎます。");
            var r = JsonSerializer.Deserialize<BatchReceipt>(file, Json);
            if (r == null || r.Version != 1 || r.Entries.Length == 0 ||
                r.Entries.Any(e => e == null || !Valid(e.Change) ||
                    (e.State is WriteState.Applied or WriteState.Restoring or WriteState.Restored &&
                     (e.Verified is not { } v || v.UpdatedOn == default ||
                        v with { UpdatedOn = e.Change.Before.UpdatedOn } !=
                            (e.State == WriteState.Restored ? e.Change.Before : e.Change.After)))) ||
                r.Entries.Select(e => e.Change.Before.Id).Distinct().Count() != r.Entries.Length)
                throw new InvalidDataException("履歴の内容を確認できません。");
            return r;
        }
        catch (JsonException) { throw new InvalidDataException("更新履歴の形式が不正です。"); }
    }

    private static bool Valid(TicketChange? change) => change is { Before: { } a, After: { } b } && a != b &&
        RedmineWriter.Valid(a) && RedmineWriter.Valid(b) &&
        a with { WorkerId = b.WorkerId, Start = b.Start, Due = b.Due, Planned = b.Planned } == b;

    // Replace a complete file on the same volume. An unsuccessful first save
    // must fail before the first request, not after a server-side edit.
    private static void Save(string path, BatchReceipt data, bool replace)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data, Json);
                stream.Flush(true);
            }
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }

    public static Task<BatchReceipt> ApplyAsync(ITicketGateway gateway, TicketChange[] changes, string path,
        CancellationToken token, WriteScope? scope = null) =>
        Run(gateway, changes ?? throw new ArgumentNullException(nameof(changes)), path, token, null, scope);

    public static Task<BatchReceipt> UndoAsync(ITicketGateway gateway, string path, CancellationToken token,
        string? expectedRevision = null, WriteScope? scope = null) => Run(gateway, null, path, token, expectedRevision, scope);

    private static async Task<BatchReceipt> Run(ITicketGateway gateway, TicketChange[]? changes, string path,
        CancellationToken token, string? expectedRevision, WriteScope? scope)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var source = Source(gateway);
        var now = DateTimeOffset.UtcNow;
        var undo = changes == null;
        var action = undo ? "復旧" : "反映";
        var receipt = new BatchReceipt(1, source, now, now, [], false, "");
        bool initialized = false;
        try
        {
            path = Path.GetFullPath(path);
            using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            if (changes != null)
            {
                if (changes.Length == 0 || changes.Any(c => !Valid(c)) ||
                    changes.Select(c => c.Before.Id).Distinct().Count() != changes.Length)
                    return receipt with { Message = "反映するチケットの項目・重複・日程を確認してください。" };
                receipt = receipt with { Entries = changes.Select(c => new WriteEntry(c)).ToArray(), Message = "更新前の照合中" };
                Save(path, receipt, false);
            }
            else
            {
                var stored = Read(path);
                if (stored.Source != source || expectedRevision != null && stored.Revision != expectedRevision)
                    return receipt with { Message = "接続先または確認した履歴が一致しません。復旧を中止しました。" };
                if (!stored.CanUndo)
                    return stored with { Success = false, Message = "復旧可能な変更がないか、結果の確認が必要です。" };
                receipt = stored with { Success = false, Message = "復旧前の照合中", LastAction = now };
                Save(path, receipt, true);
            }
            initialized = true;
            var entries = receipt.Entries;
            var order = Enumerable.Range(0, entries.Length);
            if (undo) order = order.Reverse().Where(i => entries[i].State == WriteState.Applied);
            var work = order.Select(i =>
            {
                var item = entries[i];
                var expected = undo ? item.Verified! : item.Change.Before;
                var target = undo ? item.Change.Before with { UpdatedOn = expected.UpdatedOn } : item.Change.After;
                return (Index: i, Before: expected, After: target);
            }).ToArray();
            int done = 0;
            BatchReceipt Finish(string message, bool success = false)
            {
                receipt = receipt with { Message = $"{action} {done}/{work.Length}件　{message}", Success = success,
                    LastAction = DateTimeOffset.UtcNow };
                Save(path, receipt, true);
                return receipt;
            }
            int id = 0;
            try
            {
                if (scope != null)
                {
                    var latest = await scope.Reader.ReadAsync(scope.Scope, token).ConfigureAwait(false);
                    var tickets = latest.Issues.ToDictionary(i => i.Id);
                    if (!TransferSelection.IsCurrent(scope.Snapshot, latest) ||
                        work.Any(w => !tickets.TryGetValue(w.Before.Id, out var i) || TicketState.From(i) != w.Before))
                        return Finish("チケット・実績・関連・納期に変更があります。送信せず停止しました。");
                }
                // Do not start the batch if any target is already stale.
                foreach (var step in work)
                {
                    id = step.Before.Id;
                    token.ThrowIfCancellationRequested();
                    if (await gateway.ReadAsync(id, token).ConfigureAwait(false) != step.Before)
                        return Finish($"#{id} が同期時または反映直後の状態と異なります。送信せず中止しました。");
                }
                foreach (var step in work)
                {
                    id = step.Before.Id;
                    int index = step.Index;
                    token.ThrowIfCancellationRequested();
                    if (await gateway.ReadAsync(id, token).ConfigureAwait(false) != step.Before)
                        return Finish($"#{id} の更新直前に競合しました。以降の処理を止めました。");
                    token.ThrowIfCancellationRequested();
                    var previous = entries[index];
                    entries[index] = previous with { State = undo ? WriteState.Restoring : WriteState.Sending };
                    Save(path, receipt, true);
                    bool acknowledged = false;
                    string? failure = null;
                    try
                    {
                        await gateway.PutAsync(step.Before, step.After, token).ConfigureAwait(false);
                        acknowledged = true;
                    }
                    catch (Exception ex) { failure = SafeError(ex); }

                    // Even after cancellation, reconcile a possibly committed change once.
                    TicketState? actual = null;
                    using var verify = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    try { actual = await gateway.ReadAsync(id, verify.Token).ConfigureAwait(false); }
                    catch (Exception ex) { failure ??= SafeError(ex); }
                    if (acknowledged && actual is { UpdatedOn: var update } && update != default &&
                        actual == step.After with { UpdatedOn = update })
                    {
                        entries[index] = previous with { State = undo ? WriteState.Restored : WriteState.Applied,
                            Verified = actual, CheckedAt = DateTimeOffset.UtcNow };
                        done++;
                        Save(path, receipt, true);
                        continue;
                    }
                    bool unchanged = actual == step.Before;
                    entries[index] = previous with
                    {
                        State = unchanged ? (undo ? WriteState.Applied : WriteState.Unchanged) : WriteState.Uncertain,
                        CheckedAt = DateTimeOffset.UtcNow
                    };
                    string result = unchanged ? "変更されていません。" : "結果が不明です。Redmineで内容を照合してください。";
                    return Finish($"#{id} {failure ?? "更新結果が一致しません。"} {result} 後続は停止しました。");
                }
                // Updating a predecessor can also move a successor on the server.
                if (work.Length > 1)
                {
                    foreach (var step in work)
                    {
                        id = step.Before.Id;
                        if (await gateway.ReadAsync(id, token).ConfigureAwait(false) != entries[step.Index].Verified)
                        {
                            entries[step.Index] = entries[step.Index] with { State = WriteState.Uncertain };
                            return Finish($"#{id} が反映後に変化しました。連動変更や他の更新を確認してください。");
                        }
                    }
                }
                if (scope != null)
                {
                    var after = await scope.Reader.ReadAsync(scope.Scope, token).ConfigureAwait(false);
                    var expected = work.ToDictionary(w => w.Before.Id, w => entries[w.Index].Verified!);
                    if (!TransferSelection.MatchesAfter(scope.Snapshot, after, expected))
                        return Finish("選択内容以外にも変更があります。再同期し、後続・親チケットや実績を確認してください。");
                }
                return Finish("全件の更新後の値を確認しました。", true);
            }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
            {
                return Finish((id > 0 ? $"#{id} " : "") + SafeError(ex) + " 以降の処理を中止しました。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return receipt with { Success = false, Message = initialized
                ? "履歴の保存に失敗したため停止しました。Redmineで更新状況を確認してください。"
                : "更新履歴を読み書きできません。重複、使用中、保存先の権限や形式を確認してください。" };
        }
    }

    private static string SafeError(Exception ex) => ex switch
    {
        OperationCanceledException => "操作が中止されたか、応答がタイムアウトしました。",
        InvalidDataException => "Redmineの応答、編集権限、入力値を確認してください。",
        _ => "通信または更新に失敗しました。"
    };
}
