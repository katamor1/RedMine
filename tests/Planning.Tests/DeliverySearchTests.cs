using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class DeliverySearchTests
{
    private static Worker Member(int id) =>
        new(id, [.. new[] { 3, 4, 5, 8, 9, 10 }.SelectMany(FullDay)], ["dev"]);

    private static Plan Shared(int? due) => new(Standard().Basis,
        [new("A", Day(5)), new("B", due is int d ? Day(d) : null, Priority: 2)],
        [Member(1)], [new(11, "A", 1, new(6), "dev"), new(12, "B", 1, new(6), "dev")], [], []);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnTimeAndUncommittedProjectsCanStillBeBroughtForward(bool committed)
    {
        var plan = Shared(4);
        if (!committed) plan.Projects[0] = plan.Projects[0] with { Deadline = null };
        Assert.Empty(Recommendations.Evaluate(plan).Candidates);
        var set = Recommendations.ForDelivery(plan, "A");
        Assert.Same(set.Before, set.Baseline);
        Assert.Equal(Day(4), set.Baseline.Projects["A"].Finish);
        var choice = Assert.Single(set.Candidates);
        Assert.IsType<Reprioritize>(Assert.Single(choice.Result.Changes));
        Assert.Equal(Day(3), choice.Result.Projects["A"].Finish);
        Assert.Equal(Day(4), choice.Result.Projects["B"].Finish);
        Assert.Equal(committed, choice.MeetsAllDeadlines);
        Assert.Equal(0, plan.Projects[0].Priority);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(null)]
    public void DoNotIntroduceOrWorsenOverrunsOrDelayAnotherUncommittedProject(int? due)
    {
        var set = Recommendations.ForDelivery(Shared(due), "A");
        Assert.True(set.Evaluated > 0);
        Assert.Empty(set.Candidates);
    }

    [Fact]
    public void EarlierFinishUsesRegisteredOffersAndOnlyUnstartedSubstitutions()
    {
        var team = new[]
        {
            Member(1) with { ExtraLimit = 2, Offers = [new(1, [Slot(3,16,18)])] },
            Member(2) with { Factors = new Dictionary<string,decimal> { ["dev"] = 1 } }
        };
        var plan = new Plan(Standard().Basis, [new("A", Day(10))], team,
            [new(11, "A", 1, new(12,6), "dev"), new(12, "A", 1, new(16,6,Progress: 50), "dev")], [], []);
        var set = Recommendations.ForDelivery(plan, "A");
        Assert.Equal(Day(8), set.Baseline.Projects["A"].Finish);
        var best = set.Candidates.First();
        Assert.Equal(Day(3), best.Result.Projects["A"].Finish);
        Assert.Equal(6, best.Result.Works[11].Effort.Remaining);
        Assert.True(best.Conditional);
        Assert.Equal(2, best.ExtraHours);
        Assert.Equal(1, best.Reassignments);
        Assert.Contains(set.Candidates, c => !c.Conditional && c.Result.Projects["A"].Finish == Day(4));
        Assert.All(set.Candidates, c =>
        {
            Assert.Equal(1, c.Result.Works[12].Work.WorkerId);
            Assert.Equal(Planner.Calculate(plan, c.Result.Changes).Allocations, c.Result.Allocations);
            Assert.Equal(Planner.Compare(plan, set.Before, c.Result).Transfers.Length, c.ChangedTickets);
        });
    }

    [Fact]
    public void ASubstitutesOwnExtraShiftCanMakeAnOtherwiseNeutralChangeUseful()
    {
        var replacement = Member(2) with
        {
            Factors = new Dictionary<string, decimal> { ["dev"] = 1 },
            ExtraLimit = 2, Offers = [new(2, [Slot(3,16,18)])]
        };
        var plan = new Plan(Standard().Basis, [new("A", Day(5))], [Member(1), replacement],
            [new(11, "A", 1, new(8,8), "dev")], [], []);
        var candidate = Assert.Single(Recommendations.ForDelivery(plan, "A").Candidates);
        Assert.Equal(Day(3), candidate.Result.Projects["A"].Finish);
        Assert.Equal(2, candidate.Result.Works[11].Work.WorkerId);
        Assert.True(candidate.Conditional);
        Assert.Equal(2, candidate.ExtraHours);
    }

    [Fact]
    public void CompareShiftPairsAndMovesEvenWhenIndividualShiftsDoNotAdvanceTheProject()
    {
        var plan = Standard();
        plan.Workers[0] = plan.Workers[0] with
        {
            Offers = [new(1, [Slot(3,16,18)]), new(1, [Slot(5,16,18)]),
                new(1, [Slot(6,9,12), Slot(6,13,14)], Approved: true),
                new(1, [Slot(6,9,12), Slot(6,13,14)], Approved: true, DayOff: Day(8))]
        };
        var set = Recommendations.ForDelivery(plan, "A");
        Assert.Contains(set.Candidates, c => c.Result.Changes is [Move]);
        Assert.Contains(set.Candidates, c => !c.Conditional && c.Result.Allocations.Any(a => a.Shift == Shift.Holiday));
        Assert.Contains(set.Candidates, c => c.Conditional && c.ExtraHours == 4 &&
            c.Result.Changes.OfType<Extra>().Count() == 2);
        Assert.All(set.Candidates, c => Assert.True(c.Result.Projects["A"].Finish < set.Baseline.Projects["A"].Finish));
    }

    [Fact]
    public void AnInsertedProjectUsesTheAcceptanceBaselineForTheTargetAndOtherProjects()
    {
        var plan = Shared(5);
        plan.Workers[0] = plan.Workers[0] with { ExtraLimit = 2, Offers = [new(1, [Slot(3,16,18)])] };
        var insert = new Insert(new("Z", Day(5)), new(99, "Z", 1, new(8), "dev", Urgent: true));
        var set = Recommendations.ForDelivery(plan, "Z", insert);
        Assert.False(set.Before.Projects.ContainsKey("Z"));
        Assert.Equal(Day(4), set.Baseline.Projects["Z"].Finish);
        var best = Assert.Single(set.Candidates);
        Assert.Equal(insert, best.Result.Changes[0]);
        Assert.Equal(Day(3), best.Result.Projects["Z"].Finish);
        Assert.True(best.Conditional);
    }

    [Fact]
    public void UnknownAndApprovalBoundDatesDoNotProduceSpuriousImprovements()
    {
        var plan = Shared(4);
        plan.Projects[0] = plan.Projects[0] with { ApprovalUnknown = true };
        var set = Recommendations.ForDelivery(plan, "A");
        Assert.Null(set.Baseline.Projects["A"].Finish);
        Assert.Empty(set.Candidates);
        plan.Projects[0] = plan.Projects[0] with { ApprovalUnknown = false, Approval = Day(4) };
        Assert.Empty(Recommendations.ForDelivery(plan, "A").Candidates);
        Assert.Throws<ArgumentException>(() => Recommendations.ForDelivery(plan, "missing"));
        Assert.Throws<OperationCanceledException>(() => Recommendations.ForDelivery(plan, "A",
            cancellationToken: new CancellationToken(canceled: true)));
    }
}
