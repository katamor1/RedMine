using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Planning.Desktop;

// Used exclusively by --verify and tests. No socket or credential is required.
internal sealed class RedmineFixture(int owner = 1, int actual = 6, bool denyTime = false) : HttpMessageHandler
{
    public static readonly DateTimeOffset At = new(2027, 2, 3, 9, 0, 0, TimeSpan.FromHours(9));
    public static readonly ConnectionSettings Settings = new("https://example.invalid/redmine/", "12", "1,2",
        "12=2027-02-05", Confirmed: true);

    public string Json(string path)
    {
        var relation = new { id = 67, issue_id = 101, issue_to_id = 102, relation_type = "precedes", delay = 0 };
        object body = path.Split('?')[0].Split('/').Last() switch
        {
            "projects.json" => new { total_count = 1, projects = new[] { new { id = 12, name = "在庫引当の改修", identifier = "stock" } } },
            "issue_statuses.json" => new { issue_statuses = new[] { new { id = 4, name = "対応中", is_closed = false } } },
            "issues.json" => new
            {
                total_count = 2,
                issues = new object[]
            {
                new { id = 101, project = new { id = 12 }, tracker = new { id = 8 }, status = new { id = 4 },
                    subject = "在庫引当の実装", description = "private-description", assigned_to = new { id = owner, name = owner == 1 ? "清水" : "青木" },
                    start_date = "2027-02-01", due_date = "2027-02-04", estimated_hours = 24, done_ratio = 50, relations = new[] { relation } },
                new { id = 102, project = new { id = 12 }, tracker = new { id = 9 }, status = new { id = 4 },
                    subject = "引当結果の確認", assigned_to = new { id = 2, name = "青木" },
                    start_date = "2027-02-04", due_date = "2027-02-05", estimated_hours = 4, done_ratio = 0, relations = new[] { relation } }
            }
            },
            "time_entries.json" => new
            {
                total_count = 2,
                time_entries = new object[]
            {
                new { id = 901, project = new { id = 12 }, issue = new { id = 101 }, user = new { id = 1 },
                    spent_on = "2027-02-02", hours = actual, comments = "private-comment" },
                new { id = 902, project = new { id = 12 }, user = new { id = 1 }, spent_on = "2027-02-02", hours = 2 }
            }
            },
            _ => throw new InvalidOperationException("Unexpected path")
        };
        return JsonSerializer.Serialize(body);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Get || !request.Headers.Contains("X-Redmine-API-Key"))
            throw new InvalidOperationException("Unexpected method or authentication");
        var path = request.RequestUri!.AbsolutePath;
        var deny = denyTime && path.EndsWith("time_entries.json", StringComparison.Ordinal);
        return Task.FromResult(new HttpResponseMessage(deny ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
        {
            Content = new StringContent(deny ? "private-error" : Json(path), Encoding.UTF8, "application/json")
        });
    }
}
