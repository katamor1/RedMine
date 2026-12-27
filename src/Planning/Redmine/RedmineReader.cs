using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Planning.Redmine;

internal static class RedmineHttp
{
    internal static HttpClient CreateClient(Uri root, string apiKey, HttpMessageHandler? handler)
    {
        if (root is not { IsAbsoluteUri: true } || root.Host.Length == 0 ||
            root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0 ||
            !(root.Scheme == Uri.UriSchemeHttps || root.Scheme == Uri.UriSchemeHttp &&
                root.IdnHost is "127.0.0.1" or "localhost" or "::1"))
            throw new ArgumentException("接続先は認証情報・クエリ・フラグメントを含まない HTTPS の URL を指定してください。");
        if (string.IsNullOrEmpty(apiKey) || apiKey.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Redmine の API キーを確認してください。");

        handler ??= new HttpClientHandler();
        if (handler is HttpClientHandler http)
        {
            http.AllowAutoRedirect = false;
            http.UseCookies = false;
        }
        if (handler is SocketsHttpHandler sockets)
        {
            sockets.AllowAutoRedirect = false;
            sockets.UseCookies = false;
        }
        var client = new HttpClient(handler) { BaseAddress = new Uri(root.AbsoluteUri.TrimEnd('/') + "/") };
        client.DefaultRequestHeaders.Add("X-Redmine-API-Key", apiKey);
        return client;
    }
}

/// <summary>Reads a fresh, complete batch. No response bodies or previous batches are cached.</summary>
public sealed class RedmineReader : IDisposable
{
    private readonly HttpClient client;

    public RedmineReader(Uri root, string apiKey, HttpMessageHandler? handler = null) =>
        client = RedmineHttp.CreateClient(root, apiKey, handler);

    public void Dispose() => client.Dispose();

    public async Task<RedmineData> ReadAsync(ReadScope scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (scope?.ProjectIds is not { Length: > 0 })
            throw new ArgumentException("対象プロジェクトを指定してください。");
        var targets = scope.ProjectIds.ToHashSet();
        var versions = scope.VersionIds?.ToDictionary() ?? [];
        var fields = scope.FieldIds?.ToHashSet() ?? [];
        if (targets.Any(id => id <= 0) || fields.Any(id => id <= 0) ||
            versions.Any(pair => !targets.Contains(pair.Key) || pair.Value <= 0))
            throw new ArgumentException("対象プロジェクト、バージョン、カスタムフィールドの ID を確認してください。");

        // Restart the entire batch once. A shifted page can invalidate earlier results too.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await ReadBatchAsync(targets, versions, fields, cancellationToken);
            }
            catch (InconsistentBatchException)
            {
                if (attempt > 0)
                    throw new InvalidDataException("再取得しても件数・ID・内容が一致しません。時間をおいて再同期してください。");
            }
            catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException
                                       or InvalidOperationException or OverflowException)
            {
                throw new InvalidDataException("Redmine の応答形式が不正か、必要な項目がありません。");
            }
        }
    }

    private async Task<RedmineData> ReadBatchAsync(HashSet<int> targets, Dictionary<int, int> versionIds,
        HashSet<int> fieldIds, CancellationToken token)
    {
        var projects = new Dictionary<int, RemoteProject>();
        var statuses = new List<RemoteStatus>();
        var issues = new Dictionary<int, RemoteIssue>();
        var entries = new Dictionary<int, RemoteEntry>();
        var relations = new Dictionary<int, RemoteRelation>();
        var inlineRelations = new Dictionary<int, HashSet<int>>();
        var versions = new List<RemoteVersion>();
        var deadlines = new Dictionary<int, DateOnly?>();

        await ReadListAsync("projects.json", "projects", true, token, (id, row) =>
        {
            if (targets.Contains(id))
                projects.Add(id, new(id, Text(row, "name"), Text(row, "identifier")));
        });
        if (projects.Count != targets.Count)
            throw new InvalidDataException($"対象プロジェクトを取得できません。ID {string.Join(", ", targets.Except(projects.Keys).Order())} の設定と権限を確認してください。");

        await ReadListAsync("issue_statuses.json", "issue_statuses", false, token, (id, row) =>
            statuses.Add(new(id, Text(row, "name"), row.GetProperty("is_closed").GetBoolean())));

        foreach (int project in targets.Order())
        {
            await ReadListAsync($"issues.json?project_id={project}&status_id=*&include=relations", "issues", true,
                token, (id, row) =>
                {
                    int owner = Id(row.GetProperty("project"));
                    if (!targets.Contains(owner)) return;
                    var issue = ParseIssue(id, owner, row, fieldIds);
                    if (!issues.TryAdd(id, issue))
                    {
                        var previous = issues[id];
                        // Record equality compares dictionary references. Compare field values separately.
                        if ((previous with { Fields = issue.Fields }) != issue ||
                            !previous.Fields!.SequenceEqual(issue.Fields!))
                            throw new InconsistentBatchException();
                    }
                    if (Optional(row, "relations") is not { } links) return;
                    var ids = new HashSet<int>();
                    foreach (var link in links.EnumerateArray())
                    {
                        int relationId = Id(link);
                        AddRelation(id, relationId, link);
                        ids.Add(relationId);
                    }
                    if (!inlineRelations.TryAdd(id, ids) && !inlineRelations[id].SetEquals(ids))
                        throw new InconsistentBatchException();
                });

            await ReadListAsync($"time_entries.json?project_id={project}", "time_entries", true, token, (id, row) =>
            {
                int owner = Id(row.GetProperty("project"));
                if (!targets.Contains(owner)) return;
                var entry = new RemoteEntry(id, owner, OptionalId(row, "issue"), Id(row.GetProperty("user")),
                    Day(row.GetProperty("spent_on")), row.GetProperty("hours").GetDecimal(), OptionalId(row, "activity"));
                if (!entries.TryAdd(id, entry) && entries[id] != entry)
                    throw new InconsistentBatchException();
            });

            if (!versionIds.TryGetValue(project, out var selected)) continue;
            RemoteVersion? version = null;
            await ReadListAsync($"projects/{project}/versions.json", "versions", false, token, (id, row) =>
            {
                if (id != selected) return;
                // A shared version can belong to a different project. Apply it to the requesting one.
                version = new(id, project, OptionalDay(row, "due_date"));
                if (!deadlines.TryAdd(id, version.Due) && deadlines[id] != version.Due)
                    throw new InconsistentBatchException();
            });
            versions.Add(version ?? throw new InvalidDataException($"プロジェクト {project} の指定バージョン {selected} を取得できません。"));
        }

        foreach (int issue in issues.Keys.Except(inlineRelations.Keys))
            await ReadListAsync($"issues/{issue}/relations.json", "relations", false, token,
                (id, row) => AddRelation(issue, id, row));

        token.ThrowIfCancellationRequested();
        return new([.. projects.Values], [.. statuses], [.. issues.Values], [.. relations.Values],
            [.. entries.Values], [.. versions]);

        void AddRelation(int issue, int id, JsonElement row)
        {
            var relation = new RemoteRelation(id, Id(row, "issue_id"), Id(row, "issue_to_id"),
                Text(row, "relation_type"), Optional(row, "delay")?.GetInt32() ?? 0);
            if (relation.From != issue && relation.To != issue ||
                !relations.TryAdd(id, relation) && relations[id] != relation)
                throw new InconsistentBatchException();
        }
    }

    // Paginated endpoints require total_count to prove completeness. Other Redmine lists
    // can be unpaged, but still honor a returned count when available.
    private async Task ReadListAsync(string path, string key, bool paged, CancellationToken token,
        Action<int, JsonElement> consume)
    {
        int? total = null;
        var seen = new HashSet<int>();
        do
        {
            int offset = seen.Count;
            string url = paged || offset > 0
                ? $"{path}{(path.Contains('?') ? '&' : '?')}offset={offset}&limit=100" : path;
            using var document = await GetAsync(url, token);
            var root = document.RootElement;
            var rows = root.GetProperty(key);
            int count = rows.GetArrayLength();
            int reported = root.TryGetProperty("total_count", out var size) ? size.GetInt32()
                : !paged && offset == 0 ? count : throw new InconsistentBatchException();
            total ??= reported;
            if (total != reported || reported < offset || count > reported - offset ||
                count == 0 && offset < reported ||
                root.TryGetProperty("offset", out var actual) && actual.GetInt32() != offset)
                throw new InconsistentBatchException();

            foreach (var row in rows.EnumerateArray())
            {
                int id = Id(row);
                if (!seen.Add(id)) throw new InconsistentBatchException();
                consume(id, row);
            }
        } while (seen.Count < total);
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken token)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(url, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidDataException("Redmine との通信がタイムアウトしました。");
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new InvalidDataException("Redmine に接続できません。接続先と通信環境を確認してください。");
        }

        using (response)
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        "Redmine の認証または閲覧権限を確認してください。",
                    _ => $"Redmine から取得できませんでした（HTTP {(int)response.StatusCode}）。"
                });
            using var stream = await response.Content.ReadAsStreamAsync(token);
            return await JsonDocument.ParseAsync(stream, new() { AllowDuplicateProperties = false }, token);
        }
    }

    private static RemoteIssue ParseIssue(int id, int owner, JsonElement row, HashSet<int> fieldIds)
    {
        var worker = Optional(row, "assigned_to");
        var fields = new SortedDictionary<int, string>();
        if (fieldIds.Count > 0 && Optional(row, "custom_fields") is { } values)
        {
            foreach (var field in values.EnumerateArray())
            {
                int fieldId = Id(field);
                if (!fieldIds.Contains(fieldId) || Optional(field, "value") is not { } value) continue;
                if (value.ValueKind == JsonValueKind.Object || value.ValueKind == JsonValueKind.Array &&
                    value.EnumerateArray().Any(item => item.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
                    throw new JsonException();
                if (!fields.TryAdd(fieldId, value.ValueKind == JsonValueKind.String
                    ? value.GetString()! : JsonSerializer.Serialize(value)))
                    throw new InconsistentBatchException();
            }
        }
        return new(id, owner, Text(row, "subject"), Id(row.GetProperty("status")), Id(row.GetProperty("tracker")),
            OptionalId(row, "assigned_to"), worker is { } user ? Optional(user, "name")?.GetString() : null,
            OptionalId(row, "parent"), OptionalDay(row, "start_date"), OptionalDay(row, "due_date"),
            Optional(row, "estimated_hours")?.GetDecimal(), Optional(row, "done_ratio")?.GetInt32(),
            Optional(row, "closed_on")?.GetDateTimeOffset(), Optional(row, "updated_on")?.GetDateTimeOffset(),
            OptionalId(row, "priority"), fields);
    }

    private static JsonElement? Optional(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
    private static int Id(JsonElement row, string name = "id") =>
        row.GetProperty(name).GetInt32() is > 0 and var id ? id : throw new JsonException();
    private static int? OptionalId(JsonElement row, string name) =>
        Optional(row, name) is { } item ? Id(item) : null;
    private static string Text(JsonElement row, string name) =>
        row.GetProperty(name).GetString() ?? throw new JsonException();
    private static DateOnly Day(JsonElement value) =>
        DateOnly.ParseExact(value.GetString() ?? throw new JsonException(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateOnly? OptionalDay(JsonElement row, string name) =>
        Optional(row, name) is { } value ? Day(value) : null;

    private sealed class InconsistentBatchException : Exception { }
}
