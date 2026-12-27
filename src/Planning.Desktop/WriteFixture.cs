using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Planning.Desktop;

// Only for --verify. Several independent clients see the same in-memory server.
// No web requests or file-system credentials are used by this fixture.
internal sealed class WriteFixture
{
    private readonly RedmineFixture source = new();
    private readonly JsonObject listing;
    internal int PutCount { get; private set; }

    public WriteFixture()
    {
        listing = JsonNode.Parse(source.Json("issues.json"))!.AsObject();
        foreach (var item in listing["issues"]!.AsArray()) item!["updated_on"] = "2027-02-02T01:00:00Z";
        listing["issues"]![1]!["start_date"] = "2027-02-05";
    }
    internal HttpMessageHandler Create() => new Connection(this);
    private sealed class Connection(WriteFixture state) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host != "example.invalid" || !request.Headers.Contains("X-Redmine-API-Key"))
                throw new InvalidOperationException("Unexpected verification endpoint");
            string json;
            if (path.EndsWith("/issues/102.json", StringComparison.Ordinal))
            {
                var issue = state.listing["issues"]![1]!;
                if (request.Method == HttpMethod.Put)
                {
                    var update = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!["issue"]!.AsObject();
                    if (update.Count != 2 || !update.ContainsKey("start_date") || !update.ContainsKey("due_date"))
                        throw new InvalidOperationException("Unexpected field selection");
                    foreach (var item in update) issue[item.Key] = item.Value?.DeepClone();
                    issue["updated_on"] = $"2027-02-03T01:00:{++state.PutCount:D2}Z";
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                json = new JsonObject { ["issue"] = issue.DeepClone() }.ToJsonString();
            }
            else
            {
                if (request.Method != HttpMethod.Get) throw new InvalidOperationException("Unexpected verification write");
                json = path.EndsWith("/issues.json", StringComparison.Ordinal) ? state.listing.ToJsonString() : state.source.Json(path);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
