using System.Globalization;
using System.Text;
using System.Text.Json;
using Planning;
using Planning.Desktop;
using Planning.Redmine;

// This runs only in the nonce-marked disposable Redmine container from Run.ps1 -Step16.
internal static class PortfolioPilot
{
    internal static async Task Run(Uri root, Dictionary<string,string> config, string output)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = limit.Token;
        var clock = new DateTimeOffset(2026,12,7,8,0,0,TimeSpan.FromHours(9));
        static DateOnly Day(int day) => new(2026,12,day);
        var checks = new List<string>();
        void Check(bool ok,string text)
        {
            if (!ok) throw new InvalidDataException(text);
            checks.Add("OK  "+text);
            Console.WriteLine(text);
        }

        var staff = config["members"].Split(',').Select(int.Parse).ToArray();
        int tracker = int.Parse(config["tracker"]), priority = int.Parse(config["priority"]);
        int standard = int.Parse(config["standard"]), skill = int.Parse(config["skill"]);
        var settings = new ConnectionSettings(root.AbsoluteUri,config["projects"],config["members"],config["deadlines"],
            Standard:config["standard"],SkillField:config["skill"],Confirmed:true,UrgentPriority:config["priority"]);
        async Task<Workspace> Read(ConnectionSettings input)
        {
            var sync = new RemoteSync();
            if (!await sync.RefreshAsync(input,config["reader"],token,clock:clock))
                throw new InvalidDataException(sync.Failure);
            return sync.Current!;
        }
        var initial = await Read(settings);
        var snapshot = initial.Remote!.Data;
        var scope = initial.Remote.Scope!;
        var parent = snapshot.Projects.Single();
        var load = snapshot.Issues.Single();
        Check(root.IsLoopback && parent.Identifier==config["identifier"] &&
              System.Text.RegularExpressions.Regex.IsMatch(parent.Identifier,"^pilot-team-[0-9a-f]{16}$") &&
              load.ProjectId==parent.Id && load.WorkerId==staff[0] && load.Planned==6 &&
              snapshot.Relations.Length==0 && snapshot.Entries.Length==0,
            "仮環境の識別子、既存保守1件と担当01の6時間を照合");
        Check(initial.Plan.Workers.Length==15 && initial.Remote.Warnings.Length==0 &&
              initial.Normal.Feasible && initial.Normal.Works[load.Id].Finish==Day(7),
            "15名の通常勤務と12月7日完了の既存保守を取得");

        var project = new NewProject("架空・見積検索の追加",parent.Identifier.Replace("pilot-team-","pilot-new-"),parent.Id);
        var plan = initial.Plan;
        var preview = plan with
        {
            Projects = [..plan.Projects,new Project(project.Identifier,Day(8))],
            Workers = plan.Workers.Select(w => w.Id==staff[0] || w.Id==staff[1] ? w with
                { Skills=["調査"],Factors=new Dictionary<string,decimal> { ["調査"]=1m } } : w).ToArray()
        };
        var request = new WbsRequest(project.Identifier,"見積検索",Day(7),12,[
            new("調査",50,"調査",null,[],tracker),
            new("実装",50,"実装",staff[2],[1],tracker,0.75m)
        ]) { NewProjectName=project.Name };
        var draft = Wbs.Generate(preview,request,token);
        var batch = WbsOutput.Batch(draft,standard,skill,priority);
        Check(batch.ProjectId==0 && !batch.Single && batch.UrgentPriorityId==null &&
              draft.Lines.Select(l => l.WorkerId).SequenceEqual(staff.Skip(1).Take(2)),
            "新規案件を仮配置し、担当01の先約を避けて調査を同じ係数の担当02に配員");
        Check(draft.Lines.Select(l => l.Planned).SequenceEqual([6m,4.5m]) &&
              draft.After.Projects[request.ProjectId].Finish==Day(8) &&
              draft.After.Works[load.Id].Finish==Day(7),
            "標準12人時を補正後10.5人時に配分し、既存保守の日程を維持して12月8日完了");
        Check(TransferSelection.IsCurrent(snapshot,(await Read(settings)).Remote!.Data),
            "プレビュー後も既存プロジェクトと登録チケットは不変");
        var receipt = await ProjectPublisher.PublishAsync(root,config["editor"],scope,snapshot,project,batch,token);
        if (!receipt.Success) throw new InvalidDataException(receipt.Message);
        Check(receipt.Attempted && receipt.ProjectId>0 && receipt.Tickets is
            { Success:true,Attempted:true,ParentId:>0,IssueIds.Count:2,Relations:1 },
            "新規プロジェクト1件と親1件・子2件・先行関係1件を作成");
        int id = receipt.ProjectId!.Value;
        var tickets = receipt.Tickets!;
        using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect=false,UseCookies=false }) { BaseAddress=root })
        {
            client.DefaultRequestHeaders.Add("X-Redmine-API-Key",config["reader"]);
            using var doc = JsonDocument.Parse(await client.GetStringAsync($"projects/{id}.json",token));
            var info = doc.RootElement.GetProperty("project");
            Check(info.GetProperty("id").GetInt32()==id && info.GetProperty("identifier").GetString()==project.Identifier &&
                  info.GetProperty("name").GetString()==project.Name && !info.GetProperty("is_public").GetBoolean() &&
                  info.GetProperty("parent").GetProperty("id").GetInt32()==parent.Id && info.GetProperty("inherit_members").GetBoolean(),
                "閲覧者で再取得し、名称・識別子・非公開・親案件とメンバー継承を確認");
        }
        var expanded = settings with { Projects=$"{settings.Projects},{id}", Deadlines=$"{settings.Deadlines},{id}=2026-12-08" };
        var after = await Read(expanded);
        var data = after.Remote!.Data;
        Check(data.Projects.Length==2 && data.Issues.Length==4 && after.Remote.Warnings.Length==0 &&
              data.Issues.Single(t => t.Id==tickets.ParentId).Subject==request.Subject && !after.Normal.Works.ContainsKey(tickets.ParentId!.Value) &&
              after.Normal.Feasible && after.Normal.Projects[id.ToString()].Finish==Day(8),
            "閲覧者で再同期し、親を二重計上せず既存・新規案件を警告なしで再計算");
        foreach (var line in draft.Lines)
        {
            var issue = data.Issues.Single(i => i.Id==tickets.IssueIds[line.Number]);
            var result = after.Normal.Works[issue.Id];
            Check(issue.ProjectId==id && issue.ParentId==tickets.ParentId && issue.WorkerId==line.WorkerId &&
                  issue.Start==line.Start && issue.Due==line.Due && issue.Planned==line.Planned &&
                  result.Work.Estimate.Standard==line.Standard && result.Work.Skill==line.Phase.Skill &&
                  !result.Work.Urgent && result.Start==line.Start && result.Finish==line.Due,
                $"{line.Phase.Name}の親子・担当・工数・登録日程と完了予測を仮配置と照合");
        }
        var edge = data.Relations.Single();
        Check(edge.From==tickets.IssueIds[1] && edge.To==tickets.IssueIds[2] && edge.Type=="precedes" && edge.Delay==0,
            "調査から実装への先行関係を照合");
        var duplicate = await ProjectPublisher.PublishAsync(root,config["editor"],scope,snapshot,project,batch,token);
        Check(!duplicate.Success && !duplicate.Attempted && duplicate.Message.Contains("識別子"),
            "同じプロジェクト識別子の再登録を送信前に停止");

        // A real interruption displaces three hours of existing work. Only the new ticket is written.
        var urgent = new WbsRequest(id.ToString(),"割り込み・見積検索の復旧",Day(7),3,[
            new("調査",100,"調査",staff[0],[],tracker,1m)
        ]) { Single=true,Urgent=true };
        var proposal = Wbs.Generate(after.Plan,urgent,token);
        var single = WbsOutput.Batch(proposal,standard,skill,priority);
        Check(single.Single && single.UrgentPriorityId==priority && single.Issues.Single().Subject==urgent.Subject &&
              proposal.Lines.Single().Due==Day(7) && proposal.Before.Works[load.Id].Finish==Day(7) &&
              proposal.After.Works[load.Id].Finish==Day(8),
            "担当01に緊急単票3時間を仮配置し、既存保守の完了予測が12月7日から8日へ後退");
        var created = await WbsPublisher.PublishAsync(root,config["editor"],after.Remote.Scope!,data,single,token);
        if (!created.Success) throw new InvalidDataException(created.Message);
        Check(created.Attempted && created.ParentId==null && created.IssueIds.Count==1 && created.Relations==0,
            "既存案件に親や先行関係を増やさず割り込みチケット1件を追加");
        var final = await Read(expanded);
        var resultData = final.Remote!.Data;
        var rush = resultData.Issues.Single(i => i.Id==created.IssueIds[1]);
        Check(rush.ProjectId==id && rush.ParentId==null && rush.Subject==urgent.Subject && rush.WorkerId==staff[0] &&
              rush.PriorityId==priority && rush.Planned==3 && rush.Start==Day(7) && rush.Due==Day(7) &&
              final.Normal.Works[rush.Id].Work.Urgent && final.Normal.Works[rush.Id].Finish==Day(7),
            "再同期後も割り込み単票の緊急優先度・担当・工数・当日完了が一致");
        Check(final.Remote.Warnings.Length==0 && final.Normal.Works[load.Id].Finish==Day(8) &&
              final.Normal.Works[tickets.IssueIds[2]].Finish==Day(8) && final.Normal.Feasible,
            "再同期後の既存保守と新規案件の完了予測が仮配置と一致");
        Check(resultData.Issues.Length==5 && TransferSelection.IsCurrent(data,
              resultData with { Issues=resultData.Issues.Where(t => t.Id!=rush.Id).ToArray() }) &&
              TransferSelection.IsCurrent(snapshot,(await Read(settings)).Remote!.Data),
            "既存保守の登録日程・更新日時・工数を変更せず、新規案件の先行関係とチケットも維持");
        var retry = await WbsPublisher.PublishAsync(root,config["editor"],final.Remote.Scope!,resultData,single,token);
        Check(!retry.Success && !retry.Attempted && TransferSelection.IsCurrent(resultData,(await Read(expanded)).Remote!.Data),
            "同じ割り込み単票の再登録を送信前に停止し、2案件・5チケットを維持");

        var csv = new UTF8Encoding(true);
        var rows = new List<string> { "区分,案件ID,チケットID,親ID,担当者ID,予定人時,優先度ID,登録開始,登録期日,割込前完了,割込後予測,再同期完了" };
        foreach (var key in new[] { load.Id,tickets.IssueIds[1],tickets.IssueIds[2],rush.Id })
        {
            var issue = resultData.Issues.Single(t => t.Id==key);
            var kind = key==rush.Id ? "割り込み" : key==load.Id ? "既存" : "新規工程";
            int staged = key==rush.Id ? proposal.Lines[0].WorkId : key;
            rows.Add($"{kind},{issue.ProjectId},{key},{issue.ParentId},{issue.WorkerId},{issue.Planned},{issue.PriorityId}," +
                $"{issue.Start:yyyy-MM-dd},{issue.Due:yyyy-MM-dd},{after.Normal.Works.GetValueOrDefault(key)?.Finish:yyyy-MM-dd}," +
                $"{proposal.After.Works[staged].Finish:yyyy-MM-dd},{final.Normal.Works[key].Finish:yyyy-MM-dd}");
        }
        File.WriteAllLines(Path.Combine(output,"project.csv"),rows,csv);
        File.WriteAllLines(Path.Combine(output,"project-checks.txt"),checks,csv);
        Console.WriteLine($"STEP16: {checks.Count} checks passed");
    }
}
