using System.Globalization;
using System.Text;
using Planning;
using Planning.Desktop;

// STEP15 reuses the read-only STEP14 history. All skill/shift variants are local.
internal static class RankingPilot
{
    internal static async Task Run(Uri root, Dictionary<string,string> config, string output)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var clock = new DateTimeOffset(2026,12,7,8,0,0,TimeSpan.FromHours(9));
        static DateOnly Day(int day) => new(2026,12,day);
        var since = new DateOnly(2026,9,1);
        var checks = new List<string>();
        void Check(bool ok,string text)
        {
            if (!ok) throw new InvalidDataException(text);
            checks.Add("OK  " + text);
            Console.WriteLine(text);
        }

        var target = config["project"];
        var members = config["members"].Split(',').Select(int.Parse).ToArray();
        var owner = members[0];
        var alternate = members[1];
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
        var plan = ws.Plan;
        var snapshot = ws.Remote!.Data;
        Check(root.IsLoopback && config["identifier"].StartsWith("pilot-risk-",StringComparison.Ordinal) &&
              snapshot.Projects.Length == 11 &&
              snapshot.Projects.Single(p => p.Id == int.Parse(target)).Identifier == config["identifier"] &&
              snapshot.Projects.Count(p => p.Identifier.StartsWith("pilot-prior-",StringComparison.Ordinal)) == 10,
            "使い捨ての仮環境で現行1案件・過去10案件を確認");
        var task = plan.Works.Single(w => !w.Estimate.Completed);
        Check(plan.Workers.Length == 15 && ws.Remote.Warnings.Length == 0 && task.ProjectId == target &&
              !task.Estimate.IsStarted && task.WorkerId == owner && task.Skill == "実装" &&
              task.Estimate.Standard == 10 && task.Estimate.Planned == 12 && task.Due == Day(8),
            "15名の名簿と担当01の未着手実装、標準10人時、予定12人時、12月8日納期を確認");
        var history = plan.Works.Where(w => w.Estimate.Completed).OrderBy(w => w.Finished).ToArray();
        decimal[] actual = [6,9,10,11,12,12,15,18,21,24];
        Check(history.Length == 10 && history.All(w => w.WorkerId == owner && w.Skill == task.Skill &&
              w.Estimate.Planned == 12) && snapshot.Entries.Length == 25 &&
              snapshot.Entries.Sum(e => e.Hours) == 138 && history.Select(w =>
                  w.Estimate.Entries!.Sum(e => e.Hours)).SequenceEqual(actual),
            "過去10案件の実績25明細・計138人時を手計算用データと照合");

        Plan WithAlternate(Plan input) => input with
        {
            Workers = input.Workers.Select(w => w.Id == alternate ? w with
                { Skills=[task.Skill], Factors=new Dictionary<string,decimal> { [task.Skill]=0.9m } } : w).ToArray()
        };
        Plan WithShift(bool approved) => plan with
        {
            Workers = plan.Workers.Select(w => w.Id == owner ? w with
                { ExtraLimit=3m, Offers=[new Extra(owner,[Period.On(Day(7),16,19)],approved)] } : w).ToArray()
        };
        RiskComparison Rank(Plan input,decimal preparation = 0) =>
            RiskRanking.Calculate(input,target,since,preparation:preparation,token:limit.Token);
        var eligible = WithAlternate(plan);
        Check(eligible.Workers.Where(w => w.Skills.Contains(task.Skill)).Select(w => w.Id)
            .Order().SequenceEqual(new[] { owner,alternate }.Order()),
            "当該工程の担当候補を現担当と係数0.9の担当02に限定");
        var result = Rank(eligible);
        var baseline = result.Baseline;
        Check(result.Hold == null && baseline.IsBaseline && baseline.Risk.Baseline == Day(8) &&
              baseline.Risk.Samples == 10 && baseline.Risk.LatePercent == 40 && baseline.Risk.P80 == Day(9),
            "元案は納期当日完了、10件中4件超過、P80は12月9日");
        Check(result.Rows.Count(row => row.IsBaseline) == 1 && result.Best is { IsBaseline:false } &&
              result.Pending == null && result.Best.Reassignments == 1,
            "基準案を比較に残し、未着手の代行1件を承認不要の推奨として選択");
        var best = result.Best!;
        var assigned = best.Result.Works[task.Id];
        Check(assigned.Work.WorkerId == alternate && assigned.Effort.Remaining == 9 &&
              best.Result.Changes.OfType<Reassign>().Single().ToWorker == alternate &&
              !best.Result.Changes.Any(c => c is Handover) && best.Preparation == 0,
            "担当02は標準10人時×0.9で9人時、途中交代と既存の予定時間への再補正はなし");
        Check(best.Risk.Baseline == baseline.Risk.Baseline && best.Risk.P80 == Day(9) &&
              best.Risk.LatePercent == 30 && best.Risk.LateCases == 3 && best.Risk.Samples == 10,
            "代行で基準完了日が変わらなくても、超過率は40%から30%に低下");
        var expected = history.Select((w,i) => (w.ProjectId, End:Day(6+(int)decimal.Ceiling(9*actual[i]/12/6))))
            .ToDictionary(item => item.ProjectId,item => item.End);
        Check(best.Risk.Cases.All(c => expected[c.ProjectId] == c.Finish) &&
              baseline.Risk.Cases.Select(c => c.ProjectId).ToHashSet().SetEquals(best.Risk.Cases.Select(c => c.ProjectId)),
            "元案と代行で同じ10案件を再現し、全完了日を平日6時間の手計算と照合");
        Check(best.Risk.Factors.Single().Personal == 0 && best.Risk.Confidence == "低" &&
              baseline.Risk.Factors.Single().Personal == 10 && baseline.Risk.Confidence == "中",
            "同じ工程の他者実績を参照する代行の信頼度は低、元案は中");
        Check(best.Overtime == 0 && best.Holiday == 0 && !best.Risk.Conditional &&
              best.OtherDelayed == 0 && best.OtherLateCases == 0,
            "推奨案は追加勤務なし、承認待ちなし、他案件の後退なし");
        var csv = RankingStudy.Csv(result,ws.Names);
        var prepared = Rank(eligible,3m);
        Check(prepared.Hold == null && prepared.Best is { IsBaseline:true },
            "代行準備に3人時かかる条件では改善がなく元案を維持");
        var pending = Rank(WithShift(false));
        Check(pending.Best is { IsBaseline:true } && pending.Pending is { Overtime:3m } &&
              pending.Pending.Risk.Conditional && pending.Pending.Risk.LatePercent == 30,
            "代行なし・12月7日16～19時の未承認残業では元案を維持し、超過率30%の案を承認待ちに分離");
        var approved = Rank(WithShift(true));
        Check(approved.Best is { IsBaseline:false, Overtime:3m, Holiday:0m } && approved.Pending == null &&
              !approved.Best.Risk.Conditional && approved.Best.Risk.LatePercent == 30,
            "同じ残業枠の承認後は納期までに15人時を確保し、超過率30%の案を推奨");
        var shortHistory = RiskRanking.Calculate(eligible,target,Day(1),token:limit.Token);
        Check(shortHistory.Hold != null && shortHistory.Best == null && shortHistory.Pending == null,
            "12月完了分だけでは実績不足のため自動選定を保留");
        Check(ws.Normal.Works[task.Id].Work.WorkerId == owner && ws.Normal.Works[task.Id].Effort.Remaining == 12 &&
              ws.Selected.Result == ws.Normal && !ws.Plan.Workers.Single(w => w.Id == alternate).Skills.Contains(task.Skill) &&
              csv == RankingStudy.Csv(Rank(eligible),ws.Names),
            "条件変更後も適用前の計画を変更せず、同じ条件で順位CSVを再現");

        var refreshed = await Read();
        var after = refreshed.Remote!.Data;
        Check(after.Issues.Length == snapshot.Issues.Length && after.Issues.All(i =>
                snapshot.Issues.Any(p => (p with { Fields=i.Fields }) == i && p.Fields!.SequenceEqual(i.Fields!))) &&
              after.Entries.SequenceEqual(snapshot.Entries) && after.Relations.SequenceEqual(snapshot.Relations),
            "再同期後もチケット・更新日時・実績明細・先行関係が不変");
        Check(csv == RankingStudy.Csv(Rank(WithAlternate(refreshed.Plan)),refreshed.Names),
            "再同期した計画に同じ代行条件を指定し、推奨と根拠CSVが一致");
        var utf8 = new UTF8Encoding(true);
        File.WriteAllText(Path.Combine(output,"ranking.csv"),csv,utf8);
        File.WriteAllLines(Path.Combine(output,"ranking-checks.txt"),checks,utf8);
        Console.WriteLine($"STEP15: {checks.Count} checks passed");
    }
}
