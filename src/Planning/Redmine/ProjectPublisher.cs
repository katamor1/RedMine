using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Planning.Redmine;

public sealed record NewProject(string Name, string Identifier, int? ParentId = null);
public sealed record ProjectReceipt(bool Success, bool Attempted, int? ProjectId, WbsReceipt? Tickets, string Message);

/// <summary>Creates a private project once, then publishes a reviewed WBS into that empty project.
/// A failure after either POST stage must be reconciled by ID, never automatically retried or deleted.</summary>
public static class ProjectPublisher
{
    private static readonly SemaphoreSlim Gate = new(1,1);

    public static string? Invalid(NewProject project, ReadScope scope)
    {
        if (string.IsNullOrWhiteSpace(project.Name) || project.Name.Length > 255 ||
            project.Name != project.Name.Trim() || project.Name.Any(char.IsControl))
            return "新しいプロジェクト名は前後の空白や改行を除き、255文字以内で入力してください。";
        if (project.Identifier is not { Length: > 0 and <= 100 } id ||
            id.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('-' or '_')) ||
            id.All(char.IsAsciiDigit) || id is "new" or "autocomplete" or "bulk_destroy")
            return "識別子は半角英小文字・数字・ハイフン・下線で100文字以内にしてください。数字のみと予約語は使えません。";
        if (project.ParentId is int parent && (parent <= 0 || !scope.ProjectIds.Contains(parent)))
            return "メンバーを継承する親プロジェクトは同期済みの案件から選んでください。";
        return null;
    }

    public static async Task<ProjectReceipt> PublishAsync(Uri root, string apiKey, ReadScope scope,
        RedmineData snapshot, NewProject project, WbsBatch batch, CancellationToken token = default,
        Func<HttpMessageHandler>? handler = null)
    {
        bool attempted = false, locked = false;
        int? projectId = null;
        string stage = "作成前の照合";
        ProjectReceipt Stop(string reason) => new(false,attempted,projectId,null,
            $"{stage}で停止しました。{reason}" + (attempted
                ? " 識別子と作成済みのIDを確認して再同期してください。自動再送や削除は行いません。"
                : " 作成要求は送信していません。"));
        try
        {
            token.ThrowIfCancellationRequested();
            scope = new([..scope.ProjectIds],scope.VersionIds?.ToDictionary(),scope.FieldIds?.ToArray());
            batch = batch with { Issues = batch.Issues.Select(i => i with { Predecessors = [..i.Predecessors] }).ToArray() };
            if ((Invalid(project,scope) ?? WbsPublisher.Invalid(scope,batch,creatingProject:true)) is { } error)
                return Stop(error);
            await Gate.WaitAsync(token).ConfigureAwait(false);
            locked = true;
            using var reader = new RedmineReader(root,apiKey,handler?.Invoke());
            var before = await reader.ReadAsync(scope,token).ConfigureAwait(false);
            if (!TransferSelection.IsCurrent(snapshot,before))
                return Stop("同期後に既存案件・チケット・実績などが変わりました。再同期してください。");
            if (before.Projects.Any(p => p.Identifier == project.Identifier))
                return Stop("同期済み案件に同じ識別子があります。既存案件への追加を選んでください。");

            // Also protect projects outside the current scheduling scope. Any response other
            // than an explicit absence (including 403, redirects, timeouts) stops this operation.
            using var client = RedmineHttp.CreateClient(root,apiKey,handler?.Invoke());
            using (var check = await client.GetAsync($"projects/{project.Identifier}.json",token).ConfigureAwait(false))
            {
                if (check.StatusCode == HttpStatusCode.OK)
                    return Stop("同じ識別子の案件が存在します。以前の作成結果を確認してください。");
                if (check.StatusCode != HttpStatusCode.NotFound)
                    return Stop($"識別子を照合できません。閲覧権限を確認してください（HTTP {(int)check.StatusCode}）。");
            }

            stage = "非公開プロジェクトの作成";
            var fields = new Dictionary<string,object>
            {
                ["name"] = project.Name, ["identifier"] = project.Identifier, ["is_public"] = false,
                ["inherit_members"] = project.ParentId.HasValue,
                ["tracker_ids"] = batch.Issues.Select(i => i.TrackerId).Prepend(batch.TrackerId).Distinct().ToArray()
            };
            if (project.ParentId is int parent) fields["parent_id"] = parent;
            var custom = new[] { batch.StandardFieldId, batch.SkillFieldId }.OfType<int>().ToArray();
            if (custom.Length > 0) fields["issue_custom_field_ids"] = custom;
            token.ThrowIfCancellationRequested();
            attempted = true;
            using var response = await client.PostAsJsonAsync("projects.json",new { project = fields },token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Created)
                return Stop($"Redmine が HTTP {(int)response.StatusCode} を返しました。プロジェクト作成権限・識別子・必須項目を確認してください。");
            using var created = await ReadProjectAsync(response,token).ConfigureAwait(false);
            var row = created.RootElement.GetProperty("project");
            int id = row.GetProperty("id").GetInt32();
            if (id <= 0 || scope.ProjectIds.Contains(id))
                return Stop("応答のプロジェクトIDが不正か、同期済みのIDと重複しています。");
            projectId = id;
            stage = $"プロジェクト #{id} の照合";
            if (!Matches(row,id,project)) return Stop("作成応答の識別子・名称・公開設定・親案件・メンバー継承を確認してください。");
            using var verify = await client.GetAsync($"projects/{id}.json",token).ConfigureAwait(false);
            if (verify.StatusCode != HttpStatusCode.OK) return Stop("作成したプロジェクトを取得できません。");
            using var latest = await ReadProjectAsync(verify,token).ConfigureAwait(false);
            if (!Matches(latest.RootElement.GetProperty("project"),id,project))
                return Stop("再取得した識別子・名称・公開設定・親案件・メンバー継承が一致しません。");

            // WbsPublisher rereads the expanded scope before the first issue POST.
            // Only the new project itself may differ from the original snapshot.
            var expanded = scope with { ProjectIds = [..scope.ProjectIds,id] };
            var expected = before with { Projects = [..before.Projects,new(id,project.Name,project.Identifier)] };
            var tickets = await WbsPublisher.PublishAsync(root,apiKey,expanded,expected,batch with { ProjectId=id },
                token,handler).ConfigureAwait(false);
            return new(tickets.Success,true,id,tickets,$"非公開プロジェクト #{id} を作成しました。{tickets.Message}");
        }
        catch (OperationCanceledException) { return Stop("操作の中止またはタイムアウトです。"); }
        catch (Exception) { return Stop("接続設定・権限・サーバーの応答を確認してください。"); }
        finally { if (locked) Gate.Release(); }
    }

    private static async Task<JsonDocument> ReadProjectAsync(HttpResponseMessage response,CancellationToken token)
    {
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream,new() { AllowDuplicateProperties = false },token).ConfigureAwait(false);
    }

    private static bool Matches(JsonElement row,int id,NewProject expected)
    {
        int? parent = row.TryGetProperty("parent",out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetProperty("id").GetInt32() : null;
        return row.GetProperty("id").GetInt32() == id && row.GetProperty("name").GetString() == expected.Name &&
            row.GetProperty("identifier").GetString() == expected.Identifier &&
            !row.GetProperty("is_public").GetBoolean() && parent == expected.ParentId &&
            row.GetProperty("inherit_members").GetBoolean() == expected.ParentId.HasValue;
    }
}
