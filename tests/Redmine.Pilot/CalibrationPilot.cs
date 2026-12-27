using System.Globalization;
using System.Text;
using Planning;
using Planning.Desktop;

// Only a read-only account in the nonce-marked, disposable STEP13 database is supplied.
internal static class CalibrationPilot
{
    internal static async Task Run(Uri root, Dictionary<string,string> config, string output)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var clock = new DateTimeOffset(2026,12,7,8,0,0,TimeSpan.FromHours(9));
        static DateOnly Day(int d) => new(2026,12,d);
        var checks = new List<string>();
        void Check(bool ok,string name)
        {
            if (!ok) throw new InvalidDataException(name);
            checks.Add("OK  " + name);
            Console.WriteLine(name);
        }

        var target = config["project"];
        var staff = config["members"].Split(',').Select(int.Parse).ToArray();
        string[] skills = ["調査","仕様書","実装","テスト","レビュー"];
        decimal[] factors = [1m,0.75m,1.25m,1m,1m];
        decimal[] standard = [8,20,28,16,8];
        decimal[] actual = [8,15,35,16,8];
        decimal[] shares = [10,25,35,20,10];
        var settings = new ConnectionSettings(root.AbsoluteUri,config["projects"],config["members"],
            config["deadlines"],Standard:config["standard"],SkillField:config["skill"],Confirmed:true);
        var sync = new RemoteSync();
        async Task<Workspace> Read()
        {
            if (!await sync.RefreshAsync(settings,config["key"],limit.Token,clock:clock))
                throw new InvalidDataException(sync.Failure);
            return sync.Current!;
        }
        var ws = await Read();
        var info = ws.Remote!;
        var snapshot = info.Data;
        var plan = ws.Plan;
        Check(root.IsLoopback && config["identifier"].StartsWith("pilot-calibration-",StringComparison.Ordinal) &&
              snapshot.Projects.Single(p => p.Id == int.Parse(target)).Identifier == config["identifier"] &&
              snapshot.Projects.Length == 5 && snapshot.Projects.Count(p => p.Identifier.StartsWith("pilot-history-",StringComparison.Ordinal)) == 3 &&
              plan.Workers.Length == 15 && !plan.Works.Any(w => w.ProjectId == target) &&
              info.Warnings.Length == 1 && info.Warnings.Single().Code == "NoTasks",
            "仮環境の識別子、過去3案件、空の新規案件、保守案件、担当15名を確認");
        var load = plan.Works.Single(w => !w.Estimate.Completed);
        Check(load.WorkerId == staff[2] && load.Estimate.Standard == 8 && load.Estimate.Planned == 6 &&
              ws.Normal.Works[load.Id].Finish == Day(7),
            "実装担当の既存保守は標準8人時、補正済み予定6人時、12月7日完了見込み");
        var history = plan.Works.Where(w => w.Estimate.Completed).ToArray();
        Check(history.Length == 15 && history.Sum(w => w.Estimate.Standard) == 240 &&
              history.Sum(w => w.Estimate.Planned) == 246 && snapshot.Entries.Length == 48 &&
              snapshot.Entries.Sum(e => e.Hours) == 246,
            "完了15工程の標準240人時、補正済み予定246人時、実績48明細246人時を照合");

        // Preserve the exact same five eligible workers before/after. Only their
        // skill coefficients and the draft percentages may change.
        for (int i=0; i<skills.Length; i++)
        {
            int index = Array.FindIndex(plan.Workers,w => w.Id == staff[i]);
            plan.Workers[index] = plan.Workers[index] with
                { Skills=[skills[i]], Factors=new Dictionary<string,decimal> { [skills[i]]=1m } };
        }
        ws.Revise(plan);
        var draft = WbsDraft.Create(ws);
        draft.ProjectId = target;
        draft.Subject = "注文検索の追加";
        draft.Start = "2026-12-07";
        draft.Amount = "90";
        foreach (var row in draft.Rows) row.Tracker = config["tracker"];
        WbsResult Generate(Workspace source) =>
            Wbs.Generate(WbsDraft.Input(source,target),draft.Read(),limit.Token);
        var before = Generate(ws);
        Check(before.Lines.Select(l => l.Phase.Percent).SequenceEqual([10m,20m,40m,20m,10m]) &&
              before.Lines.Select(l => l.Planned).SequenceEqual([9m,18m,36m,18m,9m]) &&
              before.Lines.Select(l => l.Due).SequenceEqual([Day(8),Day(11),Day(21),Day(24),Day(28)]) &&
              before.After.Projects[target].LateDays is null or 0,
            "補正前は初期配分と係数1で予定90人時、合意納期の12月28日に完了");
        var since = new DateOnly(2026,9,1);
        var recent = CalibrationStudy.Calculate(ws,draft,new(2026,11,1));
        Check(recent.Shares.Length == 0 && recent.Factors.All(f => f.Proposed == null),
            "対象を11月以降に絞ると完了案件が不足し、能力係数と配分の提案を保留");
        var advice = CalibrationStudy.Calculate(ws,draft,since);
        Check(advice.CompleteProjects == 3 && advice.UsedTickets == 15 &&
              advice.SkippedTickets == 1 && advice.Factors.Length == 5,
            "9月以降の完了3案件15工程を対象とし、未完了の保守を除外");
        for (int i=0; i<skills.Length; i++)
        {
            var row = advice.Factors.Single(f => f.Skill == skills[i] && f.WorkerId == staff[i]);
            Check(row.Projects == 3 && row.Tickets == 3 && row.Standard == standard[i]*3 &&
                  row.Actual == actual[i]*3 && row.Current == 1m && row.Proposed == factors[i],
                $"{skills[i]}の3件を照合し、実績÷標準の中央値は{factors[i]}");
        }
        Check(advice.Shares.Length == 5 &&
              skills.Select(code => advice.Shares.Single(s => s.Skill == code).Percent).SequenceEqual(shares),
            "個人差を除いた案件別の比率から工程配分10、25、35、20、10%を算出");
        Check(WbsOutput.Csv(Generate(ws),ws.Names) == WbsOutput.Csv(before,ws.Names),
            "集計と確認だけではWBSを変更しない");
        var selected = advice.Factors.Where(f => f.Proposed != null && f.Proposed != f.Current).ToArray();
        CalibrationStudy.Apply(ws,draft,advice,selected,true);
        var after = Generate(ws);
        Check(after.Lines.Select(l => l.WorkerId).SequenceEqual(staff.Take(5)) &&
              after.Lines.Select(l => l.Factor).SequenceEqual(factors) &&
              after.Lines.Select(l => l.Phase.Percent).SequenceEqual(shares),
            "変更する係数2件と工程配分を適用し、5工程の自動配員と係数を照合");
        Check(after.Lines.Select(l => l.Standard).SequenceEqual([9m,22.5m,31.5m,18m,9m]) &&
              after.Lines.Sum(l => l.Standard) == 90 &&
              after.Lines.Select(l => l.Planned).SequenceEqual([9m,17m,39.5m,18m,9m]) &&
              after.Lines.Sum(l => l.Planned) == 92.5m,
            "標準90人時を維持し、仕様書16.875から17人時、実装39.375から39.5人時へ切り上げ、予定92.5人時");
        Check(after.Lines.Select(l => l.Start).SequenceEqual([Day(7),Day(9),Day(14),Day(23),Day(28)]) &&
              after.Lines.Select(l => l.Due).SequenceEqual([Day(8),Day(11),Day(22),Day(25),Day(29)]) &&
              after.After.Projects[target].LateDays == 1,
            "1日6時間、土日休み、先行工程の翌営業日開始で12月29日完了、納期1日超過の手計算と一致");
        var unchanged = after.After.Works[load.Id];
        Check(unchanged.Work.Estimate.Planned == 6 && unchanged.Effort.Remaining == 6 && unchanged.Finish == Day(7) &&
              before.After.Allocations.Where(a => a.WorkId == load.Id)
                  .SequenceEqual(after.After.Allocations.Where(a => a.WorkId == load.Id)),
            "実装の係数が1.25になっても既存保守の補正済み予定6人時と日程を維持");
        var csv = CalibrationStudy.Csv(advice,ws.Names);
        var original = WbsOutput.Csv(before,ws.Names);
        var corrected = WbsOutput.Csv(after,ws.Names);
        var current = await Read();
        var refreshed = current.Remote!.Data;
        Check(refreshed.Issues.Length == snapshot.Issues.Length &&
              refreshed.Issues.All(i => snapshot.Issues.Any(p => (p with { Fields=i.Fields }) == i &&
                  p.Fields!.SequenceEqual(i.Fields!))) && refreshed.Entries.SequenceEqual(snapshot.Entries),
            "閲覧専用で再同期し、登録値・更新日時・実績明細すべてが変わらないことを照合");
        Check(WbsOutput.Csv(Generate(current),current.Names) == corrected,
            "再同期後も同じWBSを再現し、既存の予定時間を二重補正しない");
        var utf8 = new UTF8Encoding(true);
        File.WriteAllText(Path.Combine(output,"calibration.csv"),csv,utf8);
        File.WriteAllText(Path.Combine(output,"before-wbs.csv"),original,utf8);
        File.WriteAllText(Path.Combine(output,"after-wbs.csv"),corrected,utf8);
        File.WriteAllLines(Path.Combine(output,"calibration-checks.txt"),checks,utf8);
        Console.WriteLine($"STEP13: {checks.Count} checks passed");
    }
}
