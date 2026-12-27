using System.Text;
using System.Text.Json;
using Planning.Desktop;

// Only the disposable pilot runner supplies the random loopback port and temporary credentials.
// Never log stdin. Replan.dll makes real HTTP requests to Redmine.
if (args.Length != 3 || args[0] is not ("before" or "interim" or "final" or "compete" or "rush" or "write" or "wbs" or "calibrate" or "risk" or "ranking" or "portfolio") ||
    !int.TryParse(args[1], out var port) || port is < 1024 or > 65535 || !Console.IsInputRedirected)
    throw new ArgumentException("Run the dedicated pilot script.");
var phase = args[0];
string output = args[2];
Directory.CreateDirectory(output);
var config = JsonSerializer.Deserialize<Dictionary<string, string>>(Console.In.ReadToEnd())!;
if (phase == "portfolio")
{
    await PortfolioPilot.Run(new Uri($"http://127.0.0.1:{port}/"), config, output);
    return;
}
if (phase == "ranking")
{
    await RankingPilot.Run(new Uri($"http://127.0.0.1:{port}/"), config, output);
    return;
}
if (phase == "risk")
{
    await RiskPilot.Run(new Uri($"http://127.0.0.1:{port}/"), config, output);
    return;
}
if (phase == "calibrate")
{
    await CalibrationPilot.Run(new Uri($"http://127.0.0.1:{port}/"), config, output);
    return;
}
if (phase == "wbs")
{
    await WbsPilot.Run(new Uri($"http://127.0.0.1:{port}/"), config, output);
    return;
}
if (phase == "write")
{
    await WritePilot.Run(new Uri($"http://127.0.0.1:{port}/"), config, output);
    return;
}
var settings = new ConnectionSettings($"http://127.0.0.1:{port}/", config["projects"],
    config["members"], config["deadlines"], Confirmed: true);
if (phase is "compete" or "rush")
{
    await Competition.Run(settings with { SkillField = config["skill"], Standard = config["standard"] },
        config["key"], phase == "rush", output);
    return;
}
var (day, entries, hours) = phase switch
{
    "before" => (7, 27, 162),
    "interim" => (15, 42, 252),
    _ => (17, 44, 264)
};
var date = new DateTimeOffset(2026, 12, day, 8, 0, 0, TimeSpan.FromHours(9));
var sync = new RemoteSync();
using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var checks = new List<string>();
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidDataException(name);
    checks.Add("OK  " + name);
}

Check(await sync.RefreshAsync(settings, config["key"], limit.Token, clock: date),
    sync.Failure ?? "Replan REST API");
var workspace = sync.Current!;
var info = workspace.Remote!;
var data = info.Data;
Console.WriteLine($"{args[0]}: projects={data.Projects.Length}, tickets={data.Issues.Length}, " +
    $"links={data.Relations.Length}, entries={data.Entries.Length}, hours={data.Entries.Sum(e => e.Hours)}");
foreach (var w in info.Warnings) Console.WriteLine(w);
Check(info.Warnings.Length == 0 && workspace.Normal.Feasible, "同期に警告なし・通常勤務で計算可能");
Check(data.Projects.Select(p => p.Identifier).Order().SequenceEqual(new[] { "pilot-a", "pilot-b", "pilot-c" }),
    "対象3案件のみ");
Check(data.Issues.Length == 15 && data.Issues.Select(t => t.WorkerId).OfType<int>().Distinct().Count() == 15,
    "15工程・担当15名");
Check(data.Relations.Length == 12 && data.Relations.All(r => r.Type == "precedes" && r.Delay == 0),
    "先行・後続12組の重複なし");
Check(data.Versions.Length == 3, "3案件の合意納期をバージョンから取得");
Check(data.Entries.Length == entries && data.Entries.Sum(e => e.Hours) == hours,
    "実績明細件数と時間合計");
var trial = Trial.Capture(workspace);
TrialProject[] ordered = new[] { "pilot-a", "pilot-b", "pilot-c" }.Select(code =>
    trial.Projects.Single(p => p.Id == data.Projects.Single(d => d.Identifier == code).Id)).ToArray();
var baseline = Path.Combine(output, "before.trial.json");
var interim = Path.Combine(output, "interim.trial.json");
var final = Path.Combine(output, "final.trial.json");
DateOnly Dec(int day) => new(2026, 12, day);
foreach (var project in ordered)
    Console.WriteLine($"#{project.Id}: {project.Forecast:yyyy-MM-dd}, actual={project.ActualHours}, total={project.ForecastHours}");
Check(ordered.Select(p => p.Deadline).SequenceEqual(new DateOnly?[] { Dec(11), Dec(14), Dec(15) }),
    "バージョン期日 12/11・12/14・12/15");
if (phase == "before")
{
    Check(ordered.All(p => p.ActualHours == 54 && p.Tickets.Count(t => t.Closed != null) == 2),
        "調査・仕様書完了、各案件54h消化");
    var dev = data.Issues.Where(i => i.Subject == "実装").ToArray();
    Check(dev.Length == 3 && dev.All(i => i.Progress == 50 && i.Planned == 24 &&
        workspace.Normal.Works[i.Id].Effort.Remaining == 12), "実装24h・進捗50%の残りは各12h");
    Check(ordered.Select(p => p.ForecastHours).SequenceEqual(new decimal?[] { 84, 90, 84 }),
        "予測総工数 84・90・84h");
    Check(ordered.Select(p => p.Forecast).SequenceEqual(new DateOnly?[] { Dec(11), Dec(14), Dec(11) }),
        "予測完了 12/11・12/14・12/11");
    Trial.Save(trial, baseline);
}
else if (phase == "interim")
{
    Check(ordered.Select(p => p.ActualHours).SequenceEqual(new decimal[] { 90, 84, 78 }),
        "完了・途中実績 90・84・78h");
    Check(data.Entries.Single(e => !e.IssueId.HasValue) is { Hours: 6 } extra && extra.ProjectId == ordered[2].Id,
        "案件Cの直付け割り込み6hを1回集計");
    Check(ordered[2].Forecast == Dec(16) && ordered[2].Forecast > ordered[2].Deadline &&
        ordered[2].ForecastHours == 90, "C 再予測12/16・90h、納期12/15超過を検知");
    Trial.Save(trial, interim);
    var before = Trial.Load(baseline);
    var latest = Trial.Load(interim);
    var rows = Trial.Compare(before, latest);
    var a = rows.Single(r => r.Baseline.Id == ordered[0].Id);
    var b = rows.Single(r => r.Baseline.Id == ordered[1].Id);
    var c = rows.Single(r => r.Baseline.Id == ordered[2].Id);
    Check(a.Actual == Dec(14) && a.Error == 3 && a.HoursError == 6 && a.Missed == true,
        "A 週末を挟んで3暦日遅延・6h超過・見逃しあり");
    Check(b.Actual == Dec(11) && b.Error == -3 && b.HoursError == -6 && b.Missed == false,
        "B 3暦日前倒し・6h短縮・見逃しなし");
    Check(c.Status == "未完了" && c.Error == null && c.HoursError == null && c.Missed == null,
        "C 未完了を誤差・見逃し集計から除外");
    Check(Trial.MeanAbsolute(rows.Select(r => r.Error)) == 3 &&
        rows.Where(r => r.HoursError.HasValue).Average(r => Math.Abs(r.HoursError!.Value)) == 6,
        "対象2件、平均絶対誤差3暦日・6人時");
    WriteCsv("interim", before, latest);
}
else
{
    Trial.Save(trial, final);
    var before = Trial.Load(baseline);
    var middle = Trial.Load(interim);
    var latest = Trial.Load(final);
    var rows = Trial.Compare(before, latest);
    var revised = Trial.Compare(middle, latest);
    Check(ordered.All(p => p.Tickets.All(t => t.Closed != null)) && rows.All(r => r.Status == "比較済み"),
        "全15工程が完了し、初回予測3件を採点");
    var c = rows.Single(r => r.Baseline.Id == ordered[2].Id);
    Check(c.Actual == Dec(16) && c.Error == 5 && c.HoursError == 6 && c.Missed == true,
        "C 初回予測から5暦日遅延、6h超過、見逃しあり");
    Check(rows.Count(r => r.Missed == true) == 2 && Trial.MeanAbsolute(rows.Select(r => r.Error)) == 11m / 3 &&
        rows.Average(r => Math.Abs(r.HoursError!.Value)) == 6, "初回予測の平均絶対誤差11/3暦日・6人時、見逃し2件");
    Check(revised.Count(r => r.Status == "予測時点で完了済み") == 2, "再予測時に完了済みのA・Bを除外");
    var updated = revised.Single(r => r.Baseline.Id == ordered[2].Id);
    Check(updated.Error == 0 && updated.HoursError == 0 && updated.Missed == false &&
        updated.Baseline.Forecast > updated.Baseline.Deadline, "C 再予測と最終日・工数が一致、遅延見逃しなし");
    WriteCsv("comparison", before, latest);
    WriteCsv("reforecast", middle, latest);
}
void WriteCsv(string name, TrialRun start, TrialRun end) =>
    File.WriteAllText(Path.Combine(output, name + ".csv"), Trial.Csv(start, end), new UTF8Encoding(true));
// STEP10 exercises the same captured GET data across separate application processes.
// The disposable pilot stays on one host/port for all three observations.
string DayPath(string name) => Path.Combine(output, name + ".daily.json");
DailyRecord.Save(DailyRecord.Capture(workspace), DayPath(phase));
var today = DailyRecord.Load(DayPath(phase));
Check(today.Workers.Length == 15 && today.Projects.Sum(p => p.Tickets.Length) == 15,
    "STEP10　日次記録の読込で15名・15工程を確認");
if (phase != "before")
{
    var prior = DailyRecord.Load(DayPath(phase == "interim" ? "before" : "interim"));
    var diff = DailyReview.Compare(prior, today, fromFile: true);
    var changeA = diff.Single(p => p.Id == ordered[0].Id.ToString());
    var changeB = diff.Single(p => p.Id == ordered[1].Id.ToString());
    var changeC = diff.Single(p => p.Id == ordered[2].Id.ToString());
    if (phase == "interim")
    {
        Check(changeA.Days == 3 && changeA.Verdict == "超過完了" && changeA.Now!.Total == 90 &&
            changeB.Days == -3 && changeB.Now!.Total == 84, "STEP10　完了したAの遅れとBの前倒し、総工数を照合");
        Check(diff[0] == changeC && changeC.ActiveLate && changeC.NewlyLate && changeC.Days == 5 &&
            changeC.Now!.OtherActual == 6, "STEP10　未完了のCを先頭に表示、5暦日後退・新規超過・工程外実績6h");
    }
    else
    {
        Check(changeC.Days == 0 && changeC.Changed && changeC.Now!.Closed && !changeC.ActiveLate &&
            changeC.Tickets.Any(t => t.Now!.Closed && !t.Old!.Closed) && !changeA.Changed && !changeB.Changed,
            "STEP10　完了予測が不変でもCの完了と実績増加を検知、A・Bの再通知なし");
    }
    File.WriteAllText(Path.Combine(output, phase + "-daily.csv"), DailyReview.Csv(diff,prior.AsOf,today.AsOf), new UTF8Encoding(true));
}
File.WriteAllLines(Path.Combine(output, args[0] + "-checks.txt"), checks);
Console.WriteLine($"{checks.Count} checks passed");
