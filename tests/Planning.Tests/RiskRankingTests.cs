using Xunit;

namespace Planning.Tests;

public class RiskRankingTests
{
    private static DateOnly Day(int offset) => new DateOnly(2027,2,1).AddDays(offset);
    private static readonly DateOnly Since = Day(-90);
    private static Period[] Shifts(int day) => [Period.On(Day(day),9,12),Period.On(Day(day),13,16)];

    private static Plan Example(bool alternative = true)
    {
        // Monday and Tuesday offer 12 hours in total. All past estimates were
        // already adjusted to 12 hours, regardless of their standard hours.
        int[] actual = [6,9,10,11,12,12,15,18,21,24];
        var history = actual.Select((hours,i) =>
        {
            var finish = Day(-7*(i+1));
            int id = 100+i;
            var entries = Enumerable.Range(0,(hours+5)/6)
                .Select(j => new ActualEntry(id*10+j,1,finish.AddDays(-j),Math.Min(hours-j*6,6))).ToArray();
            return new Work(id,$"H{i}",1,new(12,10,100,true,true,entries),"dev",
                entries[^1].Day,finish,Finished:finish);
        }).ToArray();
        var shifts = Enumerable.Range(0,14).SelectMany(Shifts).ToArray();
        return new(new(1,1,1,1,new(2027,2,1,9,0,0,TimeSpan.FromHours(9))),
            [new("A",Day(1)),..history.Select(w => new Project(w.ProjectId,w.Finished))],
            [new(1,shifts,["dev"],ExtraLimit:6),
             new(2,shifts,["dev","review"],Factors:alternative ? new Dictionary<string,decimal> { ["dev"]=0.9m } : null)],
            [new(1,"A",1,new(12,10),"dev",Day(0),Day(1)),..history],[],[],Days:14);
    }

    [Fact]
    public void SameNominalFinishCanStillImproveRiskAndReplayTheChosenPlan()
    {
        var plan = Example();
        var original = Planner.Calculate(plan);
        var comparison = RiskRanking.Calculate(plan,"A",Since);
        Assert.Null(comparison.Hold);
        Assert.Single(comparison.Rows,row => row.IsBaseline);
        var best = Assert.IsType<RiskRow>(comparison.Best);
        Assert.False(best.IsBaseline);
        Assert.Equal(Day(1),comparison.Baseline.Risk.Baseline);
        Assert.Equal(Day(1),best.Risk.Baseline);
        Assert.Equal(40m,comparison.Baseline.Risk.LatePercent);
        // 9h * (18,21,24)/12 > 12h. The 15h observation now fits.
        Assert.Equal(30m,best.Risk.LatePercent);
        Assert.Equal(0,Assert.Single(best.Risk.Factors).Personal);
        Assert.Equal(1,best.Reassignments);
        Assert.Equal(2,best.Result.Works[1].Work.WorkerId);
        Assert.Equal(9m,best.Result.Works[1].Effort.Remaining);
        Assert.Equal(0m,best.Preparation);
        Assert.Equal(0m,best.Overtime+best.Holiday);
        Assert.All(comparison.Rows,row =>
        {
            Assert.True(row.PeakLoad >= 0 && row.Imbalance >= 0);
            Assert.Equal(original.Basis,row.Result.Basis);
            Assert.Equal(Planner.Calculate(plan,row.Result.Changes).Allocations,row.Result.Allocations);
        });
        Assert.Equal(1,plan.Works[0].WorkerId);
        Assert.Equal(12m,plan.Works[0].Estimate.Planned);
        Assert.Equal(original.Allocations,Planner.Calculate(plan).Allocations);
    }

    [Fact]
    public void FixedPreparationIsChargedOnceAndCanEraseTheBenefit()
    {
        var plan = Example();
        var partial = RiskRanking.Calculate(plan,"A",Since,preparation:.75m);
        var winner = Assert.IsType<RiskRow>(partial.Best);
        Assert.Equal(.75m,winner.Preparation);
        Assert.Equal(9.75m,winner.Result.Works[1].Effort.Remaining);
        // 9*15/12 + .75 = 12. Multiplying the preparation as well gives
        // 12.1875 and would incorrectly push H6 out to Wednesday.
        Assert.Equal(Day(1),Assert.Single(winner.Risk.Cases,c => c.ProjectId=="H6").Finish);
        Assert.Equal(30m,winner.Risk.LatePercent);
        Assert.Equal(9.75m,Planner.Calculate(plan,winner.Result.Changes).Works[1].Effort.Remaining);
        var expensive = RiskRanking.Calculate(plan,"A",Since,preparation:3m);
        Assert.True(Assert.IsType<RiskRow>(expensive.Best).IsBaseline);
        Assert.Equal(40m,expensive.Baseline.Risk.LatePercent);
        Assert.Empty(expensive.Baseline.Result.Changes);
    }

    [Fact]
    public void InFlightWorkIsNeverHandedOverToTheFasterWorker()
    {
        var p = Example();
        p.Works[0] = p.Works[0] with { Estimate = new(24,20,50,true,
            Entries:[new(7,1,Day(-2),12)],Confirmation:new(12,1,Day(-1))) };
        var result = RiskRanking.Calculate(p,"A",Since);
        Assert.True(Assert.IsType<RiskRow>(result.Best).IsBaseline);
        Assert.All(result.Rows,row =>
        {
            Assert.Equal(1,row.Result.Works[1].Work.WorkerId);
            Assert.DoesNotContain(row.Result.Changes,c => c is Handover or Reassign);
        });
    }

    [Fact]
    public void PendingOvertimeIsReportedSeparatelyUntilApproved()
    {
        var p = Example(false);
        var proposal = new Extra(1,[Period.On(Day(0),16,19)]);
        p.Workers[0] = p.Workers[0] with { Offers=[proposal] };
        var before = RiskRanking.Calculate(p,"A",Since);
        Assert.True(Assert.IsType<RiskRow>(before.Best).IsBaseline);
        var waiting = Assert.IsType<RiskRow>(before.Pending);
        Assert.True(waiting.Risk.Conditional);
        Assert.Equal(30m,waiting.Risk.LatePercent);
        Assert.Equal(3m,waiting.Overtime);
        Assert.Equal(0m,waiting.Holiday);
        Assert.False(Assert.Single(p.Workers[0].Offers!).Approved);

        p.Workers[0] = p.Workers[0] with { Offers=[proposal with { Approved=true }] };
        var after = RiskRanking.Calculate(p,"A",Since);
        var approved = Assert.IsType<RiskRow>(after.Best);
        Assert.False(approved.Risk.Conditional);
        Assert.Equal(waiting.Risk.LatePercent,approved.Risk.LatePercent);
        Assert.Equal(3m,approved.Overtime);
        Assert.Null(after.Pending);
    }

    [Fact]
    public void ApprovedSaturdayIsHolidayWorkRatherThanOvertime()
    {
        var p = Example(false);
        p.Works[0] = p.Works[0] with { Start=Day(4),Due=Day(7) }; // Friday to Monday.
        p.Projects[0] = p.Projects[0] with { Deadline=Day(7) };
        p.Workers[0] = p.Workers[0] with { Offers=[new(1,Shifts(5),Approved:true)] };
        var result = RiskRanking.Calculate(p,"A",Since);
        var best = Assert.IsType<RiskRow>(result.Best);
        Assert.Equal(Day(7),result.Baseline.Risk.Baseline);
        Assert.Equal(Day(5),best.Risk.Baseline);
        Assert.Equal(20m,best.Risk.LatePercent);
        Assert.Equal(6m,best.Holiday);
        Assert.Equal(0m,best.Overtime);
    }

    [Fact]
    public void FasterAssignmentMustNotMakeAnotherProjectLate()
    {
        var p = Example();
        p.Projects[0] = p.Projects[0] with { Priority=5 };
        p.Workers[1] = p.Workers[1] with { Factors=new Dictionary<string,decimal> { ["dev"]=.6m } };
        p = p with
        {
            Projects=[..p.Projects,new("B",Day(0))],
            Works=[..p.Works,new(2,"B",2,new(6),"review",Day(0),Day(0))]
        };
        var unsafePlan = Planner.Calculate(p,new Reassign(1,2));
        Assert.Equal(Day(0),unsafePlan.Projects["A"].Finish);
        Assert.Equal(Day(1),unsafePlan.Projects["B"].Finish);
        var result = RiskRanking.Calculate(p,"A",Since);
        var best = Assert.IsType<RiskRow>(result.Best);
        Assert.True(best.IsBaseline);
        Assert.Equal(Day(0),best.Result.Projects["B"].Finish);
        Assert.Equal(0,best.OtherDelayed);
        Assert.Equal(0,best.OtherLateCases);
    }

    [Fact]
    public void ASubstituteCanEndangerAnotherProjectOnlyInTheReplays()
    {
        var p = Example();
        p.Projects[0] = p.Projects[0] with { Priority=5 };
        p.Workers[1] = p.Workers[1] with { Factors=new Dictionary<string,decimal> { ["dev"]=.6m } };
        p = p with
        {
            Projects=[..p.Projects,new("B",Day(1))],
            Works=[..p.Works,new(2,"B",2,new(6),"review",Day(1),Day(1))]
        };
        var result = RiskRanking.Calculate(p,"A",Since);
        var candidate = Assert.Single(result.Rows,r => r.Reassignments==1);
        // A nominally ends on Monday, but consumes some of B's Tuesday
        // capacity whenever the historical actual exceeds 12 hours.
        Assert.Equal(Day(0),candidate.Risk.Baseline);
        Assert.Equal(0m,candidate.Risk.LatePercent);
        Assert.Equal(0,candidate.OtherDelayed);
        Assert.Equal(4,candidate.OtherLateCases);
        Assert.Equal(4,candidate.WorsenedCases);
        Assert.NotNull(candidate.Hold);
        Assert.True(Assert.IsType<RiskRow>(result.Best).IsBaseline);
    }

    [Fact]
    public void InterruptionIsPartOfTheCommonBaselineAndEveryAlternative()
    {
        var p = Example();
        var insert = new Insert(new("X",Day(0)),new(55,"X",1,new(6),"dev",Day(0),Day(0),Urgent:true));
        var result = RiskRanking.Calculate(p,"A",Since,interruption:insert);
        Assert.Equal(Day(2),result.Baseline.Risk.Baseline);
        Assert.Equal(90m,result.Baseline.Risk.LatePercent);
        var best = Assert.IsType<RiskRow>(result.Best);
        Assert.Equal(30m,best.Risk.LatePercent);
        Assert.All(result.Rows,row =>
        {
            Assert.Equal(insert,Assert.Single(row.Result.Changes.OfType<Insert>()));
            Assert.Equal(Day(0),row.Result.Projects["X"].Finish);
        });
        Assert.DoesNotContain(p.Projects,project => project.Id=="X");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EquallyEffectiveSubstitutesAreRankedByPeakThenSpread(bool samePeak)
    {
        var p = Example();
        // Work next week cannot change the current week's deadline but does
        // count in the 14-day utilisation window. Each worker has 60 hours.
        p = p with
        {
            Workers=[..p.Workers,p.Workers[1] with { Id=3 }],
            Projects=[..p.Projects,new("B",Day(7))],
            Works=[..p.Works,new(2,"B",2,new(6),"review",Day(7),Day(7))]
        };
        if (samePeak)
            p = p with
            {
                Workers=[..p.Workers,new(4,p.Workers[0].Hours,["review"])],
                Projects=[..p.Projects,new("C",Day(9))],
                Works=[..p.Works,new(3,"C",4,new(18),"review",Day(7),Day(9))]
            };
        var result = RiskRanking.Calculate(p,"A",Since);
        var best = Assert.IsType<RiskRow>(result.Best);
        var busy = Assert.Single(result.Rows,row => row.Result.Works[1].Work.WorkerId==2);
        Assert.Equal(30m,best.Risk.LatePercent);
        Assert.Equal(busy.Risk.LatePercent,best.Risk.LatePercent);
        Assert.Equal(3,best.Result.Works[1].Work.WorkerId);
        Assert.Equal(samePeak ? 30m : 25m,busy.PeakLoad);
        Assert.Equal(samePeak ? 30m : 15m,best.PeakLoad);
        Assert.True(best.Imbalance < busy.Imbalance);
    }

    [Fact]
    public void AnEvenLoadAloneDoesNotJustifyChangingTheAssignee()
    {
        var p = Example();
        p.Workers[1] = p.Workers[1] with { Factors=new Dictionary<string,decimal> { ["dev"]=1.2m } };
        // Both the original assignee and substitute use the same peer evidence.
        var history = p.Works.Skip(1).Select(w => w with { WorkerId=3, Estimate=w.Estimate with
        {
            Entries=w.Estimate.Entries!.Select(e => e with { WorkerId=3 }).ToArray()
        } });
        p = p with
        {
            Workers=[..p.Workers,new(3,p.Workers[0].Hours,["dev"])],
            Projects=[..p.Projects,new("B",Day(7))],
            Works=[p.Works[0],..history,new(2,"B",1,new(6),"dev",Day(7),Day(7))]
        };
        var result = RiskRanking.Calculate(p,"A",Since);
        var best = Assert.IsType<RiskRow>(result.Best);
        Assert.True(best.IsBaseline);
        Assert.Equal(30m,best.PeakLoad);
        Assert.Equal(40m,best.Risk.LatePercent);
    }

    [Fact]
    public void InsufficientHistoryDoesNotProduceARecommendation()
    {
        var p = Example();
        var result = RiskRanking.Calculate(p,"A",Since,history:["H0","H1","H2","H3","H0"]);
        Assert.NotNull(result.Hold);
        Assert.Null(result.Best);
        Assert.Null(result.Pending);
        Assert.Equal(4,result.Baseline.Risk.Samples);
        Assert.Null(result.Baseline.Risk.LatePercent);
    }

    [Fact]
    public void AnExplicitRequestCanBeUsedWhenThereIsNoAgreedDeadline()
    {
        var p = Example();
        p.Projects[0] = p.Projects[0] with { Deadline=null };
        var unknown = RiskRanking.Calculate(p,"A",Since);
        Assert.NotNull(unknown.Hold);
        Assert.Null(unknown.Best);
        var result = RiskRanking.Calculate(p,"A",Since,requested:Day(1));
        var best = Assert.IsType<RiskRow>(result.Best);
        Assert.Null(best.Risk.LatePercent);
        Assert.Equal(30m,best.Risk.RequestLatePercent);
        Assert.Null(p.Projects[0].Requested);
    }

    [Fact]
    public void InvalidPreparationAndCancellationStopBeforeSearching()
    {
        var p = Example();
        foreach (decimal amount in new[] { -.25m,.1m,24.25m })
            Assert.ThrowsAny<ArgumentException>(() => RiskRanking.Calculate(p,"A",Since,preparation:amount));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            RiskRanking.Calculate(p,"A",Since,token:new CancellationToken(true)));
    }
}
