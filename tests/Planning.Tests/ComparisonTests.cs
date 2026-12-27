using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class ComparisonTests
{
    [Fact]
    public void V03_OwnerOnlyImportStaysUnconfirmedUntilAnExplicitEstimateArrives()
    {
        var plan = Standard();
        plan.Works[0] = plan.Works[0] with { Estimate = new Estimate(36, 30) };
        var session = new PlanSession();
        var at = plan.Basis.AsOf;
        session.Sync(() => plan, at);
        plan.Works[0] = plan.Works[0] with { WorkerId = 2 };
        for (int i = 1; i <= 2; ++i)
        {
            var stale = session.Sync(() => plan, at.AddMinutes(i));
            Assert.Equal(State.Review, stale.Works[101].State);
            Assert.Null(stale.Projects["A"].Finish);
        }
        plan.Works[0] = plan.Works[0] with { Estimate = new Estimate(27, 30, PlannedFor: 2) };
        var actual = session.Sync(() => plan, at.AddMinutes(3)).Works[101];
        Assert.Equal(36m, actual.Work.Estimate.Initial);
        Assert.Equal(27m, actual.Effort.Remaining);
    }

    [Fact]
    public void V01_AnExhaustedEstimateBlocksDownstreamUntilReconfirmed()
    {
        var plan = Standard();
        var estimate = plan.Works[0].Estimate with
        {
            Confirmation = new(8, 1, Day(2)),
            Entries = [new(1,1,Day(2),16), new(2,1,Day(3),6), new(3,1,Day(4),2), new(4,1,Day(5),1)]
        };
        plan.Works[0] = plan.Works[0] with { Estimate = estimate };
        plan = plan with { Basis = plan.Basis with { AsOf = new(2027,2,5,10,0,0,TimeSpan.FromHours(9)) } };
        var result = Planner.Calculate(plan);
        Assert.Null(result.Works[101].Effort.Remaining);
        Assert.Null(result.Works[102].Finish);
        Assert.DoesNotContain(result.Allocations, a => a.WorkId == 102);
        var fresh = Planner.Calculate(plan, new SetRemaining(101,3));
        Assert.Equal(3m, fresh.Works[101].Effort.Remaining);
        Assert.Equal(Day(5), fresh.Works[101].Finish);
    }

    [Fact]
    public void RejectPartialOrOverlappingMovesWithoutApplyingOtherChanges()
    {
        var plan = Standard();
        foreach (var target in new[] { new[] { Slot(9,9,11) }, new[] { Slot(9,9,11), Slot(9,10,12) } })
        {
            var result = Planner.Calculate(plan, new SetRemaining(101,14),new Move(201,target));
            Assert.False(result.Feasible);
            Assert.Equal(24, result.Works[101].Effort.Remaining);
            Assert.Equal(Day(4), result.Works[201].Finish);
        }
    }

    [Fact]
    public void ContinuousTaskCannotIgnoreALaterFixedAppointment()
    {
        var plan = Standard();
        plan.Works[2] = plan.Works[2] with { Continuous = true, Estimate = new(2) };
        plan = plan with { Bookings = [new Booking(201,Slot(4,14,16),BookingKind.Fixed)] };
        var result = Planner.Calculate(plan);
        Assert.Equal(Slot(4,14,16), Assert.Single(result.Allocations, a => a.WorkId == 201).Period);
    }

    [Fact]
    public void FullCalendarSmokeTest()
    {
        var plan = Standard();
        var hours = Enumerable.Range(0,180).SelectMany(n => new[]
        {
            Period.On(Day(3).AddDays(n),9,12), Period.On(Day(3).AddDays(n),13,16)
        }).ToArray();
        var workers = Enumerable.Range(1,15).Select(n => new Worker(n,hours,["dev"])).ToArray();
        var tasks = Enumerable.Range(1,150).Select(n => new Work(n,"A",1+(n-1)%15,new(12),"dev")).ToArray();
        var run = Planner.Calculate(plan with { Workers = workers, Works = tasks, Projects = [new("A", Day(3).AddDays(90))],
            Bookings = [], Links = [] });
        Assert.True(run.Feasible);
        Assert.Equal(1800m, run.Allocations.Sum(a => a.Period.Hours));
        Assert.Equal(15,run.Allocations.Select(a => a.WorkerId).Distinct().Count());
        Assert.Equal(new DateOnly(2027,3,2),run.Projects["A"].Finish);
    }

    [Fact]
    public void D03_IncompleteWorkerCalendarPreventsAPromise()
    {
        var p = Standard();
        var result = Planner.Calculate(p with
        {
            Workers = p.Workers.Select(w => w.Id == 1 ? w with { Complete = false } : w).ToArray()
        });
        Assert.Null(result.Projects["A"].Finish);
        Assert.Equal(State.Review, result.Projects["B"].State);
        Assert.False(result.Feasible);
        Assert.Contains(result.Diagnostics, d => d.Code == "WorkerUnknown" && d.WorkId == 101);
    }

    [Fact]
    public void D06_OfflineSessionExportsConditionsWithoutPrivateFieldsOrFormulaCells()
    {
        var p = Standard();
        var session = new PlanSession();
        var baseline = session.Sync(() => p, p.Basis.AsOf, "A", "B");
        var plan = session.History.Single().Input;
        var extra = session.Calculate("残業", new Extra(1, [Slot(3,16,18),Slot(5,16,18)]));
        var approval = Planner.Compare(plan, baseline, session.CurrentForOutput(extra));
        Assert.Contains("承認", approval.ImpactCsv());
        var handover = session.Calculate("交代", new Handover(101,2,18,1,2,3,true));
        var csv = Planner.Compare(plan, baseline, session.CurrentForOutput(handover)).TransferCsv();
        Assert.Contains("転記要確認", csv);
        Assert.DoesNotContain("係数", csv);
        Assert.DoesNotContain("1.2", csv);
        var simulated = session.Calculate("仮案件", new Insert(new("=1+1",Day(19)), new(500,"=1+1",2,new(1),"dev")));
        var diff = Planner.Compare(plan, baseline, session.CurrentForOutput(simulated));
        Assert.Contains("'=1+1", diff.ImpactCsv());
        Assert.DoesNotContain("500", diff.TransferCsv());
        Assert.Equal(3, p.Works.Length);
    }

    [Fact]
    public void D07_OnlyBNeedsEditsEvenThoughBothForecastsHaveChanged()
    {
        var p = Standard();
        var diff = Planner.Compare(p, Planner.Calculate(p), Planner.Calculate(p, MoveB()));
        var transfer = Assert.Single(diff.Transfers);
        Assert.Equal(201, transfer.WorkId);
        Assert.Equal(Day(4), transfer.OldStart);
        Assert.Equal(Day(9), transfer.Due);
        Assert.Contains("2027-02-10", diff.Summary);
        Assert.Contains("2027-02-09", diff.Summary);
        Assert.Equal(Day(9), diff.Impacts.Single(i => i.ProjectId == "B").After);
    }

    [Fact]
    public void V09_ForecastAndRegisteredDifferencesUseDifferentBaselines()
    {
        var p = Standard();
        p.Works[0] = p.Works[0] with { Estimate = p.Works[0].Estimate with { Confirmation = new(14,1,Day(2)) } };
        var diff = Planner.Compare(p, Planner.Calculate(p), Planner.Calculate(p, new Advance(102, Day(8))));
        Assert.Equal(2, diff.Transfers.Length);
        Assert.Equal(Day(5), diff.Transfers.Single(t => t.WorkId == 101).Due);
        Assert.Equal(Day(1), diff.Transfers.Single(t => t.WorkId == 101).Start);
        Assert.Equal(Day(8), diff.Transfers.Single(t => t.WorkId == 102).Start);
        Assert.All(diff.Transfers, t => Assert.Contains("同時確認", t.Check));
        Assert.Contains("2027-02-05", diff.TransferCsv());
        Assert.Contains("2027-02-08", diff.ImpactCsv());
    }

    [Fact]
    public void V03_NewOwnersEstimateAppearsAlongsideTheReassignment()
    {
        var p = Standard();
        p.Works[0] = p.Works[0] with { Estimate = new Estimate(36,30,Initial:36) };
        var diff = Planner.Compare(p, Planner.Calculate(p), Planner.Calculate(p, new Reassign(101,2)));
        var transfer = diff.Transfers.Single(t => t.WorkId == 101);
        Assert.Equal(36, transfer.OldHours);
        Assert.Equal(27, transfer.Hours);
        Assert.Contains("転記要確認", transfer.Check);
    }

    [Fact]
    public void ProposalsPreferNormalWorkingTimeAndDoNotRecommendIneffectiveExtraHours()
    {
        var p = Standard();
        var proposals = Planner.Propose(p,"A",new Extra(1,[Slot(3,16,18),Slot(5,16,18)]));
        Assert.NotEmpty(proposals);
        Assert.IsType<Move>(Assert.Single(proposals.First().Changes));
        Assert.All(proposals, x => Assert.Equal(Day(9), x.Projects["A"].Finish));
        Assert.Contains(proposals, x => x.ExtraHours == 4);
        p.Projects[0] = p.Projects[0] with { Approval = Day(10) };
        Assert.Empty(Planner.Propose(p,"A",new Extra(1,[Slot(3,16,18),Slot(5,16,18)])));
    }

    [Fact]
    public void ReorderingAndBranchingDoNotChangeResultsOrDoubleBookPeople()
    {
        var p = Standard();
        var baseline = Planner.Calculate(p);
        var branch = Planner.Calculate(p, MoveB());
        var again = Planner.Calculate(p with { Works = p.Works.Reverse().ToArray(), Workers = p.Workers.Reverse().ToArray(),
            Bookings = p.Bookings.Reverse().ToArray() });
        Assert.Equal(baseline.Allocations, again.Allocations);
        Assert.Equal(Day(10), again.Projects["A"].Finish);
        Assert.Equal(Day(9), branch.Projects["A"].Finish);
        foreach (var run in new[] { baseline, branch, again })
        foreach (var person in run.Allocations.GroupBy(a => a.WorkerId))
        {
            var parts = person.OrderBy(a => a.Period.Start).ToList();
            for (int i = 1; i < parts.Count; i++)
                Assert.True(parts[i - 1].Period.End <= parts[i].Period.Start);
        }
    }
}
