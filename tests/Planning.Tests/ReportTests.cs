using Planning.Desktop;
using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class ReportTests
{
    private static Report Build(Plan plan, params Change[] operations) =>
        new(plan, Planner.Calculate(plan), Planner.Calculate(plan, operations), "比較案");

    [Fact]
    public void D07_MoveExplainsLostSlackButOnlyTransfersTheChangedTicket()
    {
        var report = Build(Standard(), MoveB());
        Assert.Contains("2027年2月3日 9:00", report.Reply);
        Assert.Contains("2月4日から2月9日", report.Reply);
        Assert.Contains("2月10日から2月9日", report.Reply);
        Assert.Contains("4時間", report.Reply);
        Assert.Contains("余裕がなくなります", report.Reply);
        Assert.Contains("日程変更の確認", report.Reply);
        var impact = report.ImpactCsv();
        Assert.Contains("\"2027-02-10\",\"2027-02-09\"", impact);
        Assert.Contains("\"2027-02-04\",\"2027-02-09\"", impact);
        var edits = report.TransferCsv().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, edits.Length);
        Assert.Contains("取得番号,入力版,設定版,予約版,計算規則版,基準日時,案名", edits[0]);
        Assert.Contains("\"比較案\",\"B\"", edits[1]);
        Assert.Contains("\"201\"", edits[1]);
        Assert.Contains("予約移動", edits[1]);
    }

    [Fact]
    public void V09_EarlierReviewRequiresThePredecessorAndSuccessorTogether()
    {
        var plan = Standard();
        plan.Works[0] = plan.Works[0] with { Estimate = plan.Works[0].Estimate with { Confirmation = new(14, 1, Day(2)) } };
        var report = Build(plan, new Advance(102, Day(8)));
        Assert.Contains("先行・後続", report.Reply);
        Assert.Contains("2月9日から2月8日", report.Reply);
        var edits = report.TransferCsv().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        Assert.Equal(2, edits.Length);
        Assert.All(edits, line => Assert.Contains("同時確認", line));
        Assert.Contains("2027-02-05", edits[0]);
        Assert.Contains("2027-02-08", edits[1]);
        Assert.DoesNotContain("2027-02-01", edits[0]);
    }

    [Fact]
    public void A03_ExtraTimeRequiresApprovalOnlyWhileUnapproved()
    {
        var extra = new Extra(1, [Slot(3, 16, 18), Slot(5, 16, 18)]);
        var report = Build(Standard(), extra);
        Assert.Contains("残業", report.Reply);
        Assert.Contains("計4時間", report.Reply);
        Assert.Contains("追加勤務の承認が必要", report.Reply);
        Assert.Contains("追加勤務の承認が必要", report.ImpactCsv());
        Assert.Contains("追加勤務の承認が必要", report.AllocationCsv());
        Assert.DoesNotContain("承認が必要", Build(Standard(), extra with { Approved = true }).Reply);
        Assert.Empty(report.Comparison.Transfers);
    }

    [Fact]
    public void A05_CompensationAndUnrecoveredLatenessRemainVisible()
    {
        var report = Build(Standard(), new Extra(1, [Slot(6, 9, 12), Slot(6, 13, 14)], DayOff: Day(8)));
        Assert.Contains("休日勤務", report.Reply);
        Assert.Contains("2月6日に4時間", report.Reply);
        Assert.Contains("2月8日に振替休日", report.Reply);
        Assert.Contains("1営業日超過", report.Reply);
    }

    [Fact]
    public void A12_HandoverShowsBothParticipantsWithoutOverwritingPlannedHours()
    {
        var report = Build(Standard(), new Handover(101, 2, 18, 1, 2, 3, Authorized: true));
        Assert.Contains($"{Labels.Worker(1)}から{Labels.Worker(2)}", report.Reply);
        Assert.Contains("10:00～12:00", report.Reply);
        Assert.Contains("8人時", report.Reply);
        Assert.Contains("18時間", report.Reply);
        var transfer = report.TransferCsv();
        Assert.Contains("転記要確認", transfer);
        Assert.Contains("上書きしない", transfer);
        Assert.DoesNotContain("\"36\",\"18\"", transfer);
        var allocations = report.AllocationCsv().Split("\r\n");
        Assert.Equal(2, allocations.Count(line => line.Contains("\"共同説明\"")));
    }

    [Fact]
    public void C07_UrgentWorkHasALocalIdAndAQuotedReplacement()
    {
        var report = Build(Urgent(), Rush(), new Reassign(302, 4, 6));
        Assert.Contains("割り込み", report.Reply);
        Assert.Contains(Labels.Worker(4), report.Reply);
        Assert.Contains("2月2日", report.Reply);
        Assert.Contains("2月4日から2月8日", report.Reply);
        Assert.Contains("仮-501", report.AllocationCsv());
        Assert.DoesNotContain("501", report.TransferCsv());
        Assert.Contains("本人見積もり", report.TransferCsv());
    }

    [Fact]
    public void D06_CsvQuotesUntrustedFieldsAndExcludesProfileData()
    {
        var plan = Standard();
        var scenario = " \t=1,\"案\"";
        var report = new Report(plan, Planner.Calculate(plan), Planner.Calculate(plan, MoveB()), scenario);
        foreach (var csv in new[] { report.ImpactCsv(), report.TransferCsv(), report.AllocationCsv() })
        {
            Assert.Contains("\"' \t=1,\"\"案\"\"\"", csv);
            Assert.DoesNotContain("係数", csv);
            Assert.DoesNotContain("1.2", csv);
            Assert.DoesNotContain("0.9", csv);
        }
        var insert = new Insert(new("@仮", Day(18)), new(800, "@仮", 2, new(1), "dev"));
        Assert.Contains("\"'@仮\"", Build(plan, insert).ImpactCsv());
    }

    [Fact]
    public void D05_StaleAndInvalidResultsCannotBecomeReports()
    {
        var plan = Standard();
        var normal = Planner.Calculate(plan);
        var old = normal with { Basis = normal.Basis with { Local = 0 } };
        var wrongOffset = plan with { Basis = plan.Basis with { AsOf = plan.Basis.AsOf.ToUniversalTime() } };
        Assert.Throws<InvalidOperationException>(() => new Report(plan, normal, old, "旧案"));
        Assert.Throws<InvalidOperationException>(() => new Report(wrongOffset, normal, normal, "時差あり"));
        Assert.Throws<InvalidOperationException>(() => Build(plan, new Handover(101, 2, 18, 1, 2, 3)));
    }
}
