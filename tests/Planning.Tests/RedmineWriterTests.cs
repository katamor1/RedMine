using System.Net;
using System.Text.Json;
using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public class RedmineWriterTests
{
    private static readonly Uri Root = new("https://example.invalid/team/redmine");
    private const string Key = "test-api-secret";
    private static readonly TicketState Before = new(42, 1, 2, 35, 8, new(2026, 2, 1), new(2026, 2, 4),
        4.25m, new(2026, 1, 31, 12, 0, 0, TimeSpan.Zero));
    private const string Issue = """
        {"issue":{"id":42,"project":{"id":1},"status":{"id":2},"done_ratio":35,
        "assigned_to":{"id":8},"start_date":"2026-02-01","due_date":"2026-02-04",
        "estimated_hours":4.25,"updated_on":"2026-01-31T21:00:00+09:00","description":"private-body"}}
        """;

    private sealed class FakeHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(Root.AbsoluteUri + "/issues/42.json", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Key, Assert.Single(request.Headers.GetValues("X-Redmine-API-Key")));
            Assert.False(request.Headers.Contains("Cookie"));
            if (request.Method == HttpMethod.Get) Assert.True(request.Headers.CacheControl?.NoCache);
            if (request.Method == HttpMethod.Put)
                Assert.Equal("application/json", request.Content!.Headers.ContentType?.MediaType);
            Calls.Add((request.Method, request.Content == null ? null : await request.Content.ReadAsStringAsync(token)));
            return respond();
        }
    }

    [Fact]
    public async Task GetReadsTheRequestedIssueAfreshAndPreservesNulls()
    {
        string body = Issue;
        var handler = new FakeHandler(() => new(HttpStatusCode.OK) { Content = new StringContent(body) });
        using var writer = new RedmineWriter(Root, Key, handler);
        Assert.Equal(Root.AbsoluteUri + "/", writer.Root.AbsoluteUri);
        Assert.Equal(Before, await writer.ReadAsync(42, default));
        body = """
            {"issue":{"id":42,"project":{"id":1},"status":{"id":2},"assigned_to":null,
            "estimated_hours":null,"updated_on":"2026-01-31T12:00:00Z"}}
            """;
        Assert.Equal(Before with { Progress = null, WorkerId = null, Start = null, Due = null, Planned = null },
            await writer.ReadAsync(42, default));
        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Null(call.Body);
        });
    }

    [Theory]
    [InlineData("\"id\":42", "\"id\":41")]
    [InlineData("\"id\":42", "\"id\":42,\"id\":42")]
    [InlineData("\"id\":1", "\"id\":0")]
    [InlineData("\"status\"", "\"missing\"")]
    [InlineData("\"id\":8", "\"id\":-1")]
    [InlineData("35", "101")]
    [InlineData("4.25", "-1")]
    [InlineData("2026-02-01", "2026-02-05")]
    [InlineData("2026-02-04", "private-date")]
    [InlineData("updated_on", "missing")]
    [InlineData("+09:00", "")]
    [InlineData("2026-01-31", "private-date")]
    public async Task GetRejectsInvalidOrAmbiguousTicketData(string original, string replacement)
    {
        var handler = new FakeHandler(() => new(HttpStatusCode.OK)
            { Content = new StringContent(Issue.Replace(original, replacement)) });
        using var writer = new RedmineWriter(Root, Key, handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => writer.ReadAsync(42, default));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task PutIncludesOnlyChangedFieldsAndRestoresExplicitNulls()
    {
        var handler = new FakeHandler(() => new(HttpStatusCode.NoContent));
        using var writer = new RedmineWriter(Root, Key, handler);
        var blank = Before with { WorkerId = null, Start = null, Due = null, Planned = null };
        await writer.PutAsync(Before, Before with { Due = new(2026, 2, 3) }, default);
        await writer.PutAsync(blank, Before, default);
        await writer.PutAsync(Before, blank, default);
        Assert.Collection(handler.Calls,
            call => Check(call, """{"issue":{"due_date":"2026-02-03"}}"""),
            call => Check(call, """
                {"issue":{"assigned_to_id":8,"start_date":"2026-02-01","due_date":"2026-02-04","estimated_hours":4.25}}
                """),
            call => Check(call, """
                {"issue":{"assigned_to_id":null,"start_date":null,"due_date":null,"estimated_hours":null}}
                """));

        static void Check((HttpMethod Method, string? Body) call, string json)
        {
            Assert.Equal(HttpMethod.Put, call.Method);
            using var expected = JsonDocument.Parse(json);
            using var actual = JsonDocument.Parse(call.Body!);
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        }
    }

    [Fact]
    public async Task InvalidInputNoOpAndPreCancellationNeverReachRedmine()
    {
        var handler = new FakeHandler(() => new(HttpStatusCode.OK));
        using var writer = new RedmineWriter(Root, Key, handler);
        var change = Before with { WorkerId = 9 };
        TicketState[] invalid =
        [
            Before, change with { Id = 41 }, change with { ProjectId = 2 }, change with { StatusId = 1 },
            change with { Progress = null }, change with { UpdatedOn = Before.UpdatedOn.AddMinutes(1) },
            change with { WorkerId = 0 }, change with { Planned = -1 }, change with { Start = new(2026, 2, 5) }
        ];
        foreach (var after in invalid)
            await Assert.ThrowsAsync<ArgumentException>(() => writer.PutAsync(Before, after, default));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.ReadAsync(0, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.ReadAsync(42, new(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.PutAsync(Before, change, new(true)));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(500)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task FailedPutNeverRetriesOrLeaksServerDetails(int code)
    {
        string details = $"private-details {Root} {Key}";
        var handler = new FakeHandler(() => code switch
        {
            0 => throw new HttpRequestException(details),
            -1 => throw new TaskCanceledException(details),
            _ => new((HttpStatusCode)code)
            {
                ReasonPhrase = details,
                Content = new StringContent(details),
                Headers = { Location = new Uri("https://other.invalid") }
            }
        });
        using var writer = new RedmineWriter(Root, Key, handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            writer.PutAsync(Before, Before with { Planned = 5 }, default));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.DoesNotContain("invalid/", error.ToString());
        Assert.DoesNotContain(Key, error.ToString());
        Assert.Single(handler.Calls);
    }

    [Fact]
    public void ConnectionUsesTheSameRestrictionsAsTheReader()
    {
        Assert.Throws<ArgumentException>(() => new RedmineWriter(new("http://example.invalid"), Key));
        Assert.Throws<ArgumentException>(() => new RedmineWriter(Root, "key\r\nOther: yes"));
        var handler = new SocketsHttpHandler();
        using var writer = new RedmineWriter(Root, Key, handler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }
}
