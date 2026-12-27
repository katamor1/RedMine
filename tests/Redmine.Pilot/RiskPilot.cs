using System.Globalization;
using System.Text;
using Planning;
using Planning.Desktop;

// Run.ps1 supplies the read-only account of a fresh, loopback-only STEP14 database.
internal static class RiskPilot
{
    internal static async Task Run(Uri root, Dictionary<string,string> config, string output)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var clock = new DateTimeOffset(2026,12,7,8,0,0,TimeSpan.FromHours(9));
        static DateOnly Day(int d) => new(2026,12,d);
        var checks = new List<string>();
        void Check(bool ok,string text)
        {
            if (!ok) throw new InvalidDataException(text);
            checks.Add("OK  " + text);
            Console.WriteLine(text);
        }

        var target = config["project"];
        var worker = int.Parse(config["members"].Split(',')[0]);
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
            "仮環境の識別子と現行1案件・完了10案件を確認");
        Check(plan.Workers.Length == 15 && ws.Remote.Warnings.Length == 0 && plan.Works.Length == 11 &&
              plan.Works.All(w => w.Skill == "実装" && w.WorkerId == worker && w.Estimate.Standard == 10 &&
                                  w.Estimate.Planned == 12),
            "15名の勤務枠と同じ担当・工程の標準10人時、補正済み予定12人時を取得");
        var task = plan.Works.Single(w => !w.Estimate.Completed);
        Check(task.ProjectId == target && !task.Estimate.IsStarted && ws.Normal.Works[task.Id].Effort.Remaining == 12 &&
              ws.Normal.Projects[target].Finish == Day(8),
            "基準日12月7日の未着手12人時は通常勤務で12月8日完了見込み");
        var history = plan.Works.Where(w => w.Estimate.Completed).OrderBy(w => w.Finished).ToArray();
        decimal[] hours = [6,9,10,11,12,12,15,18,21,24];
        Check(history.Length == 10 && snapshot.Entries.Length == 25 && snapshot.Entries.Sum(e => e.Hours) == 138 &&
              snapshot.Entries.All(e => e.UserId == worker && e.Hours is > 0 and <= 6) &&
              history.Select(w => w.Estimate.Entries!.Sum(e => e.Hours)).SequenceEqual(hours),
            "過去10案件の実績25明細、計138人時と案件別の実績を照合");

        var since = new DateOnly(2026,9,1);
        RiskResult Simulate(Plan input) =>
            DeliveryRisk.Calculate(input,target,since,requested:Day(9),token:limit.Token);
        var risk = Simulate(plan);
        Check(risk.ProjectId == target && risk.Baseline == Day(8) && risk.Deadline == Day(8) &&
              risk.Requested == Day(9) && risk.Hold == null && !string.IsNullOrWhiteSpace(risk.Confidence),
            "通常見込み、合意納期、希望日と信頼度を区別して表示");
        Check(risk.Samples == 10 && risk.Unresolved == 0 && risk.Cases.Length == 10 &&
              risk.Cases.Select(c => c.ProjectId).ToHashSet().SetEquals(history.Select(w => w.ProjectId)),
            "現行案件を除き過去10案件を各1回、未解決なしで再計算");
        var factor = risk.Factors.Single();
        Check(factor.WorkId == task.Id && factor.WorkerId == worker && factor.Personal == 10 &&
              factor.Remaining == 12 && factor.MedianRatio == 1 && factor.UpperRatio == 1.5m,
            "本人実績10件の比率は補正済み予定時間を分母にして中央値1、80%点1.5");
        Check(risk.Confidence == "中" && !risk.Conditional,
            "本人実績10件のばらつきを反映し、勤務承認待ちなしで信頼度は中");
        var expected = history.Select((w,i) => (w.ProjectId, End:Day(6+(int)decimal.Ceiling(hours[i]/6m))))
            .ToDictionary(item => item.ProjectId,item => item.End);
        Check(risk.Cases.All(c => c.Finish == expected[c.ProjectId]),
            "全10件の完了日は1日6人時の手計算に一致");
        Check(risk.P50 == Day(8) && risk.P80 == Day(9) && risk.P90 == Day(10),
            "P50は12月8日、P80は9日、P90は10日を確認");
        Check(risk.LatePercent == 40 && risk.Cases.Count(c => c.Finish > Day(8)) == 4,
            "納期当日の完了を含めて6件が納期内、4件が超過で超過率40%");
        Check(risk.RequestLatePercent == 20 && risk.Cases.Count(c => c.Finish > Day(9)) == 2,
            "希望日12月9日までに8件が完了、希望日超過率20%");

        var recent = DeliveryRisk.Calculate(plan,target,Day(1),requested:Day(9),token:limit.Token);
        Check(!string.IsNullOrWhiteSpace(recent.Hold) && recent.LatePercent == null &&
              recent.RequestLatePercent == null && recent.P50 == null && recent.P80 == null && recent.P90 == null,
            "12月完了分だけでは実績不足となり日付の分布と超過率を保留");
        var subset = DeliveryRisk.Calculate(plan,target,since,
            history:history.TakeLast(5).Select(w => w.ProjectId).ToArray(),token:limit.Token);
        Check(subset.Samples == 5 && subset.Confidence == "低" && subset.P50 == Day(9) &&
              subset.P80 == Day(10) && subset.LatePercent == 80,
            "直近5案件に限定すると信頼度は低、納期超過4件で80%に変化");
        var noRequest = DeliveryRisk.Calculate(plan,target,since,token:limit.Token);
        Check(noRequest.Requested == null && noRequest.RequestLatePercent == null &&
              noRequest.LatePercent == risk.LatePercent && noRequest.P80 == risk.P80,
            "希望日未設定時は希望日超過率を出さず合意納期と分布を維持");
        var leave = plan with { Workers = plan.Workers.Select(w => w.Id == worker ?
            w with { Unavailable=[Period.On(Day(7),9,12),Period.On(Day(7),13,16)] } : w).ToArray() };
        var shifted = Simulate(leave);
        Check(shifted.Baseline == Day(9) && shifted.P50 == Day(9) && shifted.P80 == Day(10) && shifted.P90 == Day(11),
            "担当者の12月7日休暇を反映し、通常完了と分布の各日付が1日後ろに移動");
        Check(shifted.LatePercent == 90 && shifted.RequestLatePercent == 40,
            "休暇により納期超過9件、希望日超過4件に増加");
        var csv = RiskStudy.Csv(risk,ws.Names);
        Check(ws.Normal.Works[task.Id].Effort.Remaining == 12 && ws.Normal.Projects[target].Finish == Day(8) &&
              csv == RiskStudy.Csv(Simulate(plan),ws.Names),
            "別条件の試算後も元の予定時間と日程を維持し、同じCSVを再現");

        var refreshed = await Read();
        var after = refreshed.Remote!.Data;
        Check(after.Issues.Length == snapshot.Issues.Length && after.Issues.All(i =>
                snapshot.Issues.Any(p => (p with { Fields=i.Fields }) == i && p.Fields!.SequenceEqual(i.Fields!))) &&
              after.Entries.SequenceEqual(snapshot.Entries) && after.Relations.SequenceEqual(snapshot.Relations),
            "読み取り再同期後のチケット・更新日時・実績・関連がすべて不変");
        Check(csv == RiskStudy.Csv(Simulate(refreshed.Plan),refreshed.Names),
            "再同期した実績と勤務枠でも同じ納期リスクを再現");
        var utf8 = new UTF8Encoding(true);
        File.WriteAllText(Path.Combine(output,"risk.csv"),csv,utf8);
        File.WriteAllLines(Path.Combine(output,"risk-checks.txt"),checks,utf8);
        Console.WriteLine($"STEP14: {checks.Count} checks passed");
    }
}
