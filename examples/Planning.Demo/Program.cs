using Planning;
using static Planning.Examples.Samples;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var plan = Standard();
var normal = Planner.Calculate(plan);
var extra = new Extra(1, [Slot(3,16,18), Slot(5,16,18)]);
var holiday = new Extra(1, [Slot(6,9,12), Slot(6,13,14)]);
var move = Planner.Calculate(plan, MoveB());
var handover = new Handover(101, 2, 18, 1, 2, 3, Authorized:true);
var difference = Planner.Compare(plan,normal,move);
if (args is ["--transfers"] or ["--impact"])
{
    Console.Write(args[0] == "--transfers" ? difference.TransferCsv() : difference.ImpactCsv());
    return;
}

Console.WriteLine("架空例  2027年2月3日 9時   15名   A・Bの納期は2月9日");
Console.WriteLine("案件Aの実装は残り24時間。翌営業日以降に6時間のレビューが必要です。");
Console.WriteLine();
Show("通常勤務", normal);
Show("別件を移動", move);
Show("平日に2時間ずつ残業", Planner.Calculate(plan, extra));
Show("土曜4時間", Planner.Calculate(plan, holiday));
Show("土曜4時間＋月曜振替", Planner.Calculate(plan, holiday with { DayOff = Day(8) }));
Show("実装途中で担当交代", Planner.Calculate(plan, handover));
Show("本人が残り14時間に修正", Planner.Calculate(plan,new SetRemaining(101,14)));
Show("さらにレビューを前倒し", Planner.Calculate(plan,new SetRemaining(101,14),new Advance(102,Day(8))));
Console.WriteLine();
var best = Planner.Propose(plan,"A",extra,holiday,handover).FirstOrDefault();
if (best != null)
{
    Console.WriteLine("優先候補の影響と転記対象");
    var report = Planner.Compare(plan,normal,best);
    Console.WriteLine(report.Summary);
    foreach (var t in report.Transfers)
        Console.WriteLine($"#{t.WorkId}  開始 {t.OldStart:MM/dd} → {t.Start:MM/dd}  期日 {t.OldDue:MM/dd} → {t.Due:MM/dd}");
}
Console.WriteLine();
var rush = Urgent();
Console.WriteLine("別例  案件Xに割り込みが発生したときの完了予測");
Console.WriteLine($"通常 {Planner.Calculate(rush).Projects["X"].Finish:MM/dd}    "+
    $"緊急対応後 {Planner.Calculate(rush,Rush()).Projects["X"].Finish:MM/dd}    "+
    $"レビュー代行 {Planner.Calculate(rush,Rush(),new Reassign(302,4,6)).Projects["X"].Finish:MM/dd}");

static void Show(string name, Result value)
{
    var a = value.Projects["A"];
    var condition = a.State == State.Conditional ? "（追加勤務は未承認）" : "";
    var status = a.LateDays > 0 ? $"{a.LateDays}営業日遅れ" : "納期内";
    Console.WriteLine($"・{name}{condition}");
    Console.WriteLine($"  A {a.Finish:MM/dd} {status}  B {value.Projects["B"].Finish:MM/dd}  "+
        $"追加勤務 {value.ExtraHours:0.##}h  実装総工数 {value.Works[101].Effort.Total:0.##}人時");
}
