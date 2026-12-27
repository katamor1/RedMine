using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Planning.Redmine;

public interface ITicketGateway
{
    Task<TicketState> ReadAsync(int id, CancellationToken token);
    Task PutAsync(TicketState before, TicketState after, CancellationToken token);
}

/// <summary>One request per operation. The caller checks for conflicts and verifies the result.</summary>
public sealed class RedmineWriter(Uri root, string apiKey, HttpMessageHandler? handler = null)
    : ITicketGateway, IDisposable
{
    private readonly HttpClient client = RedmineHttp.CreateClient(root, apiKey, handler);
    public Uri Root => client.BaseAddress!;
    public void Dispose() => client.Dispose();

    public async Task<TicketState> ReadAsync(int id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (id <= 0) throw new ArgumentException("チケット ID を確認してください。");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"issues/{id}.json");
        request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
        using var response = await SendAsync(request, token);
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, new() { AllowDuplicateProperties = false }, token);
            var issue = document.RootElement.GetProperty("issue");
            var timestamp = issue.GetProperty("updated_on");
            // A timestamp without an offset would depend on this machine's time zone.
            if (timestamp.GetString() is not { Length: >= 20 } time ||
                !(time.EndsWith('Z') || time[^6] is '+' or '-'))
                throw new JsonException();

            var state = new TicketState(issue.GetProperty("id").GetInt32(),
                issue.GetProperty("project").GetProperty("id").GetInt32(),
                issue.GetProperty("status").GetProperty("id").GetInt32(),
                Optional("done_ratio")?.GetInt32(), Optional("assigned_to")?.GetProperty("id").GetInt32(),
                Day("start_date"), Day("due_date"), Optional("estimated_hours")?.GetDecimal(),
                timestamp.GetDateTimeOffset());
            if (state.Id != id || !Valid(state)) throw new JsonException();
            return state;

            JsonElement? Optional(string key) =>
                issue.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;
            DateOnly? Day(string key) => Optional(key) is { } value
                ? DateOnly.ParseExact(value.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException
                                   or InvalidOperationException or OverflowException or IOException)
        {
            throw new InvalidDataException("Redmine のチケット情報が不正か、必要な項目がありません。");
        }
    }

    public async Task PutAsync(TicketState before, TicketState after, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(before) || !Valid(after) || before.Id != after.Id || before.ProjectId != after.ProjectId ||
            before.StatusId != after.StatusId || before.Progress != after.Progress || before.UpdatedOn != after.UpdatedOn)
            throw new ArgumentException("チケットの更新前後の情報を確認してください。");

        // Omit unchanged values. An explicit null restores a field that was originally unset.
        var issue = new Dictionary<string, object?>();
        if (before.WorkerId != after.WorkerId) issue["assigned_to_id"] = after.WorkerId;
        if (before.Start != after.Start) issue["start_date"] = after.Start;
        if (before.Due != after.Due) issue["due_date"] = after.Due;
        if (before.Planned != after.Planned) issue["estimated_hours"] = after.Planned;
        if (issue.Count == 0) throw new ArgumentException("チケットに変更がありません。");

        using var request = new HttpRequestMessage(HttpMethod.Put, $"issues/{before.Id}.json")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { issue }), Encoding.UTF8, "application/json")
        };
        using var response = await SendAsync(request, token);
    }

    internal static bool Valid(TicketState state) =>
        state is { Id: > 0, ProjectId: > 0, StatusId: > 0, WorkerId: null or > 0,
            Progress: null or >= 0 and <= 100, Planned: null or >= 0 } &&
        !(state.Start > state.Due) && state.UpdatedOn != default;

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        HttpResponseMessage response;
        bool write = request.Method == HttpMethod.Put;
        try
        {
            response = await client.SendAsync(request, write ? HttpCompletionOption.ResponseHeadersRead
                : HttpCompletionOption.ResponseContentRead, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidDataException("Redmine との通信がタイムアウトしました。");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException)
        {
            throw new InvalidDataException("Redmine との通信に失敗しました。接続先と通信環境を確認してください。");
        }

        var status = response.StatusCode;
        if (status == HttpStatusCode.OK || write && status == HttpStatusCode.NoContent) return response;
        response.Dispose();
        throw new InvalidDataException(status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Redmine の認証または操作権限を確認してください。",
            HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => "チケットの更新が競合しました。再同期してください。",
            _ => $"Redmine のチケット操作に失敗しました（HTTP {(int)status}）。"
        });
    }
}
