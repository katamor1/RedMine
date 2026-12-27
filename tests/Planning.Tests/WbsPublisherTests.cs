using System.Net;
using System.Text;
using System.Text.Json;
using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public class WbsPublisherTests
{
    private static readonly Uri Root = new("https://example.invalid/team/redmine");
    private const string Key = "wbs-test-api-key";
    private static ReadScope Scope => new([12], FieldIds:[8,9]);
    private static RedmineData Empty => new([new(12,"試験","test")], [new(1,"新規",false)], [],[],[],[]);
    private static WbsBatch Batch => new(12,"画面追加",2,[
        new(3,"画面追加・調査",2,10,new(2027,2,3),new(2027,2,3),4,5,"調査",[]),
        new(8,"画面追加・実装",3,11,new(2027,2,4),new(2027,2,5),10,11.25m,"実装",[3])
    ],8,9);

    private sealed class Site
    {
        internal int Gets;
        internal List<(string Path, JsonElement Body)> Posts { get; } = [];
        internal List<RemoteIssue> Tickets { get; } = [];
        internal bool BadHeaders;
        internal string? Fault;
        internal int FailAt;
        private bool linked;

        internal Task<WbsReceipt> Run(WbsBatch? batch = null, RedmineData? before = null,
            CancellationToken token = default) =>
            WbsPublisher.PublishAsync(Root,Key,Scope,before ?? Empty,batch ?? Batch,token,() => new Handler(this));

        private sealed class Handler(Site site) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (!request.Headers.TryGetValues("X-Redmine-API-Key",out var keys) || keys.Single() != Key ||
                    !request.RequestUri!.AbsoluteUri.StartsWith(Root.AbsoluteUri + "/", StringComparison.Ordinal) ||
                    request.RequestUri.Query.Contains(Key)) site.BadHeaders = true;
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Get)
                {
                    site.Gets++;
                    return site.Read(path);
                }
                if (request.Method != HttpMethod.Post || request.Content?.Headers.ContentType?.MediaType != "application/json")
                    throw new HttpRequestException("Unexpected request");
                var body = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(token));
                site.Posts.Add((path,body));
                return site.Write(path,body);
            }
        }

        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8,"application/json") };

        private HttpResponseMessage Read(string path)
        {
            if (path.EndsWith("/projects.json")) return Reply(new
                { total_count = 1, projects = new[] {new { id = 12, name = "試験", identifier = "test" }} });
            if (path.EndsWith("/issue_statuses.json")) return Reply(new
                { issue_statuses = new[] {new { id = 1, name = "新規", is_closed = false }} });
            if (path.EndsWith("/time_entries.json")) return Reply(new { total_count = 0, time_entries = Array.Empty<int>() });
            if (!path.EndsWith("/issues.json")) throw new HttpRequestException();
            var issues = Tickets.Select(t => new
            {
                id = t.Id, project = new { id = t.ProjectId }, status = new { id = t.StatusId },
                subject = t.Subject, tracker = new {id = t.TrackerId}, done_ratio = t.Progress,
                parent = t.ParentId.HasValue ? new { id = t.ParentId } : null,
                assigned_to = t.WorkerId.HasValue ? new { id = t.WorkerId } : null,
                start_date = t.Start, due_date = linked && Fault == "drift" && t.Id == 103 ? t.Due?.AddDays(1) : t.Due,
                estimated_hours = t.Planned,
                custom_fields = t.Fields?.Select(f => new { id = f.Key, value = f.Value }),
                relations = linked && t.Id is 102 or 103 && Fault != "missing"
                    ? new[] {new { id = 34, issue_id = 102, issue_to_id = 103, relation_type = "precedes", delay = 0 }}
                    : []
            });
            return Reply(new { total_count = Tickets.Count, issues });
        }

        private HttpResponseMessage Write(string path, JsonElement body)
        {
            if (Posts.Count == FailAt)
            {
                if (Fault == "exception") throw new HttpRequestException(Key);
                if (Fault == "duplicate") return Reply(new { issue = new { id = 101 } },HttpStatusCode.Created);
                return Reply(new { errors = new[] { Key } },HttpStatusCode.Forbidden);
            }
            if (path.EndsWith("/relations.json"))
            {
                linked = true;
                return Reply(new { relation = new { id = 34 } },HttpStatusCode.Created);
            }
            var row = body.GetProperty("issue");
            var id = Tickets.Count + 101;
            var cf = row.TryGetProperty("custom_fields",out var fields) ? fields.EnumerateArray()
                .ToDictionary(f => f.GetProperty("id").GetInt32(),f => f.GetProperty("value").GetString()!) : null;
            if (Fault == "custom") cf?.Clear();
            Tickets.Add(new(id,row.GetProperty("project_id").GetInt32(),row.GetProperty("subject").GetString()!,1,
                row.GetProperty("tracker_id").GetInt32(),row.TryGetProperty("assigned_to_id",out var w) ? w.GetInt32() : null,
                ParentId:row.TryGetProperty("parent_issue_id",out var p) ? p.GetInt32() : null,
                Start:row.TryGetProperty("start_date",out var s) ? s.Deserialize<DateOnly>() : null,
                Due:row.TryGetProperty("due_date",out var d) ? d.Deserialize<DateOnly>() : null,
                Planned:row.TryGetProperty("estimated_hours",out var h) ? h.GetDecimal() : null,Progress:0,Fields:cf));
            if (Fault == "lost" && id == 102) throw new OperationCanceledException(Key);
            return Reply(new { issue = new { id } },HttpStatusCode.Created);
        }
    }

    [Fact]
    public async Task PublishCreatesParentChildrenAndLinksAndChecksTheReadback()
    {
        var site = new Site();
        var result = await site.Run();
        Assert.True(result.Success,result.Message);
        Assert.True(result.Attempted);
        Assert.False(site.BadHeaders);
        Assert.Equal(101,result.ParentId);
        Assert.Equal(102,result.IssueIds[3]);
        Assert.Equal(103,result.IssueIds[8]);
        Assert.Equal(1,result.Relations);
        Assert.Equal(12,site.Gets);
        Assert.Equal(4,site.Posts.Count);
        Assert.Equal("/team/redmine/issues.json",site.Posts[0].Path);
        Assert.False(site.Posts[0].Body.GetProperty("issue").TryGetProperty("estimated_hours",out _));
        Assert.Equal(101,site.Tickets[2].ParentId);
        Assert.Equal("実装",site.Tickets[2].Fields![9]);
        Assert.Equal("10",site.Tickets[2].Fields![8]);
        Assert.Equal(11.25m,site.Tickets[2].Planned);
        Assert.Equal("/team/redmine/issues/102/relations.json",site.Posts[3].Path);
        var link = site.Posts[3].Body.GetProperty("relation");
        Assert.Equal(103,link.GetProperty("issue_to_id").GetInt32());
        Assert.Equal("precedes",link.GetProperty("relation_type").GetString());
        Assert.Equal(0,link.GetProperty("delay").GetInt32());
    }

    [Fact]
    public async Task CustomFieldsAndRelationsAreOptional()
    {
        var site = new Site();
        var result = await site.Run(Batch with { Issues = [Batch.Issues[0]], StandardFieldId = null, SkillFieldId = null });
        Assert.True(result.Success,result.Message);
        Assert.Equal(0,result.Relations);
        Assert.Equal(2,site.Posts.Count);
        Assert.False(site.Posts[1].Body.GetProperty("issue").TryGetProperty("custom_fields",out _));
    }

    [Theory]
    [InlineData("different")]
    [InlineData("画面追加")]
    [InlineData("画面追加・実装")]
    public async Task ChangedScopeOrExistingSubjectsPreventAllWrites(string existing)
    {
        var site = new Site();
        site.Tickets.Add(new(1,12,existing,1,2));
        var snapshot = existing == "different" ? Empty : Empty with { Issues = [..site.Tickets] };
        var result = await site.Run(before:snapshot);
        Assert.False(result.Success);
        Assert.False(result.Attempted);
        Assert.Empty(site.Posts);
        if (existing != "different") Assert.Contains("同じ件名",result.Message);
    }

    [Fact]
    public async Task RejectInvalidDependenciesFieldsAndScopeBeforeContactingServer()
    {
        var site = new Site();
        var a = Batch.Issues[0];
        var b = Batch.Issues[1];
        foreach (var batch in new[]
        {
            Batch with { ProjectId=17 },Batch with { StandardFieldId=9 },Batch with { SkillFieldId=77 },
            Batch with { Issues=[] },Batch with { Issues=[a,a] },Batch with { Issues=[a,b with { Subject=a.Subject }] },
            Batch with { Issues=[a,b with { Planned=0 }] },Batch with { Issues=[a,b with { WorkerId=0 }] },
            Batch with { Issues=[a,b with { Predecessors=[3,3] }] },Batch with { Issues=[a,b with { Predecessors=[9] }] },
            Batch with { Issues=[a with { Predecessors=[8] },b] },Batch with { Issues=[a,b with { Start=a.Due }] }
        })
            Assert.False((await site.Run(batch)).Attempted);
        Assert.False((await site.Run(token:new(true))).Attempted);
        Assert.Equal(0,site.Gets);
        Assert.Empty(site.Posts);
    }

    [Theory]
    [InlineData("forbidden",1,0)]
    [InlineData("exception",2,0)]
    [InlineData("lost",2,0)]
    [InlineData("duplicate",2,0)]
    [InlineData("forbidden",3,1)]
    [InlineData("forbidden",4,2)]
    public async Task NoRetriesAndNoSecretsAfterUncertainOrFailedPost(string fault,int at,int children)
    {
        var site = new Site { Fault = fault, FailAt = fault == "lost" ? 0 : at };
        var result = await site.Run();
        Assert.True(result.Attempted);
        Assert.False(result.Success);
        Assert.Equal(at,site.Posts.Count);
        Assert.Equal(at == 1 ? (int?)null : 101,result.ParentId);
        Assert.Equal(children,result.IssueIds.Count);
        Assert.Equal(0,result.Relations);
        Assert.DoesNotContain(Key,result.Message);
        if (fault == "lost")
        {
            var retry = await site.Run();
            Assert.False(retry.Attempted);
            Assert.Equal(at,site.Posts.Count);
        }
    }

    [Theory]
    [InlineData("custom",3)]
    [InlineData("drift",4)]
    [InlineData("missing",4)]
    public async Task ServerChangesOrMissingLinkDoNotCountAsSuccess(string fault,int posts)
    {
        var site = new Site { Fault=fault };
        var result = await site.Run();
        Assert.False(result.Success);
        Assert.True(result.Attempted);
        Assert.Equal(posts,site.Posts.Count);
        Assert.Equal(2,result.IssueIds.Count);
    }
}
