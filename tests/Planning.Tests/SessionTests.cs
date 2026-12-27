using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class SessionTests
{
    private static readonly DateTimeOffset At = Standard().Basis.AsOf;

    [Fact]
    public void D01_DuplicatePageRestartsAtZeroAndCountsEachActualOnce()
    {
        var first = new ActualEntry(1, 1, Day(2), 6);
        var second = new ActualEntry(2, 1, Day(2), 10);
        var offsets = new List<int>();
        Page<ActualEntry> Fetch(int offset)
        {
            offsets.Add(offset);
            return new(2, [offset == 0 || offsets.Count == 2 ? first : second]);
        }

        var rows = Pages.Read<ActualEntry, int>(Fetch, entry => entry.Id);
        Assert.Equal(new[] { 0, 1, 0, 1 }, offsets);
        Assert.Equal(2, rows.Length);
        Assert.Equal(16m, rows.Sum(entry => entry.Hours));
    }

    [Theory]
    [InlineData(2, 1)] // Duplicate
    [InlineData(3, 2)] // Total changed
    [InlineData(2, 0)] // Premature end
    public void D01_PersistentInconsistencyRejectsSync(int total, int secondId)
    {
        var session = new PlanSession();
        var baseline = session.Sync(Standard, At);
        var calls = 0;
        Page<int> Fetch(int offset)
        {
            calls++;
            return offset == 0 ? new(2, [1]) : new(total, secondId == 0 ? [] : [secondId]);
        }

        Assert.Throws<InvalidDataException>(() => session.Sync(() =>
        {
            Pages.Read<int, int>(Fetch, id => id);
            return Standard();
        }, At.AddHours(1)));
        Assert.Equal(4, calls);
        Assert.Same(baseline, Assert.Single(session.History).Result);
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(baseline));
    }

    [Fact]
    public void D02_FailureLeavesOnlyLastCompleteReadForReference()
    {
        var session = new PlanSession();
        Assert.Throws<IOException>(() => session.Sync(() => throw new IOException(), At));
        Assert.Null(session.LastSuccessAt);
        Assert.Null(session.Baseline);
        Assert.Empty(session.History);

        var first = session.Sync(Standard, At, "A", "B");
        var incomplete = Standard() with { Projects = [new("A", Day(12))] };
        Assert.Throws<InvalidDataException>(() =>
            session.Sync(() => incomplete, At.AddHours(1), "A", "B"));
        Assert.Equal(At, session.LastSuccessAt);
        Assert.Null(session.Baseline);
        var saved = Assert.Single(session.History);
        Assert.Equal(At, saved.SyncedAt);
        Assert.Same(first, saved.Result);
        Assert.Equal(Day(9), saved.Input.Projects.Single(p => p.Id == "A").Deadline);
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(first));
        Assert.Throws<InvalidOperationException>(() => session.Calculate("A02", MoveB()));
        var fresh = session.Sync(Standard, At.AddHours(2), "A", "B");
        Assert.Equal(first.Basis.Snapshot + 1, fresh.Basis.Snapshot);
        Assert.Same(fresh, session.CurrentForOutput(fresh));
    }

    [Fact]
    public void D04_ProjectFilterLeavesOtherProjectsInTheCalculation()
    {
        var session = new PlanSession();
        var plan = Standard();
        var baseline = session.Sync(() => plan, At);
        var visible = session.CurrentForOutput(baseline).Projects["A"];
        Assert.Equal(Day(10), visible.Finish);
        Assert.Equal(4m, baseline.Allocations.Where(a => a.WorkId == 201).Sum(a => a.Period.Hours));
        Assert.Equal(4m, baseline.Works[101].Agreed?.Shortage);
        Array.Clear(plan.Bookings);
        Assert.Equal(Day(10), session.Calculate("unchanged").Projects["A"].Finish);
    }

    [Fact]
    public void D05_ResyncArchivesOldCandidateUntilRecalculated()
    {
        var session = new PlanSession();
        session.Sync(Standard, At);
        var previous = session.Calculate("A02", MoveB());
        var baseline = session.Sync(Standard, At.AddHours(1));
        Assert.Same(previous, session.History[1].Result);
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(previous));
        var fresh = session.Calculate("A02", MoveB());
        Assert.Equal(baseline.Basis, fresh.Basis);
        Assert.NotEqual(previous.Basis.Snapshot, fresh.Basis.Snapshot);
        Assert.Equal(Day(9), session.CurrentForOutput(fresh).Projects["A"].Finish);
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(previous));
    }

    [Fact]
    public void V02_ConfirmationInvalidatesOldVersionsAndDraftDoesNotChangeBaseline()
    {
        var session = new PlanSession();
        var initial = Standard();
        initial = initial with
        {
            Works = initial.Works.Select(w => w.Id == 101
                ? w with { Estimate = w.Estimate with { Confirmation = null } } : w).ToArray()
        };
        var old = session.Sync(() => initial, At);
        var saved = session.Calculate("draft");
        Assert.Equal(18m, old.Works[101].Effort.Remaining);
        Assert.Equal(Day(9), old.Projects["A"].Finish);

        var updated = session.Revise(Standard() with { Basis = old.Basis }, Revision.Local);
        Assert.Equal(old.Basis with { Local = old.Basis.Local + 1 }, updated.Basis);
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(saved));
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(old));
        Assert.Throws<InvalidOperationException>(() => session.Revise(initial, Revision.Local));

        var draft = session.Calculate("draft", new SetRemaining(101, 14m));
        Assert.Equal(14m, draft.Works[101].Effort.Remaining);
        Assert.Equal(updated.Basis, draft.Basis);
        Assert.Same(updated, session.Baseline);
        Assert.Equal(24m, session.CurrentForOutput(updated).Works[101].Effort.Remaining);
        Assert.Equal(Day(10), updated.Projects["A"].Finish);
    }

    [Fact]
    public void V02_FailedCalculationNeverReactivatesPreviousOutput()
    {
        var fail = false;
        var session = new PlanSession((plan, changes) =>
            fail ? throw new ArithmeticException() : Planner.Calculate(plan, changes));
        var baseline = session.Sync(Standard, At);
        var saved = session.Calculate("draft");
        fail = true;
        Assert.Throws<ArithmeticException>(() => session.Calculate("draft", MoveB()));
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(saved));
        Assert.Same(baseline, session.CurrentForOutput(baseline));
        Assert.Throws<ArithmeticException>(() => session.Revise(Standard(), Revision.Settings));
        Assert.Null(session.Baseline);
        Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(baseline));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void V02_LateCompletionCannotReplaceNewerCandidateOrBasis(bool reviseBasis)
    {
        // Deterministically complete a second calculation before publishing the first.
        Action? interleave = null;
        var session = new PlanSession((plan, changes) =>
        {
            var run = interleave;
            interleave = null;
            run?.Invoke();
            return Planner.Calculate(plan, changes);
        });
        var baseline = session.Sync(Standard, At);
        var other = session.Calculate("other");
        interleave = () =>
        {
            if (reviseBasis) session.Revise(Standard(), Revision.Reservations);
            session.Calculate("draft", new SetRemaining(101, 14m));
        };
        Assert.Throws<InvalidOperationException>(() => session.Calculate("draft", MoveB()));
        var current = session.CurrentForOutput(session.History[^1].Result);
        Assert.Equal(14m, current.Works[101].Effort.Remaining);
        if (reviseBasis)
        {
            Assert.Equal(baseline.Basis.Reservations + 1, current.Basis.Reservations);
            Assert.Throws<InvalidOperationException>(() => session.CurrentForOutput(other));
        }
        else Assert.Same(other, session.CurrentForOutput(other));
    }
}
