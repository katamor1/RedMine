using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Planning.Redmine;

public sealed record NewIssue(int Number, string Subject, int TrackerId, int WorkerId,
    DateOnly Start, DateOnly Due, decimal Standard, decimal Planned, string Skill, int[] Predecessors);
public sealed record WbsBatch(int ProjectId, string Subject, int TrackerId, NewIssue[] Issues,
    int? StandardFieldId = null, int? SkillFieldId = null)
{
    public bool Single { get; init; }
    public int? UrgentPriorityId { get; init; }
}
public sealed record WbsReceipt(bool Success, bool Attempted, int? ParentId,
    Dictionary<int,int> IssueIds, int Relations, string Message);

/// <summary>Creates one reviewed WBS. Every POST is sent at most once. A receipt
/// lists acknowledged IDs even if a later request fails or its outcome is unknown.</summary>
public static class WbsPublisher
{
    // Serialize concurrent submissions from this process so the second preflight
    // sees tickets created by the first. Redmine has no multi-request transaction.
    private static readonly SemaphoreSlim Gate = new(1,1);
    private sealed class PostFailure(HttpStatusCode status) : Exception
    {
        internal HttpStatusCode Status { get; } = status;
    }

    public static async Task<WbsReceipt> PublishAsync(Uri root, string apiKey, ReadScope scope,
        RedmineData snapshot, WbsBatch batch, CancellationToken token = default,
        Func<HttpMessageHandler>? handler = null)
    {
        var ids = new Dictionary<int,int>();
        int? parent = null;
        var links = new HashSet<(int From, int To)>();
        bool locked = false, attempted = false;
        string stage = "作成前の照合";
        WbsReceipt Stop(string reason) => new(false,attempted,parent,ids,links.Count,
            $"{stage}で停止しました。{reason}" + (attempted
                ? " 作成済みの可能性があります。自動再送や削除は行いません。再同期して件名とIDを確認してください。"
                : " 作成要求は送信していません。"));

        try
        {
            token.ThrowIfCancellationRequested();
            // Freeze all writable collections before awaiting network I/O.
            scope = new([..scope.ProjectIds],scope.VersionIds?.ToDictionary(),scope.FieldIds?.ToArray());
            batch = batch with { Issues = batch.Issues.Select(i => i with { Predecessors = [..i.Predecessors] }).ToArray() };
            if (Invalid(scope,batch) is { } error) return Stop(error);
            await Gate.WaitAsync(token).ConfigureAwait(false);
            locked = true;
            using var reader = new RedmineReader(root,apiKey,handler?.Invoke());
            var before = await reader.ReadAsync(scope,token).ConfigureAwait(false);
            if (!TransferSelection.IsCurrent(snapshot,before))
                return Stop("同期後にチケット・実績・先行関係・納期などが変わりました。再同期してください。");
            var subjects = batch.Issues.Select(i => i.Subject).Append(batch.Subject).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (before.Issues.Any(i => i.ProjectId == batch.ProjectId && subjects.Contains(i.Subject.Trim())))
                return Stop("対象案件に同じ件名があります。以前の作成結果を確認してください。");

            using var client = RedmineHttp.CreateClient(root,apiKey,handler?.Invoke());
            var issued = before.Issues.Select(i => i.Id).ToHashSet();
            async Task<int> CreateAsync(object issue)
            {
                token.ThrowIfCancellationRequested();
                attempted = true;
                using var response = await PostAsync(client,"issues.json",new { issue },token).ConfigureAwait(false);
                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream,new() { AllowDuplicateProperties = false },token)
                    .ConfigureAwait(false);
                int id = doc.RootElement.GetProperty("issue").GetProperty("id").GetInt32();
                if (id <= 0 || !issued.Add(id)) throw new InvalidDataException();
                return id;
            }

            if (!batch.Single)
            {
                stage = "親チケットの作成";
                parent = await CreateAsync(new { project_id = batch.ProjectId, tracker_id = batch.TrackerId,
                    subject = batch.Subject }).ConfigureAwait(false);
            }
            foreach (var item in batch.Issues)
            {
                stage = $"工程 {item.Number} の作成";
                var row = new Dictionary<string,object>
                {
                    ["project_id"] = batch.ProjectId, ["tracker_id"] = item.TrackerId,
                    ["subject"] = item.Subject, ["assigned_to_id"] = item.WorkerId,
                    ["start_date"] = item.Start, ["due_date"] = item.Due, ["estimated_hours"] = item.Planned
                };
                if (parent.HasValue) row["parent_issue_id"] = parent.Value;
                if (batch.UrgentPriorityId is int priority) row["priority_id"] = priority;
                var fields = new List<object>();
                if (batch.StandardFieldId is int standard)
                    fields.Add(new { id = standard, value = item.Standard.ToString(CultureInfo.InvariantCulture) });
                if (batch.SkillFieldId is int skill) fields.Add(new { id = skill, value = item.Skill });
                if (fields.Count > 0) row["custom_fields"] = fields;
                ids.Add(item.Number,await CreateAsync(row).ConfigureAwait(false));
            }

            // Only link newly created tickets after verifying that the returned
            // IDs refer to the intended project, parent, dates and assignees.
            stage = batch.Single ? "チケットの照合" : "親子チケットの照合";
            var actual = await reader.ReadAsync(scope,token).ConfigureAwait(false);
            if (!Matches(before,actual,batch,parent,ids,links))
                return Stop("親子関係・担当・日程・工数または取得範囲の情報が一致しません。");
            foreach (var item in batch.Issues)
            foreach (int predecessor in item.Predecessors)
            {
                stage = $"先行関係 {predecessor} → {item.Number} の作成";
                int from = ids[predecessor], to = ids[item.Number];
                var relation = new { issue_to_id = to, relation_type = "precedes", delay = 0 };
                using var response = await PostAsync(client,$"issues/{from}/relations.json",new { relation },token)
                    .ConfigureAwait(false);
                links.Add((from,to));
            }
            if (links.Count > 0)
            {
                stage = "先行関係と最終日程の照合";
                actual = await reader.ReadAsync(scope,token).ConfigureAwait(false);
                if (!Matches(before,actual,batch,parent,ids,links))
                    return Stop("作成結果が一致しません。先行関係・日程の連動変更や他の更新を確認してください。");
            }
            return new(true,true,parent,ids,links.Count,batch.Single ?
                $"チケット #{ids.Values.Single()} の作成を確認しました。再同期してください。" :
                $"親 #{parent}、工程 {ids.Count}件、先行関係 {links.Count}件の作成を確認しました。再同期してください。");
        }
        catch (OperationCanceledException) { return Stop("操作の中止またはタイムアウトです。"); }
        catch (PostFailure ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            { return Stop("認証とチケット・子チケット・関連の作成権限を確認してください。"); }
        catch (PostFailure ex)
            { return Stop($"Redmine が HTTP {(int)ex.Status} を返しました。トラッカー・担当者・必須項目を確認してください。"); }
        catch (Exception)
            { return Stop("接続設定・権限・入力内容またはサーバーの応答を確認してください。"); }
        finally { if (locked) Gate.Release(); }
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object content,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post,path) { Content = JsonContent.Create(content) };
        var response = await client.SendAsync(request,token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Created) return response;
        response.Dispose();
        throw new PostFailure(response.StatusCode);
    }

    internal static string? Invalid(ReadScope scope, WbsBatch batch, bool creatingProject = false)
    {
        static bool Valid(string s) => !string.IsNullOrWhiteSpace(s) && s == s.Trim() && !s.Any(char.IsControl);
        static bool Subject(string s) => Valid(s) && s.Length <= 255;
        bool invalidTarget = creatingProject ? batch.ProjectId != 0 :
            batch.ProjectId <= 0 || !scope.ProjectIds.Contains(batch.ProjectId);
        if (invalidTarget || batch.TrackerId <= 0 || batch.UrgentPriorityId is <= 0 ||
            !Subject(batch.Subject) || batch.Issues.Length == 0)
            return "対象案件・トラッカー・親件名・工程を確認してください。";
        if (batch.StandardFieldId is int id && id == batch.SkillFieldId ||
            new[] { batch.StandardFieldId, batch.SkillFieldId }.OfType<int>()
                .Any(f => f <= 0 || scope.FieldIds?.Contains(f) != true))
            return "標準工数と工程の項目IDを確認してください。";
        if (batch.Single && (batch.Issues.Length != 1 || batch.Issues[0].Subject != batch.Subject ||
            batch.Issues[0].TrackerId != batch.TrackerId || batch.Issues[0].Predecessors.Length != 0))
            return "単票は先行のない同一件名・同一トラッカーの1件にしてください。";
        var subjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!batch.Single) subjects.Add(batch.Subject);
        var numbers = new Dictionary<int,NewIssue>();
        foreach (var i in batch.Issues)
        {
            if (i.Number <= 0 || !numbers.TryAdd(i.Number,i) || !Subject(i.Subject) || !subjects.Add(i.Subject) ||
                i.TrackerId <= 0 || i.WorkerId <= 0 || i.Start == default || i.Start > i.Due ||
                i.Standard <= 0 || i.Planned <= 0 || !Valid(i.Skill))
                return "工程番号・件名の重複、担当・日付・工数・工程の指定を確認してください。";
        }
        // Strictly increasing dates along every edge exclude self-links and cycles.
        foreach (var i in batch.Issues)
            if (i.Predecessors.Distinct().Count() != i.Predecessors.Length ||
                i.Predecessors.Any(n => !numbers.TryGetValue(n,out var p) || p.Due >= i.Start))
                return "先行工程の番号・重複と開始日を確認してください。";
        return null;
    }

    private static bool Matches(RedmineData before, RedmineData after, WbsBatch batch, int? parentId,
        Dictionary<int,int> ids, HashSet<(int From,int To)> links)
    {
        var created = ids.Values.ToHashSet();
        if (parentId.HasValue) created.Add(parentId.Value);
        var tickets = after.Issues.Where(i => created.Contains(i.Id)).ToDictionary(i => i.Id);
        if (parentId is int id && (!tickets.TryGetValue(id,out var parent) || parent.ParentId != null ||
            parent.Subject != batch.Subject || parent.TrackerId != batch.TrackerId)) return false;
        if (tickets.Values.Any(t => t.ProjectId != batch.ProjectId ||
                !after.Statuses.Any(s => s.Id == t.StatusId && !s.Closed))) return false;
        foreach (var item in batch.Issues)
        {
            if (!tickets.TryGetValue(ids[item.Number],out var t) || t.ParentId != parentId ||
                t.Subject != item.Subject || t.TrackerId != item.TrackerId || t.WorkerId != item.WorkerId ||
                t.Start != item.Start || t.Due != item.Due || t.Planned != item.Planned || t.Progress != 0 ||
                batch.UrgentPriorityId.HasValue && t.PriorityId != batch.UrgentPriorityId)
                return false;
            if (batch.SkillFieldId is int skill && t.Fields?.GetValueOrDefault(skill) != item.Skill) return false;
            if (batch.StandardFieldId is int standard &&
                (!decimal.TryParse(t.Fields?.GetValueOrDefault(standard),NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,out var value) || value != item.Standard)) return false;
        }
        var added = after.Relations.Where(r => created.Contains(r.From) || created.Contains(r.To)).ToArray();
        if (added.Length != links.Count || !links.SetEquals(added.Select(r => (r.From,r.To))) ||
            added.Any(r => r.Type != "precedes" || r.Delay != 0)) return false;
        return TransferSelection.IsCurrent(before,after with
        {
            Issues = after.Issues.Where(i => !created.Contains(i.Id)).ToArray(),
            Relations = after.Relations.Except(added).ToArray()
        });
    }
}
