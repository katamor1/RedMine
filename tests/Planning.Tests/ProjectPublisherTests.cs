using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public class ProjectPublisherTests
{
    private static readonly Uri Root = new("https://example.invalid/team/redmine");
    private const string Key = "example-test-key";
    private static ReadScope Scope => new([12]);
    private static RedmineData Before => new([new(12,"既存案件","current")], [new(1,"新規",false)], [],[],[],[]);
    private static NewProject Project => new("急ぎの追加","change_1-urgent",12);
    private static WbsBatch Batch => new(0,"画面追加",2,[
        new(1,"画面追加・調査",3,10,new(2027,2,3),new(2027,2,3),4,5,"調査",[])
    ]);

    private sealed class Site(string? fault = null)
    {
        internal List<(string Path,JsonElement Body)> Posts { get; } = [];
        internal int Gets;
        internal int Verifications;
        private bool created;
        private int? parent;
        private readonly List<object> tickets = [];

        internal Task<ProjectReceipt> Run(NewProject? project = null,WbsBatch? batch = null,
            RedmineData? snapshot = null,CancellationToken token = default) =>
            ProjectPublisher.PublishAsync(Root,Key,Scope,snapshot ?? Before,project ?? Project,
                batch ?? Batch,token,() => new Connection(this));

        private sealed class Connection(Site site) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            {
                if (!request.RequestUri!.AbsoluteUri.StartsWith(Root.AbsoluteUri+"/",StringComparison.Ordinal) ||
                    request.Headers.GetValues("X-Redmine-API-Key").Single() != Key || request.RequestUri.Query.Contains(Key))
                    throw new HttpRequestException();
                string path = request.RequestUri.AbsolutePath["/team/redmine/".Length..];
                if (request.Method == HttpMethod.Get)
                {
                    site.Gets++;
                    return site.Get(path);
                }
                if (request.Method != HttpMethod.Post) throw new HttpRequestException();
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                site.Posts.Add((path,body));
                return site.Post(path,body);
            }
        }

        private static HttpResponseMessage Reply(object value,HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content=JsonContent.Create(value) };

        private object Detail(bool verification) => new
        {
            project = new
            {
                id = !verification && fault=="old-id" ? 12 : 77, name=Project.Name,
                identifier = verification && fault=="wrong-id" ? "different" : Project.Identifier,
                is_public = verification && fault=="public", inherit_members=parent.HasValue && !(verification && fault=="inherit"),
                parent=parent.HasValue ? new { id=verification && fault=="parent" ? 55 : parent.Value } : null
            }
        };

        private HttpResponseMessage Get(string path)
        {
            switch (path)
            {
                case "projects/change_1-urgent.json":
                    return Reply(new { error=Key },fault=="forbidden" ? HttpStatusCode.Forbidden :
                        created || fault=="exists" ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                case "projects/77.json":
                    Verifications++;
                    return Reply(Detail(true));
                case "projects.json":
                    var projects = new List<object> { new { id=12, name=created && fault=="drift" ? "変更" : "既存案件", identifier="current" } };
                    if (created) projects.Add(new { id=77,name=Project.Name,identifier=Project.Identifier });
                    return Reply(new { projects,total_count=projects.Count });
                case "issue_statuses.json":
                    return Reply(new { issue_statuses=new[] { new { id=1,name="新規",is_closed=false } } });
                case "time_entries.json":
                    return Reply(new { time_entries=Array.Empty<int>(),total_count=0 });
                case "issues.json":
                    return Reply(new { issues=tickets,total_count=tickets.Count });
                default: throw new HttpRequestException();
            }
        }

        private HttpResponseMessage Post(string path,JsonElement body)
        {
            if (path=="projects.json")
            {
                if (fault=="lost") throw new HttpRequestException(Key);
                if (fault=="denied") return Reply(new { error=Key },HttpStatusCode.Forbidden);
                parent = body.GetProperty("project").TryGetProperty("parent_id",out var p) ? p.GetInt32() : null;
                created = true;
                if (fault=="occupied") tickets.Add(new { id=54,subject="同時登録",project=new { id=77 },tracker=new { id=1 },
                    status=new { id=1 },relations=Array.Empty<object>() });
                return Reply(Detail(false),HttpStatusCode.Created);
            }
            if (path!="issues.json" || !created || Verifications != 1) throw new HttpRequestException();
            var input=body.GetProperty("issue");
            if (fault=="child" && tickets.Count>0) return Reply(new { error=Key },HttpStatusCode.UnprocessableEntity);
            int id=tickets.Count+101;
            tickets.Add(new
            {
                id,subject=input.GetProperty("subject").GetString(),
                project=new { id=input.GetProperty("project_id").GetInt32() },status=new { id=1 },
                tracker=new { id=input.GetProperty("tracker_id").GetInt32() },done_ratio=0,
                priority=input.TryGetProperty("priority_id",out var priority) ? new { id=priority.GetInt32() } : null,
                parent=input.TryGetProperty("parent_issue_id",out var pr) ? new { id=pr.GetInt32() } : null,
                assigned_to=input.TryGetProperty("assigned_to_id",out var worker) ? new { id=worker.GetInt32() } : null,
                start_date=input.TryGetProperty("start_date",out var start) ? start.GetString() : null,
                due_date=input.TryGetProperty("due_date",out var end) ? end.GetString() : null,
                estimated_hours=input.TryGetProperty("estimated_hours",out var hours) ? hours.GetDecimal() : (decimal?)null,
                relations=Array.Empty<object>()
            });
            return Reply(new { issue=new { id } },HttpStatusCode.Created);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishesIntoVerifiedPrivateProjectWithOptionalInheritance(bool inherit)
    {
        var site = new Site();
        var draft = Batch;
        var receipt = await site.Run(Project with { ParentId=inherit ? 12 : null },draft);
        Assert.True(receipt.Success,receipt.Message);
        Assert.True(receipt.Attempted);
        Assert.Equal(77,receipt.ProjectId);
        Assert.Equal(101,receipt.Tickets!.ParentId);
        Assert.Equal(102,receipt.Tickets.IssueIds[1]);
        Assert.Equal(1,site.Verifications);
        Assert.Equal(3,site.Posts.Count);
        Assert.Equal("projects.json",site.Posts[0].Path);
        var project = site.Posts[0].Body.GetProperty("project");
        Assert.Equal(Project.Name,project.GetProperty("name").GetString());
        Assert.Equal(Project.Identifier,project.GetProperty("identifier").GetString());
        Assert.False(project.GetProperty("is_public").GetBoolean());
        Assert.Equal(inherit,project.GetProperty("inherit_members").GetBoolean());
        Assert.Equal(inherit,project.TryGetProperty("parent_id",out _));
        Assert.Equal(new[] { 2,3 },project.GetProperty("tracker_ids").EnumerateArray().Select(e => e.GetInt32()));
        Assert.All(site.Posts.Skip(1),p => Assert.Equal(77,p.Body.GetProperty("issue").GetProperty("project_id").GetInt32()));
        Assert.Equal(0,draft.ProjectId);
    }

    [Fact]
    public async Task SingleUrgentIssueKeepsPriorityAndHasNoParent()
    {
        var site = new Site();
        var issue = Batch.Issues[0];
        var draft = Batch with { Subject=issue.Subject,TrackerId=issue.TrackerId,Single=true,UrgentPriorityId=5 };
        var receipt = await site.Run(batch:draft);
        Assert.True(receipt.Success,receipt.Message);
        Assert.Equal(2,site.Posts.Count);
        Assert.Null(receipt.Tickets!.ParentId);
        Assert.Equal(101,receipt.Tickets.IssueIds[1]);
        var body = site.Posts[1].Body.GetProperty("issue");
        Assert.Equal(5,body.GetProperty("priority_id").GetInt32());
        Assert.False(body.TryGetProperty("parent_issue_id",out _));
    }

    [Fact]
    public async Task RejectsInvalidInputBeforeAnyTraffic()
    {
        var site = new Site();
        foreach (var id in new[] {"", "123", "a/../b", "a.json", "Mixed", "new", "autocomplete", "bulk_destroy", new string('a',101) })
            Assert.False((await site.Run(Project with { Identifier=id })).Attempted);
        foreach (var name in new[] {"", "   ", "test\ncase", new string('x',256) })
            Assert.False((await site.Run(Project with { Name=name })).Attempted);
        Assert.False((await site.Run(Project with { ParentId=5 })).Attempted);
        Assert.False((await site.Run(batch:Batch with {ProjectId=12})).Attempted);
        Assert.False((await site.Run(batch:Batch with {StandardFieldId=3})).Attempted);
        Assert.False((await site.Run(batch:Batch with {Issues=[Batch.Issues[0] with { WorkerId=0 }]})).Attempted);
        Assert.False((await site.Run(token:new CancellationToken(true))).Attempted);
        Assert.Equal(0,site.Gets);
        Assert.Empty(site.Posts);
    }

    [Theory]
    [InlineData("forbidden")]
    [InlineData("exists")]
    [InlineData("changed")]
    [InlineData("duplicate")]
    public async Task PreflightStopsForUncertainOrStaleData(string fault)
    {
        var site = new Site(fault);
        var receipt = await site.Run(fault=="duplicate" ? Project with {Identifier="current"} : Project,
            snapshot:fault=="changed" ? Before with { Projects=[] } : Before);
        Assert.False(receipt.Attempted);
        Assert.False(receipt.Success);
        Assert.DoesNotContain(Key,receipt.Message);
        Assert.Empty(site.Posts);
    }

    [Theory]
    [InlineData("denied",false)]
    [InlineData("lost",false)]
    [InlineData("old-id",false)]
    [InlineData("wrong-id",true)]
    [InlineData("public",true)]
    [InlineData("parent",true)]
    [InlineData("inherit",true)]
    [InlineData("drift",true)]
    [InlineData("occupied",true)]
    public async Task DoesNotPostTicketsOrRetryForFailuresAfterProjectPost(string fault,bool acknowledged)
    {
        var site = new Site(fault);
        var receipt = await site.Run();
        Assert.True(receipt.Attempted);
        Assert.False(receipt.Success);
        Assert.Equal(acknowledged ? 77 : (int?)null,receipt.ProjectId);
        Assert.DoesNotContain(Key,receipt.Message);
        Assert.Equal("projects.json",Assert.Single(site.Posts).Path);
    }

    [Fact]
    public async Task FailureOnChildPreservesBothIdsAndRetryCannotCreateDuplicate()
    {
        var site = new Site("child");
        var receipt = await site.Run();
        Assert.False(receipt.Success);
        Assert.Equal(77,receipt.ProjectId);
        Assert.Equal(101,receipt.Tickets!.ParentId);
        Assert.Empty(receipt.Tickets.IssueIds);
        Assert.DoesNotContain(Key,receipt.Message);
        Assert.False((await site.Run()).Attempted);
        Assert.Equal(3,site.Posts.Count);
    }
}
