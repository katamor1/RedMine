using System.Net;
using System.Text.Json;
using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public class RedmineReaderTests
{
    private static readonly Uri Root = new("https://example.invalid/team/redmine");
    private const string Key = "test-api-secret";
    private const string Projects = """
        {"projects":[{"id":1,"name":"A","identifier":"a"},{"id":2,"name":"B","identifier":"b"}],"total_count":2}
        """;
    private const string Statuses = """
        {"issue_statuses":[{"id":1,"name":"新規","is_closed":false},{"id":5,"name":"終了","is_closed":true}]}
        """;

    private sealed class FakeHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Equal(Key, Assert.Single(request.Headers.GetValues("X-Redmine-API-Key")));
            Assert.False(request.Headers.Contains("Cookie"));
            var uri = request.RequestUri!;
            Assert.DoesNotContain(Key, uri.AbsoluteUri);
            Calls.Add(uri);
            return Task.FromResult(respond(uri));
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static string Page(string key, int offset, int total, params object[] rows) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [key] = rows,
            ["offset"] = offset,
            ["total_count"] = total,
            ["limit"] = 100
        });

    private static string DefaultResponse(Uri uri) => uri.Segments.Last() switch
    {
        "projects.json" => Projects,
        "issue_statuses.json" => Statuses,
        "issues.json" => Page("issues", 0, 0),
        "time_entries.json" => Page("time_entries", 0, 0),
        _ => throw new Exception($"予期しない要求 {uri.AbsolutePath}")
    };

    private static object Entry(int id, decimal hours, int project = 1) => new
    {
        id,
        project = new { id = project },
        user = new { id = 7 },
        activity = new { id = 8 },
        spent_on = "2026-01-02",
        hours,
        comments = "private-comment"
    };

    [Fact]
    public async Task D06_ReadsOnlySelectedProjectsVersionsAndFieldsWithHeaderOnlyGet()
    {
        var edge = new { id = 9, issue_id = 20, issue_to_id = 10, relation_type = "precedes", delay = 2 };
        var child = new
        {
            id = 20,
            project = new { id = 2 },
            tracker = new { id = 3 },
            subject = "先行作業",
            assigned_to = new { id = 7, name = "甲" },
            status = new { id = 5 },
            priority = new { id = 8 },
            start_date = "2026-01-01",
            due_date = "2026-01-02",
            parent = new { id = 19 },
            estimated_hours = 4.25m,
            done_ratio = 100,
            closed_on = "2026-01-02T05:00:00Z",
            updated_on = "2026-01-02T05:01:00Z",
            description = "private-description",
            custom_fields = new[] { new { id = 2, value = "4" }, new { id = 3, value = "private-field" } },
            relations = new[] { edge }
        };
        var parent = new
        {
            id = 10,
            project = new { id = 1 },
            tracker = new { id = 3 },
            status = new { id = 1 },
            subject = "後続"
        };
        var handler = new FakeHandler(uri => Json(uri.AbsolutePath switch
        {
            "/team/redmine/issues.json" when uri.Query.Contains("project_id=1") =>
                Page("issues", 0, 3, child, parent, new { id = 30, project = new { id = 3 } }),
            "/team/redmine/issues.json" => Page("issues", 0, 1, child),
            "/team/redmine/issues/10/relations.json" => JsonSerializer.Serialize(new
            {
                relations = new object[] { edge, new { id = 11, issue_id = 10, issue_to_id = 99, relation_type = "follows" } }
            }),
            "/team/redmine/time_entries.json" when uri.Query.Contains("project_id=1") =>
                Page("time_entries", 0, 3, Entry(1, 2), Entry(2, 3, 2), Entry(3, 1, 3)),
            "/team/redmine/time_entries.json" => Page("time_entries", 0, 1, Entry(2, 3, 2)),
            "/team/redmine/projects/2/versions.json" => """
                {"versions":[{"id":5},{"id":6,"project":{"id":1},"due_date":"2026-03-21"}],"total_count":2}
                """,
            _ => DefaultResponse(uri)
        }));
        using var reader = new RedmineReader(Root, Key, handler);
        var data = await reader.ReadAsync(new([1, 2, 2], new Dictionary<int, int> { [2] = 6 }, [2]));

        Assert.Equal(8, handler.Calls.Count);
        Assert.All(handler.Calls, uri => Assert.StartsWith(Root.AbsoluteUri + "/", uri.AbsoluteUri));
        foreach (var uri in handler.Calls.Where(u => u.AbsolutePath.EndsWith("/issues.json")))
        {
            Assert.Contains("include=relations", uri.Query);
            Assert.Contains("status_id=*", uri.Query);
        }
        Assert.Equal(new[] { 1, 2 }, data.Projects.Select(p => p.Id));
        Assert.True(data.Statuses.Single(s => s.Id == 5).Closed);
        Assert.Equal(2, data.Issues.Length);
        var completed = data.Issues.Single(i => i.Id == 20);
        Assert.Equal("甲", completed.WorkerName);
        Assert.Equal(4.25m, completed.Planned);
        Assert.Equal(100, completed.Progress);
        Assert.Equal(19, completed.ParentId);
        Assert.Equal(8, completed.PriorityId);
        Assert.Equal(new DateOnly(2026, 1, 2), completed.Due);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.Zero), completed.ClosedOn);
        Assert.Equal("4", Assert.Single(completed.Fields!).Value);
        Assert.Null(data.Issues.Single(i => i.Id == 10).Planned);
        Assert.Equal(2, data.Relations.Length);
        Assert.Contains(new RemoteRelation(9, 20, 10, "precedes", 2), data.Relations);
        Assert.Contains(new RemoteRelation(11, 10, 99, "follows"), data.Relations);
        Assert.Equal(2, data.Entries.Length);
        Assert.Contains(new RemoteEntry(2, 2, null, 7, new(2026, 1, 2), 3, 8), data.Entries);
        Assert.Equal(new RemoteVersion(6, 2, new(2026, 3, 21)), Assert.Single(data.Versions));
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(data));
    }

    [Fact]
    public async Task D01_DuplicateAcrossShortPagesRestartsBatchAndDiscardsEarlierValues()
    {
        int batches = 0;
        var handler = new FakeHandler(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/projects.json")) batches++;
            if (!uri.AbsolutePath.EndsWith("/time_entries.json")) return Json(DefaultResponse(uri));
            if (uri.Query.Contains("offset=0"))
                return Json(Page("time_entries", 0, 2, Entry(1, batches == 1 ? 7 : 2)));
            Assert.Contains("offset=1", uri.Query);
            return Json(Page("time_entries", 1, 2, batches == 1 ? Entry(1, 7) : Entry(2, 3)));
        });
        using var reader = new RedmineReader(Root, Key, handler);
        var data = await reader.ReadAsync(new([1]));
        Assert.Equal(2, batches);
        Assert.Equal(5m, data.Entries.Sum(e => e.Hours));
        Assert.Empty(data.Versions);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("count")]
    [InlineData("offset")]
    [InlineData("empty")]
    [InlineData("missing-total")]
    [InlineData("conflicting-child-entry")]
    public async Task D01_PersistentInconsistencyFailsAfterOneRetry(string reason)
    {
        var handler = new FakeHandler(uri =>
        {
            if (!uri.AbsolutePath.EndsWith("/time_entries.json")) return Json(DefaultResponse(uri));
            if (reason == "conflicting-child-entry")
                return Json(Page("time_entries", 0, 1, Entry(1, uri.Query.Contains("project_id=1") ? 7 : 3, 2)));
            if (uri.Query.Contains("offset=0")) return Json(Page("time_entries", 0, 2, Entry(1, 7)));
            return Json(reason switch
            {
                "duplicate" => Page("time_entries", 1, 2, Entry(1, 7)),
                "count" => Page("time_entries", 1, 3, Entry(2, 7)),
                "offset" => Page("time_entries", 0, 2, Entry(2, 7)),
                "empty" => Page("time_entries", 1, 2),
                _ => """{"time_entries":[]}"""
            });
        });
        using var reader = new RedmineReader(Root, Key, handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(new([1, 2])));
        Assert.Equal(2, handler.Calls.Count(uri => uri.AbsolutePath.EndsWith("/projects.json")));
    }

    [Fact]
    public async Task MissingProjectOrSelectedVersionFailsTheBatch()
    {
        var handler = new FakeHandler(uri => Json(uri.AbsolutePath.EndsWith("/versions.json")
            ? """{"versions":[]}""" : DefaultResponse(uri)));
        using var reader = new RedmineReader(Root, Key, handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(new([1, 3])));
        Assert.Single(handler.Calls);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync(new([1], new Dictionary<int, int> { [1] = 5 })));
    }

    [Theory]
    [InlineData(302)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(200)]
    [InlineData(0)]
    public async Task D02_RejectsIncompleteBatchWithoutLeakingServerOrTransportDetails(int code)
    {
        var handler = new FakeHandler(uri =>
        {
            if (!uri.Query.Contains("project_id=2")) return Json(DefaultResponse(uri));
            if (code == 0) throw new HttpRequestException("private-transport " + Key);
            return new HttpResponseMessage((HttpStatusCode)code)
            {
                Content = new StringContent("private-body " + Key),
                ReasonPhrase = "private-reason " + Key,
                Headers = { Location = new Uri("https://other.invalid") }
            };
        });
        using var reader = new RedmineReader(Root, Key, handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(new([1, 2])));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.DoesNotContain(Key, error.ToString());
        Assert.Equal(5, handler.Calls.Count);
    }

    [Theory]
    [InlineData("http://example.invalid")]
    [InlineData("http://localhost.example.invalid")]
    [InlineData("http://127.0.0.2")]
    [InlineData("ftp://localhost")]
    [InlineData("https://user:password@example.invalid")]
    [InlineData("https://example.invalid/?key=secret")]
    [InlineData("https://example.invalid/#secret")]
    public void UnsafeConnectionIsRejectedBeforeAnyRequest(string url)
    {
        Assert.Throws<ArgumentException>(() => new RedmineReader(new Uri(url), Key));
    }

    [Theory]
    [InlineData("http://localhost:3000")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("http://[::1]:3000")]
    public void LocalHttpStillDisablesRedirectsAndCookies(string url)
    {
        var handler = new HttpClientHandler();
        using var reader = new RedmineReader(new Uri(url), Key, handler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task InvalidScopeHeaderInjectionAndCancellationNeverSendRequests()
    {
        var handler = new FakeHandler(uri => Json(DefaultResponse(uri)));
        Assert.Throws<ArgumentException>(() => new RedmineReader(Root, "x\r\nOther: yes", handler));
        using var reader = new RedmineReader(Root, Key, handler);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(new([])));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(new([1]), new(true)));
        Assert.Empty(handler.Calls);
    }
}
