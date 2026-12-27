using System.Globalization;
using System.Text;
using Planning;
using Planning.Desktop;
using Planning.Redmine;

// Runs only against the nonce-marked, disposable SQLite database prepared by Run.ps1 -Step12.
internal static class WbsPilot
{
    internal static async Task Run(Uri root, Dictionary<string, string> config, string output)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var clock = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.FromHours(9));
        static DateOnly Day(int day) => new(2026, 12, day);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = limit.Token;
        var checks = new List<string>();
        void Check(bool ok, string text)
        {
            if (!ok) throw new InvalidDataException(text);
            checks.Add("OK  " + text);
            Console.WriteLine(text);
        }

        var target = config["project"];
        int projectId = int.Parse(target);
        int tracker = int.Parse(config["tracker"]);
        int standardField = int.Parse(config["standard"]);
        int skillField = int.Parse(config["skill"]);
        var staff = config["members"].Split(',').Select(int.Parse).ToArray();
        var settings = new ConnectionSettings(root.AbsoluteUri,config["projects"],config["members"],
            config["deadlines"],Standard:config["standard"],SkillField:config["skill"],Confirmed:true);
        var sync = new RemoteSync();
        async Task<Workspace> Read()
        {
            if (!await sync.RefreshAsync(settings, config["reader"], token, clock: clock))
                throw new InvalidDataException(sync.Failure);
            return sync.Current!;
        }
        var initial = await Read();
        var snapshot = initial.Remote!.Data;
        var load = snapshot.Issues.Single();
        Check(root.IsLoopback && snapshot.Projects.Length == 2 &&
              snapshot.Projects.Single(p => p.Id == projectId).Identifier == config["identifier"] &&
              config["identifier"].StartsWith("pilot-wbs-",StringComparison.Ordinal) &&
              snapshot.Projects.Single(p => p.Id == load.ProjectId).Identifier == "pilot-load" &&
              load.ProjectId != projectId && load.WorkerId == staff[0] && load.Planned == 6 &&
              snapshot.Relations.Length == 0 && snapshot.Entries.Length == 0,
            "仮環境の識別子、新規案件0件、既存保守1件・担当01の6時間を照合");
        Check(initial.Plan.Workers.Length == 15 && initial.Remote.Warnings.All(w => w.Code == "NoTasks"),
            "15名の通常勤務を取得し、空案件以外の警告なし");

        // Give two people the same ability to distinguish available time from skill.
        var input = initial.Plan;
        initial.Revise(input with { Workers = input.Workers.Select(w => w.Id == staff[0] || w.Id == staff[1]
            ? w with { Skills = ["調査"], Factors = new Dictionary<string,decimal> { ["調査"] = 1m } }
            : w).ToArray() });
        var request = new WbsRequest(target, "注文入力の改修", Day(7), 80, [
            new("調査",10,"調査",null,[],tracker),
            new("仕様書",20,"仕様書",staff[2],[1],tracker,0.75m),
            new("実装",40,"実装",staff[3],[2],tracker,1.25m),
            new("テスト",20,"テスト",staff[4],[3],tracker,1m),
            new("レビュー",10,"レビュー",staff[5],[4],tracker,1m)
        ]);
        var generated = Wbs.Generate(initial.Plan, request, token);
        var lines = generated.Lines;
        Check(lines.Length == 5 && lines.Select(l => l.Number).SequenceEqual([1,2,3,4,5]) &&
              lines.Select(l => l.Standard).SequenceEqual([8m,16m,32m,16m,8m]) && lines.Sum(l => l.Standard) == 80,
            "標準80人時を調査・仕様書・実装・テスト・レビューに8、16、32、16、8人時配分");
        Check(lines.Select(l => l.WorkerId).SequenceEqual(staff.Skip(1).Take(5)),
            "同じ係数でも既存作業がある担当01を避け、調査を担当02に自動配員");
        Check(lines.Select(l => l.Planned).SequenceEqual([8m,12m,40m,16m,8m]) && lines.Sum(l => l.Planned) == 84,
            "担当者の係数を一度だけ適用し、仕様書12人時・実装40人時、全体84人時");
        // Six hours each weekday. A successor can first work the next business day.
        Check(lines.Select(l => l.Start).SequenceEqual([Day(7),Day(9),Day(11),Day(22),Day(25)]) &&
              lines.Select(l => l.Due).SequenceEqual([Day(8),Day(10),Day(21),Day(24),Day(28)]) &&
              generated.After.Projects[target].Finish == Day(28),
            "1日6時間、土日休み、各先行工程の翌営業日開始で12月28日完了の手計算と一致");
        Check(generated.After.Feasible && generated.After.Works[load.Id].Finish == Day(7) &&
              generated.Before.Allocations.Where(a => a.WorkId == load.Id)
                  .SequenceEqual(generated.After.Allocations.Where(a => a.WorkId == load.Id)),
            "既存保守の全作業枠を維持して初期計画が成立");

        var batch = WbsOutput.Batch(generated,standardField,skillField);
        var preview = WbsOutput.Csv(generated,initial.Names);
        var scope = initial.Remote.Scope!;
        var receipt = await WbsPublisher.PublishAsync(root,config["editor"],scope,snapshot,batch,token);
        if (!receipt.Success) throw new InvalidDataException("WBS作成失敗 " + receipt.Message);
        Check(receipt.Attempted && receipt.ParentId > 0 && receipt.IssueIds.Count == 5 && receipt.Relations == 4,
            "REST APIで親チケット1件・子5件・先行関係4件を作成し、登録後に照合");

        var current = await Read();
        var data = current.Remote!.Data;
        var issues = data.Issues.ToDictionary(t => t.Id);
        int parentId = receipt.ParentId!.Value;
        Check(data.Issues.Length == 7 && issues[parentId].Subject == request.Subject &&
              issues[parentId].ParentId == null && current.Remote.Warnings.Length == 0 && current.Normal.Feasible,
            "閲覧者で再同期し、作成済みの親と既存案件を含む全7件を警告なしで取得");
        var rows = new List<string> { "工程番号,工程,親ID,子ID,先行チケットID,担当者ID,標準人時,予定人時,開始日,期日" };
        foreach (var line in lines)
        {
            var issue = issues[receipt.IssueIds[line.Number]];
            var work = current.Normal.Works[issue.Id];
            Check(issue.ProjectId == projectId && issue.ParentId == parentId && issue.TrackerId == tracker &&
                  issue.Subject == batch.Issues.Single(i => i.Number == line.Number).Subject &&
                  issue.WorkerId == line.WorkerId && issue.Planned == line.Planned && issue.Progress == 0 &&
                  issue.Start == line.Start && issue.Due == line.Due && work.Work.Skill == line.Phase.Skill &&
                  work.Work.Estimate.Standard == line.Standard && work.Effort.Remaining == line.Planned &&
                  work.Start == line.Start && work.Finish == line.Due,
                $"{line.Phase.Name}の親子・担当・標準工数・予定時間・日付と再計算結果がプレビューに一致");
            var predecessor = line.Number == 1 ? "" : receipt.IssueIds[line.Number - 1].ToString();
            rows.Add($"{line.Number},{line.Phase.Name},{parentId},{issue.Id},{predecessor},{issue.WorkerId}," +
                $"{work.Work.Estimate.Standard},{issue.Planned},{issue.Start:yyyy-MM-dd},{issue.Due:yyyy-MM-dd}");
        }
        Check(data.Relations.Length == 4 && Enumerable.Range(1,4).All(n => data.Relations.Any(r =>
                  r.From == receipt.IssueIds[n] && r.To == receipt.IssueIds[n+1] && r.Type == "precedes" && r.Delay == 0)),
            "先行関係4件の向き・接続先・遅延0をすべて照合");
        Check(!current.Normal.Works.ContainsKey(parentId) && current.Normal.Works.Values
                  .Where(w => w.Work.ProjectId == target).Sum(w => w.Effort.Remaining) == 84 &&
              current.Normal.Projects[target].Finish == Day(28),
            "再同期後も親を工数に重複計上せず、残り84人時・12月28日完了を維持");
        var existing = issues[load.Id];
        Check((existing with { Fields = load.Fields }) == load && existing.Fields!.SequenceEqual(load.Fields!) &&
              data.Entries.Length == 0 && current.Normal.Works[load.Id].Finish == Day(7),
            "既存チケットの登録項目・更新日時・日程に変化なし");
        var duplicate = await WbsPublisher.PublishAsync(root,config["editor"],scope,data,batch,token);
        Check(!duplicate.Success && !duplicate.Attempted && (await Read()).Remote!.Data.Issues.Length == 7,
            "再同期後に同名WBSを再送しようとしてもPOST前に停止し、作成済み件数を維持");
        var csv = new UTF8Encoding(true);
        File.WriteAllText(Path.Combine(output,"wbs.csv"),preview,csv);
        File.WriteAllLines(Path.Combine(output,"wbs-created.csv"),rows,csv);
        File.WriteAllLines(Path.Combine(output,"wbs-checks.txt"),checks,csv);
        Console.WriteLine($"STEP12: {checks.Count} checks passed");
    }
}
