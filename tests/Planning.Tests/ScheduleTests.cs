using Xunit;
using Planning;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class ScheduleTests
{
    private static Plan WithWorker(Plan plan, int id, Func<Worker, Worker> edit) => plan with
    {
        Workers = plan.Workers.Select(w => w.Id == id ? edit(w) : w).ToArray()
    };

    private static Plan WithBooking(Plan plan, int id, BookingKind kind) => plan with
    {
        Bookings = plan.Bookings.Select(b => b.WorkId == id ? b with { Kind = kind } : b).ToArray()
    };

    private static Extra Overtime() => new(1, [Slot(3, 16, 18), Slot(5, 16, 18)]);
    private static Extra Saturday() => new(1, [Slot(6, 9, 12), Slot(6, 13, 14)]);
    private static Handover ToWorkerTwo() => new(101, 2, 18, 1, 2, 3, Authorized: true);

    // Check the complete occupied interval, allowing the engine to emit individual slots.
    private static void AssertBand(Result result, int task, int worker, Activity activity, Period expected)
    {
        var parts = result.Allocations
            .Where(a => a.WorkId == task && a.WorkerId == worker && a.Activity == activity &&
                        a.Period.Start < expected.End && a.Period.End > expected.Start)
            .OrderBy(a => a.Period.Start).ToArray();
        Assert.Equal(expected.Hours, parts.Sum(a => a.Period.Hours));
        var cursor = expected.Start;
        foreach (var part in parts)
        {
            Assert.Equal(cursor, part.Period.Start);
            cursor = part.Period.End;
        }
        Assert.Equal(expected.End, cursor);
    }

    [Fact]
    public void A01_LateImplementationDisplacesOnlyTheTentativeReview()
    {
        var result = Planner.Calculate(Standard());
        Assert.Equal(Day(9), result.Works[101].Finish);
        Assert.Equal(Day(10), result.Works[102].Start);
        Assert.Equal(Day(10), result.Projects["A"].Finish);
        Assert.Equal(1, result.Projects["A"].LateDays);
        Assert.Equal(4m, result.Works[101].Agreed!.Shortage);
        Assert.Equal(Day(4), result.Projects["B"].Finish);
        AssertBand(result, 201, 1, Activity.Main, Slot(4, 9, 12));
        AssertBand(result, 201, 1, Activity.Main, Slot(4, 13, 14));
    }

    [Fact]
    public void A02_MovingBMeetsBothDeadlinesWithoutExtraTimeOrHandover()
    {
        var result = Planner.Calculate(Standard(), MoveB());
        Assert.True(result.Feasible);
        Assert.Equal(Day(8), result.Works[101].Finish);
        Assert.Equal(Day(9), result.Projects["A"].Finish);
        Assert.Equal(Day(9), result.Projects["B"].Finish);
        Assert.Equal(0m, result.ExtraHours);
        Assert.Equal(1, result.Works[101].Work.WorkerId);
        foreach (var slot in MoveB().To) AssertBand(result, 201, 1, Activity.Main, slot);
    }

    [Fact]
    public void A03_OvertimeRequiresApprovalAndPreservesTheBaseline()
    {
        var plan = Standard();
        var proposal = Planner.Calculate(plan, Overtime());
        Assert.Equal(State.Conditional, proposal.Projects["A"].State);
        Assert.Equal(Day(9), proposal.Projects["A"].Finish);
        Assert.Equal(Day(4), proposal.Projects["B"].Finish);
        Assert.Equal(4m, proposal.Allocations.Where(a => a.Shift == Shift.Overtime).Sum(a => a.Period.Hours));
        foreach (var period in Overtime().Hours) AssertBand(proposal, 101, 1, Activity.Main, period);
        var approved = Planner.Calculate(plan, Overtime() with { Approved = true });
        Assert.Equal(State.Scheduled, approved.Projects["A"].State);
        Assert.Equal(Day(9), approved.Projects["A"].Finish);
        var baseline = Planner.Calculate(plan);
        Assert.Equal(0m, baseline.ExtraHours);
        Assert.Equal(Day(10), baseline.Projects["A"].Finish);
    }

    [Fact]
    public void A04_SaturdayOnlyExtendsTheSelectedWorkersCalendar()
    {
        var result = Planner.Calculate(Standard(), Saturday());
        Assert.Equal(Day(9), result.Projects["A"].Finish);
        Assert.Equal(Day(4), result.Projects["B"].Finish);
        var saturday = result.Allocations.Where(a => a.Period.Day == Day(6)).ToArray();
        Assert.Equal(4m, saturday.Sum(a => a.Period.Hours));
        Assert.All(saturday, a =>
        {
            Assert.Equal(1, a.WorkerId);
            Assert.Equal(Shift.Holiday, a.Shift);
        });
    }

    [Fact]
    public void A05_CompensatoryLeaveOffsetsSaturdayWork()
    {
        var result = Planner.Calculate(Standard(), Saturday() with { DayOff = Day(8) });
        Assert.Equal(18m, result.Allocations.Where(a => a.WorkId == 101 && a.Period.Day <= Day(8))
            .Sum(a => a.Period.Hours));
        Assert.DoesNotContain(result.Allocations, a => a.WorkerId == 1 && a.Period.Day == Day(8));
        Assert.Equal(Day(9), result.Works[101].Finish);
        Assert.Equal(Day(10), result.Projects["A"].Finish);
    }

    [Fact]
    public void A06_FreeMondayDoesNotAutomaticallyAdvanceReview()
    {
        var plan = Standard();
        var shorter = new SetRemaining(101, 14);
        var result = Planner.Calculate(plan, shorter);
        Assert.Equal(Day(5), result.Works[101].Finish);
        Assert.DoesNotContain(result.Allocations, a => a.WorkerId == 1 && a.Period.Day == Day(8));
        Assert.Equal(Day(9), result.Projects["A"].Finish);
        var advanced = Planner.Calculate(plan, shorter, new Advance(102, Day(8)));
        Assert.Equal(Day(8), advanced.Projects["A"].Finish);
        Assert.Equal(Day(8), plan.Works.Single(w => w.Id == 101).Due);
    }

    [Fact]
    public void A07_ReviewerAbsencePreventsAdvancement()
    {
        var plan = WithWorker(Standard(), 3, w => w with { Unavailable = FullDay(8) });
        var result = Planner.Calculate(plan, new SetRemaining(101, 14), new Advance(102, Day(8)));
        Assert.Equal(Day(5), result.Works[101].Finish);
        Assert.Equal(Day(9), result.Projects["A"].Finish);
        Assert.DoesNotContain(result.Allocations, a => a.Period.Day == Day(8) && a.WorkerId is 1 or 3);
    }

    [Fact]
    public void A08_ApprovalDateRemainsBindingEvenWithMoreHours()
    {
        var plan = Standard();
        plan = plan with { Projects = plan.Projects.Select(p => p.Id == "A" ? p with { Approval = Day(10) } : p).ToArray() };
        var result = Planner.Calculate(plan, MoveB());
        Assert.Equal(Day(9), result.Works[102].Finish);
        Assert.True(result.Projects["A"].ApprovalWait);
        Assert.Equal(Day(10), result.Projects["A"].Finish);
        Assert.Equal(Day(10), Planner.Calculate(plan, MoveB(), Overtime()).Projects["A"].Finish);
    }

    [Fact]
    public void A09_FixedBookingCannotBeMoved()
    {
        var plan = WithBooking(Standard(), 201, BookingKind.Fixed);
        Assert.False(Planner.Calculate(plan, MoveB()).Feasible);
        var result = Planner.Calculate(plan);
        Assert.Equal(Day(4), result.Projects["B"].Finish);
        Assert.Equal(Day(10), result.Projects["A"].Finish);
        Assert.Equal(Day(9), Planner.Calculate(plan, Saturday()).Projects["A"].Finish);
    }

    [Fact]
    public void A10_ExtraHoursLimitIsSharedAcrossDates()
    {
        var plan = WithWorker(Standard(), 1, w => w with { ExtraLimit = 2 });
        var result = Planner.Calculate(plan, Overtime());
        Assert.Equal(2m, result.ExtraHours);
        Assert.Equal(Day(9), result.Works[101].Finish);
        Assert.Equal(Day(10), result.Projects["A"].Finish);
        Assert.Equal(1, result.Projects["A"].LateDays);
    }

    [Fact]
    public void A11_StartedWorkRequiresExplicitHandoverPermission()
    {
        var plan = Standard();
        Assert.False(Planner.Calculate(plan, ToWorkerTwo() with { Authorized = false }).Feasible);
        Assert.False(Planner.Calculate(plan, new Reassign(101, 2, 18)).Feasible);
        var baseline = Planner.Calculate(plan);
        Assert.Equal(1, baseline.Works[101].Work.WorkerId);
        Assert.True(Planner.Calculate(plan, MoveB()).Feasible);
    }

    [Fact]
    public void A12_HandoverAccountsForBothParticipantsAndKeepsPastActuals()
    {
        var result = Planner.Calculate(Standard(), ToWorkerTwo());
        Assert.True(result.Feasible);
        AssertBand(result, 101, 1, Activity.Preparation, Slot(3, 9, 10));
        AssertBand(result, 101, 1, Activity.Meeting, Slot(3, 10, 12));
        AssertBand(result, 101, 2, Activity.Meeting, Slot(3, 10, 12));
        AssertBand(result, 101, 2, Activity.Training, Slot(3, 13, 16));
        foreach (int day in new[] { 4, 5, 8 })
            foreach (var period in FullDay(day)) AssertBand(result, 101, 2, Activity.Main, period);
        var work = result.Allocations.Where(a => a.WorkId == 101).ToArray();
        Assert.Equal(3m, work.Where(a => a.WorkerId == 1).Sum(a => a.Period.Hours));
        Assert.Equal(23m, work.Where(a => a.WorkerId == 2).Sum(a => a.Period.Hours));
        Assert.Equal(26m, work.Sum(a => a.Period.Hours));
        var effort = result.Works[101].Effort;
        Assert.Equal(16m, effort.Actual);
        Assert.Equal(18m, effort.Remaining);
        Assert.Equal(8m, effort.Support);
        Assert.Equal(42m, effort.Total);
        Assert.Equal(Day(9), result.Projects["A"].Finish);
    }

    [Fact]
    public void A13_ExplanationWaitsForTwoContiguousSharedHours()
    {
        var plan = WithWorker(Standard(), 1, w => w with { Unavailable = [Slot(3, 13, 16)] });
        plan = WithWorker(plan, 2, w => w with { Unavailable = [Slot(3, 9, 12)] });
        var result = Planner.Calculate(plan, ToWorkerTwo());
        Assert.DoesNotContain(result.Allocations, a => a.Activity == Activity.Meeting && a.Period.Day == Day(3));
        AssertBand(result, 101, 1, Activity.Meeting, Slot(4, 14, 16));
        AssertBand(result, 101, 2, Activity.Meeting, Slot(4, 14, 16));
        Assert.NotEqual(Day(9), result.Projects["A"].Finish);
    }

    private static Plan Isolated(Work[] tasks, Link[]? links = null, Booking[]? bookings = null) =>
        Standard() with { Projects = [new("A", Day(9))], Works = tasks, Links = links ?? [], Bookings = bookings ?? [] };

    [Fact]
    public void C01_LastPredecessorDeterminesStartAndDuplicateLinksDoNotDelayIt()
    {
        var plan = Isolated([
            new(101, "A", 1, new(6), "dev", Day(5), Day(5)),
            new(102, "A", 2, new(6), "dev", Day(8), Day(8)),
            new(103, "A", 3, new(6), "review", Day(5), Day(9))
        ], [new(101, 103), new(102, 103), new(102, 103)]);
        var result = Planner.Calculate(plan);
        Assert.Equal(Day(5), result.Works[101].Finish);
        Assert.Equal(Day(8), result.Works[102].Finish);
        Assert.Equal(Day(9), result.Works[103].Start);
        Assert.Equal(6m, result.Allocations.Where(a => a.WorkId == 103).Sum(a => a.Period.Hours));
    }

    [Fact]
    public void C02_OneDayDelaySkipsTheWeekendAndMonday()
    {
        var plan = Isolated([
            new(101, "A", 1, new(6), "dev", Day(5), Day(5)),
            new(102, "A", 3, new(6), "review", Day(5), Day(9))
        ], [new(101, 102, Delay: 1)]);
        var result = Planner.Calculate(plan);
        Assert.Equal(Day(5), result.Works[101].Finish);
        Assert.Equal(Day(9), result.Works[102].Start);
    }

    [Fact]
    public void C03_BrokenDependencyBlocksTheAffectedChainOnly()
    {
        var sample = Standard();
        var plan = sample with
        {
            Works = sample.Works.Select(w => w.Id == 201 ? w with { WorkerId = 2 } : w).ToArray()
        };
        Link[][] variants = [[new(101, 102), new(102, 101)], [new(999, 101), new(101, 102)]];
        foreach (var links in variants)
        {
            var result = Planner.Calculate(plan with { Links = links });
            Assert.Equal(State.Review, result.Works[101].State);
            Assert.Equal(State.Review, result.Works[102].State);
            Assert.Contains(result.Diagnostics, d => d.WorkId == 101 || d.RelatedId == 101);
            Assert.Null(result.Projects["A"].Finish);
            Assert.Equal(State.Scheduled, result.Projects["B"].State);
            Assert.Equal(Day(4), result.Projects["B"].Finish);
        }
    }

    [Fact]
    public void C05_MorningReserveAndCompletedWorkDoNotConsumeTheAfternoon()
    {
        var plan = Isolated([
            new(101, "A", 1, new(2, Completed: true, Entries: [new(1, 1, Day(3), 2)]),
                "dev", Finished: Day(3), Urgent: true),
            new(102, "A", 1, new(1, Completed: true, Entries: [new(2, 1, Day(3), 1)]),
                "dev", Finished: Day(3)),
            new(103, "A", 1, new(3), "dev", Day(3), Day(3))
        ]);
        plan = WithWorker(plan, 1, w => w with { Reserve = [Slot(3, 9, 11)] });
        var result = Planner.Calculate(plan with { Basis = plan.Basis with { AsOf = plan.Basis.AsOf.AddHours(3) } });
        AssertBand(result, 103, 1, Activity.Main, Slot(3, 13, 16));
        Assert.Equal(3m, result.Allocations.Sum(a => a.Period.Hours));
    }

    [Fact]
    public void C06_OverlappingFixedReviewsConflictDespiteSpareDailyCapacity()
    {
        var overlap = Slot(8, 9, 11);
        var plan = Isolated([
            new(101, "A", 3, new(2), "review", Day(8), Day(8)),
            new(102, "A", 3, new(2), "review", Day(8), Day(8))
        ], bookings: [new(101, overlap, BookingKind.Fixed), new(102, overlap, BookingKind.Fixed)]);
        var result = Planner.Calculate(plan);
        Assert.False(result.Feasible);
        foreach (var id in new[] { 101, 102 })
        {
            Assert.Equal(State.Conflict, result.Works[id].State);
            Assert.Contains(result.Diagnostics, d => d.WorkId == id || d.RelatedId == id);
        }
        Assert.DoesNotContain(result.Allocations, a =>
            a.Period.Start < overlap.Start || a.Period.End > overlap.End);
    }

    [Fact]
    public void C07_UrgentWorkDelaysReviewUnlessAnEligibleSubstituteTakesIt()
    {
        var plan = Urgent();
        var baseline = Planner.Calculate(plan);
        var delayed = Planner.Calculate(plan, Rush());
        var delegated = Planner.Calculate(plan, Rush(), new Reassign(302, 4, 6));
        Assert.Equal(Day(3), baseline.Works[302].Start);
        Assert.Equal(Day(4), baseline.Projects["X"].Finish);
        Assert.Equal(Day(2), delayed.Works[501].Finish);
        Assert.Equal(Day(4), delayed.Works[301].Finish);
        Assert.Equal(Day(8), delayed.Works[302].Start);
        Assert.Equal(Day(9), delayed.Projects["X"].Finish);
        Assert.True(delegated.Feasible);
        Assert.Equal(Day(5), delegated.Works[302].Start);
        Assert.Equal(Day(8), delegated.Projects["X"].Finish);
        foreach (var slot in FullDay(5)) AssertBand(delegated, 302, 4, Activity.Main, slot);
        foreach (var result in new[] { baseline, delayed, delegated })
        {
            Assert.Equal(Day(5), result.Projects["Y"].Finish);
            foreach (var slot in FullDay(5)) AssertBand(result, 401, 3, Activity.Main, slot);
        }
    }

    [Fact]
    public void C08_RequestedDateDoesNotReplaceTheAgreedDeadline()
    {
        var plan = Standard();
        var result = Planner.Calculate(plan, MoveB(), new RequestDate("A", Day(8)));
        Assert.Equal(Day(9), plan.Projects.Single(p => p.Id == "A").Deadline);
        Assert.Equal(Day(9), result.Projects["A"].Finish);
        Assert.Equal(0, result.Projects["A"].LateDays);
        Assert.Equal(1, result.Projects["A"].RequestedLateDays);
    }

    [Fact]
    public void C09_ContinuousReviewWaitsForOneThreeHourBlock()
    {
        var plan = Isolated([new(102, "A", 3, new(3), "review", Day(3), Day(5), Continuous: true)]);
        plan = WithWorker(plan, 3, w => w with { Hours = [Slot(3, 9, 11), Slot(4, 9, 11), .. FullDay(5)] });
        var result = Planner.Calculate(plan);
        Assert.Equal(Day(5), result.Works[102].Start);
        AssertBand(result, 102, 3, Activity.Main, Slot(5, 9, 12));
    }

    [Fact]
    public void E10_RoundOnceForPlacementOnly()
    {
        var plan = Isolated([new(101, "A", 1, new(1.1m), "dev", Day(3), Day(3))]);
        var result = Planner.Calculate(plan);
        Assert.Equal(1.25m, result.Allocations.Where(a => a.WorkId == 101).Sum(a => a.Period.Hours));
        Assert.Equal(1.1m, result.Works[101].Work.Estimate.Planned);
        Assert.Equal(1.1m, result.Works[101].Effort.Total);
    }

    [Fact]
    public void V05_RecheckTheReservationKindAfterThePredecessorSlips()
    {
        foreach (var kind in Enum.GetValues<BookingKind>())
        {
            var plan = WithBooking(Standard(), 102, kind);
            var initial = Planner.Calculate(plan, new SetRemaining(101, 20));
            Assert.Equal(Day(9), initial.Works[102].Start);
            var revised = Planner.Calculate(plan);
            Assert.Equal(Day(9), revised.Works[101].Finish);
            Assert.Equal(Day(4), revised.Projects["B"].Finish);
            if (kind == BookingKind.Tentative)
            {
                Assert.Equal(Day(10), revised.Works[102].Start);
                Assert.Contains(revised.Diagnostics, d => d.WorkId == 102);
            }
            else
            {
                Assert.Equal(kind == BookingKind.Fixed ? State.Conflict : State.Review, revised.Works[102].State);
                Assert.DoesNotContain(revised.Allocations, a => a.WorkId == 102 && a.Period.Day != Day(9));
                var moved = Planner.Calculate(plan, new Move(102, FullDay(10)));
                Assert.Equal(kind == BookingKind.Explicit, moved.Feasible);
                if (kind == BookingKind.Explicit) Assert.Equal(Day(10), moved.Works[102].Start);
            }
        }
    }

    private static Plan PrioritySample()
    {
        // The input order for #304 and #303 is deliberately the reverse of ID order.
        var start = Slot(3, 9, 10).Start;
        var fixedSlot = new Period(start, start.AddMinutes(15));
        var explicitSlot = new Period(start.AddMinutes(15), start.AddMinutes(30));
        var startedSlot = new Period(start.AddMinutes(30), start.AddHours(1));
        return Standard() with
        {
            Projects = [
                new("P1", Day(8), 1), new("P2", Day(5), 1), new("P3", Day(5), 1),
                new("P4", Day(5), 1), new("P5", Day(9), 0), new("Other", Day(9))
            ],
            Works = [
                new(301, "P1", 1, new(1), "dev", Day(3), Day(3)),
                new(302, "P2", 1, new(1), "dev", Day(3), Day(5)),
                new(304, "P4", 1, new(1), "dev", Day(3), Day(4)),
                new(303, "P3", 1, new(1), "dev", Day(3), Day(4)),
                new(305, "P5", 1, new(1), "dev", Day(3), Day(5)),
                new(306, "Other", 1, new(.25m), "dev", Day(3), Day(3)),
                new(307, "Other", 1, new(.25m), "dev", Day(3), Day(3)),
                new(308, "Other", 1, new(1, Progress: 50, Started: true), "dev", Day(3), Day(3)),
                new(309, "Other", 2, new(1), "dev", Day(3), Day(3))
            ],
            Links = [],
            Bookings = [
                new(301, Slot(3, 10, 11), BookingKind.Tentative),
                new(302, Slot(3, 11, 12), BookingKind.Tentative),
                new(304, Slot(3, 13, 14), BookingKind.Tentative),
                new(303, Slot(3, 14, 15), BookingKind.Tentative),
                new(305, Slot(3, 15, 16), BookingKind.Tentative),
                new(306, fixedSlot, BookingKind.Fixed),
                new(307, explicitSlot, BookingKind.Explicit),
                new(308, startedSlot, BookingKind.Tentative),
                new(309, Slot(3, 9, 10), BookingKind.Tentative)
            ]
        };
    }

    [Fact]
    public void V06_ReorderOnlyMovableTentativeWorkByPrioritySlackDueDateAndId()
    {
        var plan = PrioritySample();
        var baseline = Planner.Calculate(plan);
        var changed = Planner.Calculate(plan, new Reprioritize("P5", 2, 1));
        var slots = plan.Bookings.Where(b => b.WorkId <= 305).OrderBy(b => b.Period.Start).ToArray();
        int[] expected = [305, 303, 304, 302, 301];
        for (int i = 0; i < slots.Length; i++)
        {
            AssertBand(baseline, slots[i].WorkId, 1, Activity.Main, slots[i].Period);
            AssertBand(changed, expected[i], 1, Activity.Main, slots[i].Period);
        }
        foreach (var booking in plan.Bookings.Where(b => b.WorkId > 305))
        {
            var worker = booking.WorkId == 309 ? 2 : 1;
            AssertBand(baseline, booking.WorkId, worker, Activity.Main, booking.Period);
            AssertBand(changed, booking.WorkId, worker, Activity.Main, booking.Period);
        }
    }

    [Fact]
    public void V07_ReverseSchedulingSeparatesAgreedAndRequestedShortages()
    {
        var plan = Standard();
        var normal = Planner.Calculate(plan);
        var moved = Planner.Calculate(plan, MoveB());
        var requested = Planner.Calculate(plan, MoveB(), new RequestDate("A", Day(8)));
        Assert.Equal(new Margin(Day(8), 20, 24), normal.Works[101].Agreed);
        Assert.Equal(4m, normal.Works[101].Agreed!.Shortage);
        Assert.Equal(new Margin(Day(8), 24, 24), moved.Works[101].Agreed);
        Assert.Equal(moved.Works[101].Agreed, requested.Works[101].Agreed);
        Assert.Equal(0m, requested.Works[101].Agreed!.Shortage);
        Assert.Equal(new Margin(Day(5), 18, 24), requested.Works[101].Requested);
        Assert.Equal(6m, requested.Works[101].Requested!.Shortage);
        Assert.Equal(moved.Allocations, requested.Allocations);
        Assert.Equal(Day(9), requested.Projects["A"].Finish);
        Assert.Equal(Day(9), requested.Projects["B"].Finish);
    }

    [Fact]
    public void V08_UnqualifiedSubstituteCannotRecoverTheDeadline()
    {
        var plan = WithWorker(Urgent(), 4, w => w with { Skills = ["test"] });
        var result = Planner.Calculate(plan, Rush());
        Assert.Equal(Day(5), result.Projects["Y"].Finish);
        Assert.Equal(Day(8), result.Works[302].Start);
        Assert.Equal(Day(9), result.Projects["X"].Finish);
        var invalid = Planner.Calculate(plan, Rush(), new Reassign(302, 4, 6));
        Assert.False(invalid.Feasible);
        Assert.DoesNotContain(invalid.Allocations, a => a.WorkId == 302 && a.WorkerId == 4);
    }
}
