using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class RecommendationTests
{
    private static readonly Basis Basis = new(1, 2, 3, 4, new(2027, 2, 3, 9, 0, 0, TimeSpan.FromHours(9)));

    private static Worker Member(int id) => new(id,
        [.. new[] { 3, 4, 5, 8, 9, 10, 11, 12 }.SelectMany(FullDay)], ["dev", "test", "review"]);

    private static Plan Shared()
    {
        var team = Enumerable.Range(1, 15).Select(Member).ToArray();
        team[0] = team[0] with
        {
            ExtraLimit = 6,
            Offers = [new(1, [Slot(3, 16, 19)]), new(1, [Slot(4, 16, 19)])]
        };
        team[7] = team[7] with { Factors = new Dictionary<string, decimal> { ["test"] = .75m } };
        team[12] = team[12] with { Factors = new Dictionary<string, decimal> { ["dev"] = 1.2m } };
        return new(Basis, [new("A", Day(9)), new("B", Day(10)), new("C", Day(11))], team,
            [
                new(101, "A", 1, new(24, 20, Progress: 50), "dev"),
                new(102, "A", 2, new(12, 8), "test"),
                new(103, "A", 3, new(6), "review"),
                new(201, "B", 1, new(12, 10), "dev"),
                new(202, "B", 4, new(6), "test"),
                new(203, "B", 5, new(6), "review"),
                new(301, "C", 1, new(6), "dev"),
                new(302, "C", 6, new(6), "test"),
                new(303, "C", 7, new(6), "review")
            ], [new(101, 102), new(102, 103), new(201, 202), new(202, 203), new(301, 302), new(302, 303)], []);
    }

    [Fact]
    public void TwoUnstartedSubstitutesBeatTwoOvertimeOffersAfterAnInterruption()
    {
        var plan = Shared();
        var insert = new Insert(new("Z", Day(3)), new(501, "Z", 1, new(6), "dev", Urgent: true));
        var set = Recommendations.Evaluate(plan, insert);
        Assert.True(Recommendations.Describe(plan, set.Before).MeetsAllDeadlines);
        Assert.False(set.Before.Projects.ContainsKey("Z"));
        var after = Recommendations.Describe(plan, set.Baseline);
        Assert.Equal(3, after.LateCount);
        Assert.Equal(3, after.LateDays);
        Assert.Equal(insert, Assert.Single(set.Baseline.Changes));
        var best = set.Candidates.First();
        Assert.True(best.MeetsAllDeadlines);
        Assert.False(best.Conditional);
        Assert.Equal(0, best.ExtraHours);
        Assert.Equal(2, best.Reassignments);
        Assert.Equal(0, best.NewlyLate);
        Assert.Equal(1, best.Result.Works[101].Work.WorkerId);
        Assert.Equal(8, best.Result.Works[102].Work.WorkerId);
        Assert.Equal(6, best.Result.Works[102].Effort.Remaining);
        Assert.Equal(13, best.Result.Works[201].Work.WorkerId);
        Assert.Equal(12, best.Result.Works[201].Effort.Remaining);
        Assert.Equal(Day(9), best.Result.Projects["A"].Finish);
        Assert.Equal(Day(8), best.Result.Projects["B"].Finish);
        Assert.Equal(Day(10), best.Result.Projects["C"].Finish);
        var extra = Assert.Single(set.Candidates, r => r.ExtraHours == 6);
        Assert.True(extra.MeetsAllDeadlines);
        Assert.True(extra.Conditional);
        Assert.Equal(2, extra.Result.Changes.OfType<Extra>().Count());
        Assert.All(set.Candidates, r =>
        {
            Assert.Equal(plan.Basis, r.Result.Basis);
            Assert.Equal(insert, r.Result.Changes[0]);
            Assert.Equal(Day(3), r.Result.Projects["Z"].Finish);
            Assert.DoesNotContain(r.Result.Changes, c => c is Handover);
            Assert.Equal(Planner.Calculate(plan, r.Result.Changes).Allocations, r.Result.Allocations);
        });
        Assert.Equal(Planner.Calculate(plan).Allocations, set.Before.Allocations);
        Assert.Equal(Planner.Calculate(plan, insert).Allocations, set.Baseline.Allocations);
    }

    [Fact]
    public void MovingAnExplicitBookingPreservesTheOtherDeadlineAndComesBeforeApprovedOvertime()
    {
        var plan = Standard();
        var overtime = new Extra(1, [Slot(3, 16, 18), Slot(5, 16, 18)], Approved: true);
        plan.Workers[0] = plan.Workers[0] with { Offers = [overtime, overtime with { Approved = false }] };
        var set = Recommendations.Evaluate(plan);
        Assert.Same(set.Before, set.Baseline);
        var best = set.Candidates.First();
        var move = Assert.IsType<Move>(Assert.Single(best.Result.Changes));
        Assert.Equal(201, move.WorkId);
        Assert.Equal(MoveB().To, move.To);
        Assert.Equal(1, best.ChangedTickets);
        Assert.Equal(Day(9), best.Result.Projects["B"].Finish);
        Assert.Equal(new[] { false, true }, set.Candidates.Where(r => r.ExtraHours > 0).Select(r => r.Conditional));
        Assert.All(set.Candidates, r => Assert.True(r.MeetsAllDeadlines));
    }

    [Fact]
    public void OnlyUsefulHolidayShiftsAreShownAndWeekendOverrunsStillCount()
    {
        var offer = new Extra(1, [Slot(6, 9, 11)], Approved: true, DayOff: Day(9));
        var worker = Member(1) with
        {
            ExtraLimit = 2,
            Offers = [offer, offer with { DayOff = Day(5) }, offer with { WorkerId = 2 },
                new(1, [Slot(6, 9, 10), Slot(6, 9, 11)])]
        };
        var plan = new Plan(Basis, [new("A", Day(5))], [worker, Member(2) with { ExtraLimit = 6 }],
            [new(101, "A", 1, new(8), "dev", Day(5))], [], []);
        var set = Recommendations.Evaluate(plan);
        Assert.Equal(Day(8), set.Baseline.Projects["A"].Finish);
        var candidate = Assert.Single(set.Candidates);
        Assert.Equal(offer, Assert.Single(candidate.Result.Changes));
        Assert.Equal(Day(6), candidate.Result.Projects["A"].Finish);
        Assert.Equal(1, candidate.LateCount);
        Assert.Equal(0, candidate.LateDays);
        Assert.False(candidate.MeetsAllDeadlines);
        Assert.False(candidate.Conditional);
        Assert.Equal(2, candidate.ExtraHours);
        Assert.Contains("振替休", candidate.Title);
    }

    [Fact]
    public void LocalPriorityCanRescueAFixedDeadlineAndNeverChangesTheInitialPriority()
    {
        var plan = new Plan(Basis, [new("A", Day(3), FixedDeadline: true), new("B", Day(4), Priority: 2)],
            [Member(1)], [new(11, "A", 1, new(6), "dev"), new(12, "B", 1, new(6), "dev")], [], []);
        var set = Recommendations.Evaluate(plan);
        Assert.False(set.Baseline.Feasible);
        var choice = Assert.Single(set.Candidates);
        Assert.True(choice.MeetsAllDeadlines);
        Assert.Equal(new Reprioritize("A", 3, 1), Assert.Single(choice.Result.Changes));
        Assert.Equal(0, plan.Projects[0].Priority);
        plan.Projects[0] = plan.Projects[0] with { Deadline = Day(4) };
        var safe = Recommendations.Evaluate(plan);
        Assert.Empty(safe.Candidates);
        Assert.Equal(0, safe.Evaluated);
        plan.Projects[0] = plan.Projects[0] with { Deadline = null };
        Assert.False(Recommendations.Describe(plan, Planner.Calculate(plan)).MeetsAllDeadlines);
    }

    [Fact]
    public void NoImplicitOvertimeOrHandoverAndNoDisplacementOfAnOnTimeProject()
    {
        var factors = new Dictionary<string, decimal> { ["dev"] = 1 };
        var plan = new Plan(Basis, [new("A", Day(3), Priority: 1), new("B", Day(3)), new("C", Day(3))],
            [Member(1) with { ExtraLimit = 6 }, Member(2) with { Factors = factors },
                Member(3) with { Skills = ["review"], Factors = factors }, Member(4)],
            [
                new(101, "A", 1, new(6, 6), "dev"),
                new(201, "B", 1, new(6, 6), "dev"),
                new(301, "C", 2, new(6), "dev")
            ], [], FullDay(3).Select(t => new Booking(201, t, BookingKind.Fixed)).ToArray());
        Assert.Empty(Recommendations.Evaluate(plan).Candidates);
        plan.Workers[3] = Member(4) with { Factors = factors };
        var safe = Assert.Single(Recommendations.Evaluate(plan).Candidates);
        Assert.Equal(new Reassign(101, 4), Assert.Single(safe.Result.Changes));
        plan.Works[0] = plan.Works[0] with { Estimate = new(6, 6, Started: true) };
        Assert.Empty(Recommendations.Evaluate(plan).Candidates);
    }

    [Fact]
    public void SearchIsCancellableAndBoundedWithManyEligibleWorkers()
    {
        var staff = Enumerable.Range(1, 15).Select(i => Member(i) with
            { Factors = new Dictionary<string, decimal> { ["dev"] = 1 } }).ToArray();
        var works = Enumerable.Range(1, 150).Select(i => new Work(i, "A", i % 15 + 1, new(1, 1), "dev")).ToArray();
        var plan = new Plan(Basis, [new("A", Day(3))], staff, works, [], []);
        Assert.Throws<OperationCanceledException>(() => Recommendations.Evaluate(plan,
            cancellationToken: new CancellationToken(canceled: true)));
        var set = Recommendations.Evaluate(plan);
        Assert.True(set.Truncated);
        Assert.InRange(set.Evaluated, 1, 16);
    }
}
