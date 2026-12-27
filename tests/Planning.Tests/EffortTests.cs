using Xunit;

namespace Planning.Tests;

public class EffortTests
{
    private const int A = 1, B = 2;
    private static DateOnly Feb(int day) => new(2027, 2, day);
    private static Estimate Implementation => new(36, 30, 50, Started: true,
        Entries: [new(1, A, Feb(2), 16)], Confirmation: new(24, A, Feb(2)), Initial: 36);

    [Fact]
    public void E01_OnlyTheCandidateUsesStandardTimesFactor()
    {
        var work = new Estimate(36, 30);
        Assert.Equal(36m, Effort.Resolve(work, A).Remaining);
        Assert.Equal(27m, Effort.Candidate(work, 0.9m));
        Assert.Equal(25m, Effort.Candidate(work, 0.9m, quoted: 25));
        Assert.Null(Effort.Candidate(work, null));
        Assert.Null(Effort.Candidate(work, 0));
    }

    [Fact]
    public void E02_MissingStandardRequiresACandidateQuote()
    {
        var work = new Estimate(36);
        Assert.Equal(36m, Effort.Resolve(work, A).Remaining);
        Assert.Null(Effort.Candidate(work, 0.9m));
        Assert.Equal(27m, Effort.Candidate(work, null, quoted: 27));
    }

    [Fact]
    public void E03_OnlyWorkProgressCanEstimateTheRemainingTime()
    {
        var work = Implementation with { Confirmation = null };
        var result = Effort.Resolve(work, A);
        Assert.Equal(18m, result.Remaining);
        Assert.Equal(34m, result.Total);
        Assert.Contains("暫定", result.Source);
        Assert.Null(Effort.Resolve(work with { Meaning = ProgressMeaning.Milestone }, A).Remaining);
        Assert.Null(Effort.Resolve(work with { Meaning = ProgressMeaning.Unknown }, A).Remaining);
    }

    [Fact]
    public void E04_ConfirmationTakesPrecedenceAndKeepsSeparateBaselines()
    {
        var work = Implementation with { ProgressAlertHours = 6 };
        var result = Effort.Resolve(work, A);
        Assert.Equal(24m, result.Remaining);
        Assert.Equal(40m, result.Total);
        Assert.Equal(4m, result.Difference(work.Planned));
        Assert.Equal(10m, result.Difference(work.Standard));
        Assert.Null(result.Difference(work.Initial, sameScope: false));
        Assert.NotNull(result.Warning);
    }

    private static Estimate Synced(decimal latestHours) => new(18,
        Entries: [new(1, A, Feb(2), 10), new(2, A, Feb(1), 2), new(3, A, Feb(3), latestHours)],
        Confirmation: new(8, A, Feb(2), Snapshot: [new(1, A, Feb(2), 10)]));

    [Fact]
    public void E05_LateEntriesOnlyReduceTheRemainderForWorkAfterTheCutoff()
    {
        var work = Synced(3);
        var result = Effort.Resolve(work, A);
        Assert.Equal(15m, result.Actual);
        Assert.Equal(5m, result.Remaining);
        Assert.Equal(20m, result.Total);
        Assert.Equal(result, Effort.Resolve(work, A));
        var reordered = work with { Entries = work.Entries!.Reverse().Append(work.Entries![0]).ToArray() };
        Assert.Equal(result, Effort.Resolve(reordered, A));
    }

    [Fact]
    public void E06_CorrectionsReplaceOldHoursAndDeletionsReleaseThem()
    {
        var corrected = Synced(1);
        var result = Effort.Resolve(corrected, A);
        Assert.Equal(13m, result.Actual);
        Assert.Equal(7m, result.Remaining);
        Assert.Equal(20m, result.Total);
        var deleted = corrected with { Entries = corrected.Entries!.Take(2).ToArray() };
        Assert.Equal(8m, Effort.Resolve(deleted, A).Remaining);
        var moved = corrected with { Entries = [new(1, A, Feb(3), 10)] };
        Assert.Contains("確認前後", Effort.Resolve(moved, A).Source);
    }

    [Fact]
    public void E07_IntradayConfirmationRequiresAnExplicitSplit()
    {
        var noon = new DateTimeOffset(2027, 2, 3, 12, 0, 0, TimeSpan.FromHours(9));
        var confirmation = new Confirmation(8, A, Feb(3), At: noon);
        var work = new Estimate(20, Progress: 50, Entries: [new(7, A, Feb(3), 2)], Confirmation: confirmation);
        Assert.Null(Effort.Resolve(work, A).Remaining);
        Assert.Equal(noon, work.Confirmation!.At);
        var clarified = confirmation with { AfterById = new Dictionary<int, decimal> { [7] = 1.5m } };
        Assert.Equal(6.5m, Effort.Resolve(work with { Confirmation = clarified }, A).Remaining);
    }

    [Fact]
    public void E08_OnlyCompletionCanReleaseAnExhaustedTask()
    {
        var inconsistent = new Estimate(20, Progress: 100);
        Assert.Null(Effort.Resolve(inconsistent, A).Remaining);
        Assert.Null(Effort.Resolve(Synced(8), A).Remaining);
        var result = Effort.Resolve(inconsistent with { Confirmation = new(2, A, Feb(3)) }, A);
        Assert.Equal(2m, result.Remaining);
        Assert.NotNull(result.Warning);
        Assert.Equal(0m, Effort.Resolve(inconsistent with { Completed = true }, A).Remaining);
    }

    [Fact]
    public void E09_ReopeningInvalidatesTheOldConfirmationAndProgress()
    {
        var reopened = Implementation with { Revision = 1 };
        var result = Effort.Resolve(reopened, A);
        Assert.Null(result.Remaining);
        Assert.Null(result.Total);
        Assert.Equal(16m, result.Actual);
        Assert.Null(Effort.Resolve(reopened with { Confirmation = null }, A).Remaining);
        var updated = reopened with { Confirmation = new(3, A, Feb(3), Revision: 1) };
        Assert.Equal(3m, Effort.Resolve(updated, A).Remaining);
    }

    [Fact]
    public void E11_CoefficientChangesDoNotRewriteTheCurrentPlan()
    {
        var work = Implementation with { Confirmation = null };
        var candidate = new Estimate(work.Planned, work.Standard);
        Assert.Equal(36m, Effort.Candidate(candidate, 1.2m));
        var before = Effort.Resolve(work, A);
        Assert.Equal(39m, Effort.Candidate(candidate, 1.3m));
        Assert.Equal(before, Effort.Resolve(work, A));
        Assert.Equal(36m, work.Planned);
        Assert.Equal(18m, before.Remaining);
    }

    [Fact]
    public void V01_ExhaustionDoesNotFallBackToProgressOrZero()
    {
        var work = Implementation with
        {
            Entries = [new(1, A, Feb(2), 16), new(2, A, Feb(3), 6), new(3, A, Feb(4), 2), new(4, A, Feb(5), 1)],
            Confirmation = new(8, A, Feb(2))
        };
        var exhausted = Effort.Resolve(work, A);
        Assert.Null(exhausted.Remaining);
        Assert.Null(exhausted.Total);
        Assert.Equal(25m, exhausted.Actual);
        var fresh = new Confirmation(3, A, Feb(5), At: new(2027, 2, 5, 10, 0, 0, TimeSpan.FromHours(9)),
            Snapshot: work.Entries);
        Assert.Equal(3m, Effort.Resolve(work with { Confirmation = fresh }, A).Remaining);
        Assert.Null(Effort.Resolve(new Estimate(36, Started: true), A).Remaining);
        Assert.Null(Effort.Resolve(new Estimate(36, Meaning: ProgressMeaning.Missing), A).Remaining);
        Assert.Null(Effort.Resolve(new Estimate(36), 0).Remaining);
    }

    [Fact]
    public void V03_TheRegisteredPlanMustBeConfirmedForTheNewOwner()
    {
        var original = new Estimate(36, 30, Initial: 36, PlannedFor: A);
        var changed = original.Reassign(B, 36, confirmed: false);
        Assert.Null(Effort.Resolve(original, B).Remaining);
        Assert.Null(Effort.Resolve(changed, B).Remaining);
        var revised = changed.Reassign(B, 27, confirmed: true);
        Assert.Equal(27m, Effort.Resolve(revised, B).Remaining);
        Assert.Equal(30m, revised.Standard);
        Assert.Equal(36m, revised.Initial);
        Assert.Equal(36m, Effort.Resolve(original.Reassign(B, 36, confirmed: true), B).Remaining);
        Assert.Null(Effort.Resolve(Implementation.Reassign(B, 27, confirmed: true), B).Remaining);
        Assert.Null(Effort.Candidate(Implementation, 0.9m));
        Assert.Equal(18m, Effort.TransferReference(24, 1.2m, 0.9m, sameScope: true));
        Assert.Null(Effort.TransferReference(24, 1.2m, 0.9m, sameScope: false));
    }

    [Fact]
    public void V04_IndependentSupportTicketsMoveFromRemainingToActualExactlyOnce()
    {
        var changed = Implementation.Reassign(B, 27, confirmed: true);
        var work = changed with
        {
            Confirmation = new(18, B, Feb(2), changed.Revision),
            Support = [new(11, A, 1), new(12, A, 2), new(12, B, 2), new(13, B, 3)]
        };
        var before = Effort.Resolve(work, B);
        Assert.Equal(8m, before.Support);
        Assert.Equal(42m, before.Total);
        var explained = work with
        {
            Entries = [.. work.Entries!, new(2, A, Feb(3), 1, 11), new(3, A, Feb(3), 2, 12),
                new(4, B, Feb(3), 2, 12), new(4, B, Feb(3), 2, 12)],
            Support = [new(11, A, 1, true), new(12, A, 2, true), new(12, B, 2, true), new(13, B, 3)]
        };
        var afterMeeting = Effort.Resolve(explained, B);
        Assert.Equal(21m, afterMeeting.Actual);
        Assert.Equal(18m, afterMeeting.Remaining);
        Assert.Equal(3m, afterMeeting.Support);
        Assert.Equal(42m, afterMeeting.Total);
        var trained = explained with { Entries = [.. explained.Entries!, new(5, B, Feb(3), 3, 13)] };
        Assert.Null(Effort.Resolve(trained, B).Total);
        var completed = trained.Support!.Select(t => t with { Completed = true }).ToArray();
        var afterTraining = Effort.Resolve(trained with { Support = completed }, B);
        Assert.Equal(24m, afterTraining.Actual);
        Assert.Equal(18m, afterTraining.Remaining);
        Assert.Equal(0m, afterTraining.Support);
        Assert.Equal(42m, afterTraining.Total);
    }

    [Fact]
    public void C04_ParentPlansDoNotDuplicateLeafPlansOrDirectHours()
    {
        var parent = new Estimate(12, Entries: [new(1, A, Feb(2), 1)]);
        var totals = Effort.AggregateParent(parent, new Estimate(5), new Estimate(7));
        Assert.Equal(12m, totals.Planned);
        Assert.Equal(1m, totals.Actual);
        Assert.True(totals.CheckParentWork);
    }
}
