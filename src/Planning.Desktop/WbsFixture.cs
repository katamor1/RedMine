using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Planning.Desktop;

// Only used by the offline WPF verifier. All clients share one initially empty project.
internal sealed class WbsFixture
{
    private readonly List<JsonObject> issues = [];
    private readonly RedmineFixture source = new();
    private JsonObject? created;
    internal int Posts { get; private set; }
    internal HttpMessageHandler Create() => new Connection(this);

    private sealed class Connection(WbsFixture data) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host != "example.invalid" || !request.Headers.Contains("X-Redmine-API-Key"))
                throw new InvalidOperationException("Unexpected destination");
            if (request.Method == HttpMethod.Get)
            {
                if (path.EndsWith("/projects/incident-16.json") || path.EndsWith("/projects/16.json"))
                    return data.created == null ? Reply("{}",HttpStatusCode.NotFound) :
                        Reply(JsonSerializer.Serialize(new { project=data.created }),HttpStatusCode.OK);
                if (path.EndsWith("/projects.json") && data.created != null)
                {
                    var list=JsonNode.Parse(data.source.Json(path))!;
                    list["projects"]!.AsArray().Add(data.created.DeepClone());
                    list["total_count"]=2;
                    return Reply(list.ToJsonString(),HttpStatusCode.OK);
                }
                int projectId=request.RequestUri.Query.Contains("project_id=16&") ? 16 : 12;
                var matching=data.issues.Where(i => i["project"]!["id"]!.GetValue<int>()==projectId).ToArray();
                string json = path.Split('/').Last() switch
                {
                    "issues.json" => JsonSerializer.Serialize(new { total_count=matching.Length,issues=matching }),
                    "time_entries.json" => """{"total_count":0,"time_entries":[]}""",
                    _ => data.source.Json(path)
                };
                return Reply(json,HttpStatusCode.OK);
            }
            if (request.Method != HttpMethod.Post) throw new InvalidOperationException("Unexpected method");
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
            data.Posts++;
            if (path.EndsWith("/projects.json"))
            {
                var project=body["project"]!.AsObject();
                if (project["is_public"]!.GetValue<bool>() || !project["inherit_members"]!.GetValue<bool>() ||
                    project["parent_id"]!.GetValue<int>()!=12) throw new InvalidOperationException("Unexpected project settings");
                project["id"]=16;
                project["parent"]=new JsonObject { ["id"]=12 };
                data.created=project;
                return Reply(body.ToJsonString(),HttpStatusCode.Created);
            }
            if (path.EndsWith("/issues.json",StringComparison.Ordinal))
            {
                var input = body["issue"]!;
                var issue = new JsonObject
                {
                    ["id"]=data.issues.Count+1,["subject"]=input["subject"]!.DeepClone(),
                    ["project"]=new JsonObject { ["id"]=input["project_id"]!.DeepClone() },
                    ["status"]=new JsonObject { ["id"]=4 },
                    ["tracker"]=new JsonObject { ["id"]=input["tracker_id"]!.DeepClone() },
                    ["updated_on"]="2027-02-03T00:01:00Z",["done_ratio"]=0,["relations"]=new JsonArray()
                };
                if (input["parent_issue_id"] != null)
                    issue["parent"]=new JsonObject { ["id"]=input["parent_issue_id"]!.DeepClone() };
                if (input["priority_id"] != null)
                    issue["priority"]=new JsonObject { ["id"]=input["priority_id"]!.DeepClone() };
                if (input["assigned_to_id"] != null)
                {
                    issue["assigned_to"]=new JsonObject { ["id"]=input["assigned_to_id"]!.DeepClone() };
                    foreach (string k in new[] {"start_date","due_date","estimated_hours"})
                        issue[k]=input[k]!.DeepClone();
                }
                data.issues.Add(issue);
                return Reply(JsonSerializer.Serialize(new { issue }),HttpStatusCode.Created);
            }
            var relation = body["relation"]!.AsObject();
            int from = int.Parse(path.Split('/')[^2]);
            int to = relation["issue_to_id"]!.GetValue<int>();
            relation["issue_id"]=from;
            relation["id"]=data.Posts;
            foreach (int id in new[] {from,to}) data.issues[id-1]["relations"]!.AsArray().Add(relation.DeepClone());
            return Reply(body.ToJsonString(),HttpStatusCode.Created);
        }
        private static HttpResponseMessage Reply(string body,HttpStatusCode code) =>
            new(code) { Content = new StringContent(body,Encoding.UTF8,"application/json") };
    }
}
