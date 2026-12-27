using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class Step7ConflictTests
{
    private static readonly Basis AsOf = new(1, 1, 1, 1, new(2027, 2, 3, 9, 0, 0, TimeSpan.FromHours(9)));

    private static Worker Member(int id) => new(id,
        [.. FullDay(3), .. FullDay(4), .. FullDay(5), .. FullDay(8)], ["dev", "review"],
        ExtraLimit: 2, Factors: new Dictionary<string, decimal> { ["dev"] = 1 });

    private static Insert Emergency(int hours) => new(new("Z", Day(3)),
        new(501, "Z", 1, new(hours), "dev", Urgent: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaturdayFinishRequiresConsistentMondayAndTuesdayTransferDates(bool fixedTest)
    {
        var plan = new Plan(AsOf, [new("B", Day(9))],
            [Member(1), Member(2) with { Hours = [.. Member(2).Hours, .. FullDay(9)] }],
            [
                new(1, "B", 1, new(18), "dev", Day(3), Day(4)),
                new(2, "B", 2, new(6), "dev", Day(5), Day(5)),
                new(3, "B", 2, new(6), "review", Day(8), Day(8))
            ], [new(2, 3), new(1, 2)], fixedTest ? [new(2, Slot(8, 9, 12), BookingKind.Fixed)] : []);
        var before = Planner.Calculate(plan);
        var after = Planner.Calculate(plan, new SetRemaining(1, 19), new Extra(1, [Slot(6, 9, 10)], Approved: true));
        Assert.True(after.Feasible);
        Assert.Equal(Day(6), after.Works[1].Finish);
        Assert.Equal(before.Works[2].Start, after.Works[2].Start);
        if (fixedTest)
        {
            Assert.Throws<InvalidOperationException>(() => Planner.Compare(plan, before, after));
            return;
        }
        var comparison = Planner.Compare(plan, before, after);
        Assert.Equal(new DateOnly?[] { Day(6), Day(8), Day(9) }, comparison.Transfers.Select(t => t.Due));
        Assert.Equal(new DateOnly?[] { Day(3), Day(8), Day(9) }, comparison.Transfers.Select(t => t.Start));
        Assert.All(comparison.Transfers, t => Assert.Contains("同時確認", t.Check));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public void LaterReserveAbsorbsUrgentWorkBeforeItDisplacesRegularHours(int hours, int overflow)
    {
        var plan = new Plan(AsOf, [new("A", Day(3))],
            [Member(1) with { Reserve = [Slot(3, 14, 16)] }],
            [new(101, "A", 1, new(4), "dev")], [], []);
        var result = Planner.Calculate(plan, Emergency(hours));
        CheckAssignments(plan, result);
        Assert.Equal(hours - overflow, result.Allocations.Where(a => a.Shift == Shift.Reserve).Sum(a => a.Period.Hours));
        Assert.Equal(overflow, result.Allocations.Where(a => a.WorkId == 101 && a.Period.Day == Day(4)).Sum(a => a.Period.Hours));
        Assert.Equal(Day(3), result.Projects["Z"].Finish);
    }

    [Fact]
    public void SimultaneousIncidentsShareTheAfternoonReserveOnlyOnce()
    {
        var plan = new Plan(AsOf, [new("A", Day(3))],
            [Member(1) with { Reserve = [Slot(3, 14, 16)] }],
            [new(101, "A", 1, new(4), "dev")], [], []);
        var result = Planner.Calculate(plan, Emergency(2),
            new Insert(new("X", Day(3)), new(502, "X", 1, new(1), "dev", Urgent: true)));
        CheckAssignments(plan, result);
        Assert.Equal(2m, result.Allocations.Where(a => a.Shift == Shift.Reserve).Sum(a => a.Period.Hours));
        Assert.Equal(1m, result.Allocations.Where(a => a.WorkId == 101 && a.Period.Day == Day(4)).Sum(a => a.Period.Hours));
        Assert.Equal(Day(3), result.Projects["Z"].Finish);
        Assert.Equal(Day(3), result.Projects["X"].Finish);
    }

    [Fact]
    public void ALocalPriorityChangeKeepsStartedAndOtherWorkersInTheirOriginalOrder()
    {
        var plan = new Plan(AsOf, [new("A", Day(4)), new("B", Day(4))], [Member(1), Member(2)],
            [
                new(11, "A", 1, new(2, Progress: 50), "dev"),
                new(12, "B", 1, new(2, Progress: 50), "dev"),
                new(13, "A", 1, new(1), "dev"), new(14, "B", 1, new(1), "dev"),
                new(21, "A", 2, new(1), "dev"), new(22, "B", 2, new(1), "dev")
            ], [], []);
        var result = Planner.Calculate(plan, new Reprioritize("B", 10, 1));
        CheckAssignments(plan, result);
        int[] Order(int person) => result.Allocations.Where(a => a.WorkerId == person)
            .OrderBy(a => a.Period.Start).Select(a => a.WorkId).ToArray();
        Assert.Equal(new[] { 11, 12, 14, 13 }, Order(1));
        Assert.Equal(new[] { 21, 22 }, Order(2));
    }

    // On Wednesday, #101 has exactly three regular hours after the reserve and B's booking.
    // D depends on A across projects. The second developer already owes C the afternoon.
    private static Plan SharedPlan() => new(AsOf,
        [new("A", Day(3)), new("B", Day(3)), new("C", Day(3)), new("D", Day(4))],
        [Member(1) with { Reserve = [Slot(3, 9, 10)] }, Member(2)],
        [
            new(101, "A", 1, new(4, Entries: [new(1, 1, Day(2), 1)], Confirmation: new(3, 1, Day(2))),
                "dev", Day(2), Day(3)),
            new(201, "B", 1, new(2), "dev", Day(3), Day(3)),
            new(301, "C", 2, new(3), "dev", Day(3), Day(3)),
            new(401, "D", 2, new(2), "review", Day(4), Day(4))
        ],
        [new(101, 401)],
        [new(201, Slot(3, 10, 12), BookingKind.Fixed), new(301, Slot(3, 13, 16), BookingKind.Fixed)]);

    private static void CheckAssignments(Plan plan, params Result[] results)
    {
        foreach (var result in results)
        {
            Assert.True(result.Feasible);
            foreach (var employee in result.Allocations.GroupBy(a => a.WorkerId))
            {
                var ordered = employee.OrderBy(a => a.Period.Start).ToArray();
                for (int i = 1; i < ordered.Length; i++)
                    Assert.True(ordered[i - 1].Period.End <= ordered[i].Period.Start,
                        $"Overlapping assignments: {ordered[i - 1]} and {ordered[i]}");
            }
            foreach (var booking in plan.Bookings.Where(b => b.Kind == BookingKind.Fixed))
            {
                int owner = plan.Works.Single(w => w.Id == booking.WorkId).WorkerId;
                Assert.Contains(new Allocation(booking.WorkId, owner, booking.Period, Activity.Main, Shift.Regular),
                    result.Allocations);
            }
        }
    }

    [Fact]
    public void OnlyTheEmergencyOverflowDelaysTheDependentProject()
    {
        var plan = SharedPlan();
        var normal = Planner.Calculate(plan);
        var withinReserve = Planner.Calculate(plan, Emergency(1));
        var overflow = Planner.Calculate(plan, Emergency(2));
        // The first hour of this offer is already part of the standard shift.
        var recovered = Planner.Calculate(plan, Emergency(2), new Extra(1, [Slot(3, 15, 17)]));
        CheckAssignments(plan, normal, withinReserve, overflow, recovered);

        Assert.Equal(normal.Allocations, withinReserve.Allocations.Where(a => a.WorkId != 501));
        Assert.Equal(Slot(3, 9, 10), Assert.Single(overflow.Allocations, a => a.Shift == Shift.Reserve).Period);
        Assert.Equal(1m, overflow.Works[101].Agreed!.Shortage);
        var comparison = Planner.Compare(plan, normal, overflow);
        Assert.Equal(new Impact[]
        {
            new("A", Day(3), Day(4), Day(3)), new("B", Day(3), Day(3), Day(3)),
            new("C", Day(3), Day(3), Day(3)), new("D", Day(4), Day(5), Day(4)),
            new("Z", null, Day(3), Day(3))
        }, comparison.Impacts);
        Assert.Equal(new[] { 101, 401 }, comparison.Transfers.Select(t => t.WorkId));

        Assert.Equal(1m, recovered.ExtraHours);
        Assert.Equal(Day(3), recovered.Projects["A"].Finish);
        Assert.Equal(Day(4), recovered.Projects["D"].Finish);
        Assert.Equal(State.Conditional, recovered.Projects["A"].State);
        Assert.Equal(State.Conditional, recovered.Projects["D"].State);
        Assert.Equal(State.Scheduled, recovered.Projects["Z"].State);
    }

    [Fact]
    public void EmergencyAndHandoverMustRespectBothParticipantsOtherProjects()
    {
        var plan = SharedPlan();
        var transfer = new Handover(101, 2, 4, 1, 2, 1, Authorized: true);
        var delayed = Planner.Calculate(plan, Emergency(2), transfer);
        var recovered = Planner.Calculate(plan, Emergency(2), transfer,
            new Extra(2, [Slot(4, 16, 17)], Approved: true));
        CheckAssignments(plan, delayed, recovered);

        foreach (var result in new[] { delayed, recovered })
        {
            Assert.Equal(Slot(3, 14, 15), Assert.Single(result.Allocations, a => a.Activity == Activity.Preparation).Period);
            foreach (int worker in new[] { 1, 2 })
                Assert.Contains(new Allocation(101, worker, Slot(4, 9, 11), Activity.Meeting, Shift.Regular),
                    result.Allocations);
            Assert.Equal(6m, result.Works[101].Effort.Support);
            Assert.Equal(11m, result.Works[101].Effort.Total);
        }
        Assert.Equal(Day(5), delayed.Projects["A"].Finish);
        Assert.Equal(Day(8), delayed.Projects["D"].Finish);
        Assert.Equal(Day(4), recovered.Projects["A"].Finish);
        Assert.Equal(Day(5), recovered.Projects["D"].Finish);
        Assert.Equal(State.Scheduled, recovered.Projects["D"].State);
        Assert.Equal(1m, recovered.ExtraHours);
    }

    [Fact]
    public void EmergencyAndRegularProjectsShareOneOvertimeLimitAcrossDays()
    {
        var plan = new Plan(AsOf, [new("A", Day(4), Priority: 1), new("B", Day(4))], [Member(1)],
            [new(101, "A", 1, new(2), "dev"), new(201, "B", 1, new(6), "dev")], [], []);
        var result = Planner.Calculate(plan, Emergency(7), new Extra(1, [Slot(3, 16, 18)]),
            new Extra(1, [Slot(4, 16, 18)]));
        CheckAssignments(plan, result);
        Assert.Equal(2m, result.ExtraHours);
        Assert.Contains(new Allocation(501, 1, Slot(3, 16, 17), Activity.Main, Shift.Overtime), result.Allocations);
        Assert.Contains(new Allocation(101, 1, Slot(3, 17, 18), Activity.Main, Shift.Overtime), result.Allocations);
        Assert.Equal(1m, result.Works[201].Agreed!.Shortage);
        Assert.Equal(Day(5), result.Projects["B"].Finish);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASubstituteWhoWouldMakeAnotherProjectLateIsNotRecommended(bool fixedDeadline)
    {
        var plan = new Plan(AsOf,
            [new("A", Day(3), Priority: 1), new("B", Day(3)), new("C", Day(3), FixedDeadline: fixedDeadline)],
            [Member(1), Member(2), Member(3)],
            [
                new(101, "A", 1, new(6, Standard: 6), "dev"),
                new(201, "B", 1, new(6), "dev"),
                new(301, "C", 2, new(6), "dev")
            ], [], FullDay(3).Select(p => new Booking(201, p, BookingKind.Fixed)).ToArray());
        var normal = Planner.Calculate(plan);
        var harmful = Planner.Calculate(plan, new Reassign(101, 2));
        Assert.Equal(Day(4), normal.Projects["A"].Finish);
        Assert.Equal(Day(3), normal.Projects["C"].Finish);
        Assert.Equal(Day(3), harmful.Projects["A"].Finish);
        Assert.Equal(Day(4), harmful.Projects["C"].Finish);
        Assert.Equal(!fixedDeadline, harmful.Feasible);
        Assert.Equal(fixedDeadline, harmful.Diagnostics.Any(d => d.Code == "FixedDeadline"));

        var safe = Assert.Single(Planner.Propose(plan, "A"));
        CheckAssignments(plan, normal, safe);
        Assert.Equal(new Reassign(101, 3), Assert.Single(safe.Changes));
        Assert.All(safe.Projects.Values, p => Assert.Equal(Day(3), p.Finish));
    }
}
