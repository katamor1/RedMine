using System.Globalization;
using System.Text;
using Planning;
using Planning.Desktop;

// Synthetic integration checks only. All decision inputs not available in Redmine are explicit below.
internal static class Competition
{
    static DateOnly D(int day) => new(2026, 12, day);
    static readonly Encoding Csv = new UTF8Encoding(true);
    static readonly DateTimeOffset Clock = new(2026, 12, 7, 8, 0, 0, TimeSpan.FromHours(9));

    public static async Task Run(ConnectionSettings settings, string key, bool rush, string output)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var sync = new RemoteSync();
        if (!await sync.RefreshAsync(settings, key, limit.Token, clock: Clock))
            throw new InvalidDataException(sync.Failure);
        var ws = sync.Current!;
        var info = ws.Remote!;
        var source = info.Data;
        var checks = new List<string>();
        void Check(bool valid, string message)
        {
            if (!valid) throw new InvalidDataException(message);
            checks.Add("OK  " + message);
        }
        var phase = rush ? "rush" : "compete";
        Console.WriteLine($"{phase}: {source.Projects.Length} projects, {source.Issues.Length} tickets, {source.Entries.Length} entries");
        foreach (var warning in info.Warnings) Console.WriteLine(warning);
        Check(info.Warnings.Length == 0 && ws.Hold == null && ws.Normal.Feasible, "REST同期、通常勤務計算");
        Check(source.Projects.Length == (rush ? 4 : 3) && source.Issues.Length == (rush ? 16 : 15) &&
            source.Relations.Length == 12 && source.Entries.Length == 23 && source.Entries.Sum(e => e.Hours) == 138,
            "案件・工程・関連・実績件数と合計138h");
        var ids = (rush ? "abcx" : "abc").Select(code => source.Projects.Single(p => p.Identifier == "pilot-" + code).Id.ToString()).ToArray();
        var input = ws.Plan;
        var members = input.Workers.Select(w => w.Id).Order().ToArray();
        var owner = members[2];
        var tester = members[7];
        var backup = members[12];
        Work TaskFor(string skill) => input.Works.Single(w => w.Skill == skill);
        var dev = TaskFor("A実装");
        var test = TaskFor("Aテスト");
        var bill = TaskFor("B実装");
        var stock = TaskFor("C実装");
        Check(members.Length == 15 && new[] { dev, bill, stock }.All(w => w.WorkerId == owner), "15名、担当03が3案件の実装を兼務");
        Check(ws.Normal.Works[dev.Id].Effort.Remaining == 12 && test.Estimate.Standard == 8 &&
            bill.Estimate.Standard == 10 && ws.Normal.Works[bill.Id].Effort.Remaining == 12,
            "担当補正済みの予定と標準工数を区別、進捗50%のA実装は残り12h");
        // Redmine moves the successor to follow the specification when the relation is added.
        // Read back the dates: either substitute can start on Dec 7, the first planning day.
        Check(bill.Start == D(3) && bill.Due == D(4) && TaskFor("Bテスト").Start == D(7) &&
            TaskFor("Bレビュー").Start == D(8), "先行関係登録後の実際の開始日と期日を確認");
        Check(ids.Select(id => input.Projects.Single(p => p.Id == id).Deadline)
            .SequenceEqual((rush ? new[] { 11, 14, 15, 7 } : [11, 14, 15]).Select(n => (DateOnly?)D(n))),
            "バージョン合意納期");
        var summary = Path.Combine(output, "comparison.csv");
        if (!rush)
            File.WriteAllText(summary, "番号,条件,判定,A完了,B完了,C完了,X完了,納期超過件数,残業h,休日h,引継ぎ人時,担当変更件数,残り総人時,転記候補件数\r\n", Csv);

        void Verify(string number, string title, int a, int b, int c, decimal extra = 0,
            decimal holiday = 0, decimal support = 0, bool conditional = false)
        {
            var result = ws.Selected.Result;
            var projects = ids.Select(id => result.Projects[id]).ToArray();
            var label = $"{number} {title}";
            string dates = string.Join(",", projects.Select(p => p.Finish?.ToString("yyyy-MM-dd")));
            Console.WriteLine($"{label}  {dates}  extra={result.ExtraHours}h");
            Check(result.Feasible && projects.Select(p => p.Finish).SequenceEqual(
                (rush ? new[] { a, b, c, 7 } : [a, b, c]).Select(n => (DateOnly?)D(n))), label + " 完了日と手計算の一致");
            var slots = result.Allocations;
            Check(slots.GroupBy(s => s.WorkerId).All(g =>
            {
                var list = g.OrderBy(x => x.Period.Start).ToArray();
                return list.Zip(list.Skip(1)).All(pair => pair.First.Period.End <= pair.Second.Period.Start);
            }), label + " 全担当者の二重割当なし");
            Check(input.Links.All(l => result.Works[l.After].Work.Estimate.Completed ||
                result.Works[l.Before].Finish < result.Works[l.After].Start), label + " 先行・後続の順序");
            Check(result.Works.Values.All(w =>
                slots.Where(s => s.WorkId == w.Work.Id).Sum(s => s.Period.Hours) == w.Effort.Remaining + w.Effort.Support),
                label + " 予定配置と残工数・支援工数が一致");
            Check(slots.Where(s => s.Shift == Shift.Overtime).Sum(s => s.Period.Hours) == extra &&
                slots.Where(s => s.Shift == Shift.Holiday).Sum(s => s.Period.Hours) == holiday &&
                slots.Where(s => s.Activity != Activity.Main).Sum(s => s.Period.Hours) == support &&
                projects.Any(p => p.State == State.Conditional) == conditional, label + " 追加勤務・引継ぎ・承認条件");
            var late = projects.Count(p => p.Finish > input.Projects.Single(i => i.Id == p.Id).Deadline);
            var state = late > 0 ? "納期超過" : conditional ? "承認待ち" : "全件納期内";
            if (dates.Split(',').Length == 3) dates += ",";
            var report = ws.CreateReport();
            var changes = report.Comparison.Transfers;
            Check(changes.All(t => !result.Works[t.WorkId].Work.Estimate.Completed) &&
                report.Comparison.Conditions.Any() == conditional, label + " 完了工程の転記なし、条件を出力");
            File.AppendAllText(summary, $"{number},{title},{state},{dates},{late},{extra},{holiday},{support}," +
                $"{changes.Count(t => t.FromWorker != t.ToWorker)},{slots.Sum(s => s.Period.Hours)},{changes.Length}\r\n", Csv);
            var folder = Directory.CreateDirectory(Path.Combine(output, number)).FullName;
            File.WriteAllText(Path.Combine(folder, "日程と負荷.csv"), report.AllocationCsv(), Csv);
            File.WriteAllText(Path.Combine(folder, "転記候補.csv"), report.TransferCsv(), Csv);
            File.WriteAllText(Path.Combine(folder, "案件別影響.csv"), report.ImpactCsv(), Csv);
            File.WriteAllText(Path.Combine(folder, "回答例.txt"), "仮Redmineでの検証用・架空の案件\r\n" + report.Reply);
        }
        if (!rush)
        {
            Verify("S00", "割り込み前", 11, 14, 15);
            Check(ws.Normal.Works[bill.Id].Start == D(9) && ws.Normal.Works[stock.Id].Start == D(11),
                "A→B→Cの順に同一担当者の実装を配置");
        }
        else
        {
            var urgent = TaskFor("障害対応");
            Check(urgent.WorkerId == owner && urgent.ProjectId == ids[3] && urgent.Estimate.Planned == 6,
                "兼務担当者に当日期限の障害対応6hを追加");
            // The Redmine priority is not implicitly treated as permission to interrupt a started job.
            var workers = input.Workers.Select(w =>
            {
                if (w.Id == owner) return w with { ExtraLimit = 6 };
                if (w.Id != tester && w.Id != backup) return w;
                var factors = w.Id == tester
                    ? new Dictionary<string, decimal> { [test.Skill] = .75m, [bill.Skill] = 1.8m }
                    : new Dictionary<string, decimal> { [bill.Skill] = 1.2m, [dev.Skill] = 1m };
                return w with { Skills = w.Skills.Union(factors.Keys).ToArray(), Factors = factors };
            }).ToArray();
            ws.Revise(input with
            {
                Workers = workers,
                Works = input.Works.Select(w => w.Id == urgent.Id ? w with { Urgent = true } : w).ToArray()
            });
            input = ws.Plan;
            Verify("S01", "緊急対応を受入・対策なし", 14, 15, 16);
            var original = ws.Normal.Allocations.ToArray();
            var raise = new Reprioritize(ids[2], 10, owner);
            var test08 = new Reassign(test.Id, tester);
            var bill08 = new Reassign(bill.Id, tester);
            var bill13 = new Reassign(bill.Id, backup);
            var overtime = new Extra(owner, [Period.On(D(7), 16, 19), Period.On(D(8), 16, 19)]);
            var saturday = new Extra(owner, [Period.On(D(12), 9, 12), Period.On(D(12), 13, 16)], Approved: true);
            var transfer = new Handover(dev.Id, backup, 8, 1, 1, 2, Authorized: true);
            ws.Add("Cの優先度を上げる", raise);
            Verify("S02", ws.Selected.Name, 14, 16, 14);
            Check(ws.Selected.Result.Works[dev.Id].Finish == D(9), "優先度変更で着手済みのA実装を追い越さない");
            ws.Add("B実装を担当08へ", bill08);
            Verify("S03", ws.Selected.Name, 14, 11, 14);
            Check(ws.Selected.Result.Works[bill.Id].Effort.Remaining == 18, "担当08のB実装は標準10h×1.8");
            ws.Add("B実装を担当13へ", bill13);
            Verify("S04", ws.Selected.Name, 14, 10, 14);
            Check(ws.Selected.Result.Works[bill.Id].Effort.Remaining == 12, "担当13のB実装は標準10h×1.2");
            ws.Add("Aテストを担当08へ", test08);
            Verify("S05", ws.Selected.Name, 11, 15, 16);
            Check(ws.Selected.Result.Works[test.Id].Effort.Remaining == 6, "担当08のAテストは標準8h×0.75");
            ws.Add("AテストとB実装を分担", test08, bill13);
            Verify("S06", ws.Selected.Name, 11, 10, 14);
            var shared = ws.Selected.Result;
            Check(shared.Works[dev.Id].Work.WorkerId == owner && ws.Compare().Transfers.Count(t => t.FromWorker != t.ToWorker) == 2,
                "S06 未着手2工程のみ担当変更し、進行中のA実装は維持");
            ws.Add("平日3hずつ・未承認", overtime);
            Verify("S07", ws.Selected.Name, 11, 14, 15, extra: 6, conditional: true);
            ws.Add("平日3hずつ・承認済み想定", overtime with { Approved = true });
            Verify("S08", ws.Selected.Name, 11, 14, 15, extra: 6);
            ws.Add("土曜6h・承認済み想定", saturday);
            Verify("S09", ws.Selected.Name, 14, 15, 15, holiday: 6);
            ws.Add("土曜6hと12/10振替休", saturday with { DayOff = D(10) });
            Verify("S10", ws.Selected.Name, 14, 15, 16, holiday: 6);
            ws.Add("A実装を途中交代", transfer);
            Verify("S11", ws.Selected.Name, 14, 14, 15, support: 5);
            var meeting = ws.Selected.Result.Allocations.Where(t => t.Activity == Activity.Meeting).ToArray();
            Check(meeting.Length == 2 && meeting[0].Period == meeting[1].Period && meeting[0].Period.Hours == 1 &&
                meeting.Select(t => t.WorkerId).ToHashSet().SetEquals([owner, backup]) &&
                ws.Compare().Transfers.Single(t => t.WorkId == dev.Id).Hours == null, "同席1h×2名、交代時に予定時間を上書きしない");
            foreach (var invalid in new Change[] { transfer with { Authorized = false }, new Reassign(dev.Id, backup),
                new Reassign(bill.Id, members[0]) })
            {
                var result = Planner.Calculate(input, invalid);
                Check(!result.Feasible && result.Diagnostics.Any(d => d.Code == "InvalidChange"),
                    $"禁止条件を除外 {invalid.GetType().Name}");
            }
            var forA = Planner.Propose(input, ids[0], overtime, transfer, saturday);
            var forB = Planner.Propose(input, ids[1], raise, overtime);
            Check(forA.Length > 0 && forA[0].Changes.SequenceEqual([test08]) && forA.Any(r => r.Changes.Contains(overtime)) &&
                forA.All(r => !r.Changes.Contains(transfer) && !r.Changes.Contains(saturday)),
                "Aの自動候補は未着手のテスト交代を優先。改善しない休日勤務と途中交代は除外");
            Check(forB.Length > 0 && forB[0].Changes.SequenceEqual([bill13]), "Bの自動候補は担当13への実装変更を優先");
            ws.Add("自動候補の組合せを再計算", [.. forA[0].Changes, .. forB[0].Changes]);
            Check(ws.Selected.Result.Allocations.SequenceEqual(shared.Allocations) &&
                ws.Selected.Result.Projects.Values.All(p => p.State == State.Scheduled &&
                    p.Finish <= input.Projects.Single(i => i.Id == p.Id).Deadline), "候補を組み合わせて再計算し全納期を検証");
            Check(ws.Normal.Allocations.SequenceEqual(original) && Planner.Calculate(input).Allocations.SequenceEqual(original),
                "全案の比較後も基準案の割当を維持");

            // Replay X as a local draft and check the search against the independently built S01/S06/S07.
            var incoming = new Insert(input.Projects.Single(p => p.Id == ids[3]), input.Works.Single(w => w.Id == urgent.Id));
            var ready = input with
            {
                Projects = input.Projects.Where(p => p.Id != ids[3]).ToArray(),
                Works = input.Works.Where(w => w.Id != urgent.Id).ToArray(),
                Workers = input.Workers.Select(w => w.Id == owner
                    ? w with { Offers = overtime.Hours.Select(h => new Extra(owner, [h])).ToArray() } : w).ToArray()
            };
            var ranked = Recommendations.Evaluate(ready, incoming, limit.Token);
            Check(Recommendations.Describe(ready, ranked.Before).MeetsAllDeadlines &&
                Recommendations.Describe(ready, ranked.Baseline).LateCount == 3 &&
                ranked.Baseline.Allocations.SequenceEqual(original), "STEP8 割り込み仮登録の結果がS01と一致");
            var best = ranked.Candidates.First();
            Check(best.MeetsAllDeadlines && !best.Conditional && best.ExtraHours == 0 && best.Reassignments == 2 &&
                best.Result.Allocations.SequenceEqual(shared.Allocations), "STEP8 推奨1位の全配置がS06と一致、途中交代・追加勤務なし");
            Check(ranked.Candidates.Any(c => c.Conditional && c.MeetsAllDeadlines && c.ExtraHours == 6 &&
                c.Result.Changes.OfType<Extra>().Count() == 2), "STEP8 平日2枠を使うS07相当の案は承認待ち");
            var rows = new List<string> { "順位,対策,A完了,B完了,C完了,X完了,納期超過件数,延べ超過営業日,担当変更件数,追加勤務h,勤務承認待ち" };
            void Row(string rank, string title, Recommendation r)
            {
                string dates = string.Join(",", ids.Select(id => r.Result.Projects.GetValueOrDefault(id)?.Finish?.ToString("yyyy-MM-dd")));
                string label = title.Replace("\"", "\"\"");
                rows.Add($"{rank},\"{label}\",{dates},{r.LateCount},{r.LateDays},{r.Reassignments},{r.ExtraHours},{(r.Conditional ? "あり" : "なし")}");
            }
            Row("比較", "割り込み前", Recommendations.Describe(ready, ranked.Before));
            Row("比較", "受入・対策なし", Recommendations.Describe(ready, ranked.Baseline));
            int rank = 0;
            foreach (var choice in ranked.Candidates) Row((++rank).ToString(), choice.Title, choice);
            File.WriteAllLines(Path.Combine(output, "step8-ranking.csv"), rows, Csv);
            Console.WriteLine($"STEP8: {ranked.Evaluated} trials, {rank} candidates, truncated={ranked.Truncated}");

            // The requested date is a separate question from the agreed deadline.
            var study = DeliveryStudy.Calculate(ready, ids[0], incoming, D(10), ws.Names, limit.Token);
            var baseline = study.Rows[0];
            Check(baseline.Result.Allocations.SequenceEqual(original) && baseline.Finish == D(14) &&
                baseline.DeadlineMet == false && baseline.OtherLate == 2,
                "STEP11 Aの受入後はS01と一致、12/14完了・他2案件も超過");
            var substitute = study.Rows.FirstOrDefault(r => r.Reassignments > 0 && r.Overtime + r.Holiday == 0)
                ?? throw new InvalidDataException("STEP11 Aの通常勤務での代行案がありません。");
            Check(substitute.Finish == D(11) && substitute.Result.Works[test.Id].Work.WorkerId == tester &&
                substitute.Result.Works[test.Id].Effort.Remaining == 6 && !substitute.Conditional,
                "STEP11 Aの未着手テストを担当08が6hで代行し、12/11完了");
            Check(study.Requested == D(10) && substitute.RequestMet == false && substitute.DeadlineMet == true &&
                ready.Projects.Single(p => p.Id == ids[0]).Deadline == D(11),
                "STEP11 Aの希望日12/10を超過しても合意納期12/11は維持");
            Check(study.Rows.Any(r => r.Overtime == 6 && r.Reassignments == 0 && r.Finish == D(11) &&
                r.Conditional && r.OtherLate == 0 && study.Reply(r).Contains("追加勤務の承認が必要")),
                "STEP11 S07相当の平日残業6hは全件納期内、回答に承認条件を明記");

            // Of the two Saturday offers, only S09 advances C. S10 loses the benefit to compensatory leave.
            var weekend = ready with
            {
                Workers = ready.Workers.Select(w => w.Id == owner
                    ? w with { Offers = [saturday, saturday with { DayOff = D(10) }] } : w).ToArray()
            };
            var stockStudy = DeliveryStudy.Calculate(weekend, ids[2], incoming, null, ws.Names, limit.Token);
            Check(stockStudy.Rows[0].Finish == D(16) && stockStudy.Rows.Any(r =>
                r.Holiday == 6 && !r.Conditional && r.Reassignments == 0 && r.Finish == D(15) && r.OtherLate == 2 &&
                r.Result.Changes.OfType<Extra>().All(e => e.DayOff == null)),
                "STEP11 Cの土曜6hはS09の12/15完了と一致、他2案件の超過は残る");
            foreach (var (target, options) in new[] { (ids[0], study.Rows), (ids[2], stockStudy.Rows) })
            {
                var others = input.Projects.Where(p => p.Id != target).ToArray();
                Check(options.Skip(1).All(r => r.Finish < options[0].Finish &&
                    r.Result.Works[dev.Id].Work.WorkerId == owner && r.Result.Projects[ids[3]].Finish == D(7) &&
                    r.OtherLate == others.Count(p => r.Result.Projects[p.Id].Finish > p.Deadline) &&
                    others.All(p => r.Result.Projects[p.Id].Finish <= p.Deadline ||
                        r.Result.Projects[p.Id].Finish <= options[0].Result.Projects[p.Id].Finish)),
                    $"STEP11 案件 #{target} の短縮案で着手済み担当を維持、他案件の超過件数を照合し、超過の悪化なし");
            }
            var reply = study.Reply(substitute);
            var deliveryCsv = study.Csv();
            Check(reply.Contains("希望日超過") && deliveryCsv.Contains("2026-12-10") &&
                deliveryCsv.Contains("2026-12-11") && deliveryCsv.Contains("希望日超過"),
                "STEP11 社内回答と比較CSVに希望日超過を明記");
            File.WriteAllText(Path.Combine(output, "step11-delivery.csv"), deliveryCsv, Csv);
            File.WriteAllText(Path.Combine(output, "step11-reply.txt"), reply, Csv);
        }
        File.WriteAllLines(Path.Combine(output, phase + "-checks.txt"), checks);
        Console.WriteLine($"{phase}: {checks.Count} checks passed");
    }
}
