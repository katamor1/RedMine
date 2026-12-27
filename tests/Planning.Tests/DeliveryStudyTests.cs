using Planning.Desktop;
using static Planning.Examples.Samples;
using Xunit;

namespace Planning.Tests;

public sealed class DeliveryStudyTests
{
    [Fact]
    public void RequestChecksTheDateWithoutRewritingThePromiseOrTheInput()
    {
        var input = Standard();
        var study = DeliveryStudy.Calculate(input,"A",requested:Day(8));
        Assert.Equal(Day(10),study.Baseline);
        Assert.Equal(Day(9),study.Earliest);
        Assert.Equal(Day(9),study.WithoutPending);
        Assert.Equal(Day(9),input.Projects[0].Deadline);
        Assert.Null(input.Projects[0].Requested);
        var moved = Assert.Single(study.Rows,r => r.Mode == DeliveryMode.Schedule);
        Assert.True(moved.DeadlineMet);
        Assert.False(moved.RequestMet);
        Assert.True(Assert.Single(moved.Others).LostSlack);
        Assert.Contains("希望日超過",study.Reply(moved));
        Assert.Contains("余裕消失",study.Reply(moved));
        Assert.Equal(0,moved.OtherLate);
        Assert.Equal(1,moved.OtherDelayed);
        Assert.Equal(Day(4),Planner.Calculate(input).Projects["B"].Finish);
    }

    [Fact]
    public void ConditionsUseActualHoursAndAnUnstartedSubstitute()
    {
        var study = DeliveryStudy.Calculate(DeliveryExample(),"A",requested:Day(9));
        Assert.Equal(Day(10),study.Baseline);
        Assert.Equal(Day(9),study.Earliest);
        var sub = Assert.Single(study.Rows,r => r.Mode == DeliveryMode.Substitute);
        Assert.False(sub.Conditional);
        Assert.Equal(1,sub.Reassignments);
        Assert.Equal(5,sub.Result.Works[103].Effort.Remaining);
        Assert.True(sub.RequestMet);
        Assert.Contains("5時間",study.Reply(sub));
        var holiday = Assert.Single(study.Rows,r => r.Mode == DeliveryMode.Holiday);
        var overtime = Assert.Single(study.Rows,r => r.Mode == DeliveryMode.Overtime);
        Assert.Equal(4,holiday.Holiday);
        Assert.Equal(4,overtime.Overtime);
        Assert.Equal(0,holiday.Overtime + overtime.Holiday);
        Assert.All(new[] {holiday,overtime}, option =>
        {
            Assert.True(option.Conditional);
            Assert.Contains("追加勤務の承認が必要",study.Reply(option));
            Assert.Equal(1,option.Result.Works[101].Work.WorkerId);
        });
        Assert.Contains("休日勤務",study.Reply(holiday));
        Assert.Contains("残業",study.Reply(overtime));
    }

    [Fact]
    public void FastestPendingAndApprovedDatesRemainSeparate()
    {
        var input = Standard() with { Projects=[new("A",Day(10))], Bookings=[], Links=[],
            Works=[new(33,"A",1,new(9),"dev")],
            Workers=[new(1,[..FullDay(3),..FullDay(4)],["dev"], ExtraLimit:3,
                Offers:[new(1,[Slot(3,16,19)])])] };
        var study = DeliveryStudy.Calculate(input,"A",requested:Day(3));
        Assert.Equal(Day(3),study.Earliest);
        Assert.Equal(Day(4),study.WithoutPending);
        input.Workers[0] = input.Workers[0] with { Offers=[new(1,[Slot(3,16,19)],Approved:true)] };
        var approved = DeliveryStudy.Calculate(input,"A",requested:Day(3));
        Assert.Equal(Day(3),approved.WithoutPending);
        Assert.Contains("承認済み",approved.Reply(approved.Rows[1]));
        Assert.Throws<InvalidOperationException>(() => approved.Reply(study.Rows[1]));
    }

    [Fact]
    public void InterruptionShowsThreeDatesAndNeverInventsAPriorDate()
    {
        var study = DeliveryStudy.Calculate(Urgent(),"X",Rush());
        // 2/1–2 development, 2/3 review, 2/4 testing.
        Assert.Equal(Day(4),study.Original);
        Assert.Equal(Day(9),study.Baseline);
        Assert.Contains("割り込み前",study.Reply(study.Rows[0]));
        Assert.Null(study.Rows[0].Others.Single(p => p.ProjectId == "Z").Original);
        var inserted = DeliveryStudy.Calculate(Urgent(),"Z",Rush());
        Assert.Null(inserted.Original);
        Assert.Contains("対象外",inserted.Reply(inserted.Rows[0]));
    }

    [Fact]
    public void NoDateNoApprovalAndLateWeekendsAreDistinct()
    {
        var input = Standard();
        input.Projects[0] = new("A",null,Approval:Day(11));
        var study = DeliveryStudy.Calculate(input,"A");
        var normal = Assert.Single(study.Rows);
        Assert.Null(normal.DeadlineMet);
        Assert.Null(normal.RequestMet);
        Assert.Contains("外部承認",study.Reply(normal));
        Assert.Contains("納期未定",study.Reply(normal));
        Assert.Equal("超過 1日",new DeliveryImpact("X",Day(5),Day(5),Day(5),Day(6),false).Status);
        input.Projects[0] = input.Projects[0] with { ApprovalUnknown=true };
        Assert.Throws<InvalidOperationException>(() => DeliveryStudy.Calculate(input,"A"));
    }

    [Fact]
    public void EveryOptionIncludesAllProjectsAndUntrustedNamesAreEscapedInCsv()
    {
        var input = Standard();
        input.Projects[1] = input.Projects[1] with { Id = "=1+2" };
        input.Works[2] = input.Works[2] with { ProjectId = "=1+2" };
        var study = DeliveryStudy.Calculate(input,"A");
        var csv = study.Csv();
        Assert.Contains("'=1+2",csv);
        var lines = csv.Split("\r\n",StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1 + study.Rows.Length*2,lines.Length);
        Assert.Contains("通常完了,対策なし完了,選択案完了",lines[0]);
        Assert.Contains("余裕消失",csv);
    }

    [Fact]
    public void ExistingCompletedProjectsAndCancellationCannotYieldNewReplies()
    {
        var plan = Standard();
        plan.Works[2] = plan.Works[2] with { Estimate = plan.Works[2].Estimate with { Completed = true } };
        Assert.Throws<InvalidOperationException>(() => DeliveryStudy.Calculate(plan,"B"));
        Assert.Throws<OperationCanceledException>(() => DeliveryStudy.Calculate(plan,"A",cancellationToken:new(true)));
    }
}
