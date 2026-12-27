using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public class RedmineMapperTests
{
    private static DateOnly Day(int day) => new(2027, 2, day);
    private static readonly DateTimeOffset AsOf = new(2027, 2, 3, 9, 0, 0, TimeSpan.FromHours(9));
    private static Worker Member(int id) => new(id,
        Enumerable.Range(1, 19).Select(day => Period.On(Day(day), 9, 15)).ToArray(), []);
    private static ImportOptions Options() => new(AsOf, [Member(7), Member(8)],
        CancelledStatuses: [4], StartedStatuses: [2], Days: 16);
    private static RemoteIssue Issue(int id) =>
        new(id, 10, "件名", 1, 31, 7, "氏名", Start: Day(1), Due: Day(9), Planned: 1, Progress: 0);
    private static RedmineData Data(params RemoteIssue[] issues) => new([new(10, "案件", "example")],
        [new(1, "未着手", false), new(2, "着手済", false), new(3, "終了", true), new(4, "取消", true)],
        issues, [], [], []);

    [Fact]
    public void E03_AdjustedPlanAndManualRatioUseTheLatestUniqueActualsWithoutSubtractingThemAgain()
    {
        var issue = Issue(101) with
        {
            Planned = 36,
            Progress = 50,
            Fields = new Dictionary<int, string> { [6] = " 30.5 ", [7] = " 実装 " }
        };
        var oldOwner = new RemoteEntry(1, 10, 101, 9, Day(1), 7);
        var data = Data(issue) with
        {
            Entries = [oldOwner, new(2, 10, 101, 7, Day(2), 9), oldOwner, new(3, 10, null, 7, Day(2), 2)]
        };
        var options = Options() with
        {
            StandardFieldId = 6,
            SkillFieldId = 7,
            Workers = [Member(7) with { Factors = new Dictionary<string, decimal> { ["実装"] = 1.2m } }, Member(8)]
        };
        var mapped = RedmineMapper.Map(data, options);
        Assert.Empty(mapped.Warnings);
        Assert.Equal(new Basis(1, 1, 1, 1, AsOf), mapped.Plan.Basis);
        Assert.Equal(16, mapped.Plan.Days);
        Assert.Equal(18m, mapped.ActualByProject[10]);
        var work = Assert.Single(mapped.Plan.Works);
        Assert.Equal("10", work.ProjectId);
        Assert.Equal("実装", work.Skill);
        Assert.DoesNotContain("実装", mapped.Plan.Workers.Single(w => w.Id == 8).Skills);
        Assert.Equal(36m, work.Estimate.Initial);
        Assert.Equal(30.5m, work.Estimate.Standard);
        var result = Planner.Calculate(mapped.Plan);
        var effort = result.Works[101].Effort;
        Assert.Equal(16m, effort.Actual);
        Assert.Equal(18m, effort.Remaining);
        Assert.Equal(34m, effort.Total);
        Assert.Equal(Day(5), result.Projects["10"].Finish);
        Assert.All(result.Allocations, a => Assert.Equal(7, a.WorkerId));
    }

    [Fact]
    public void D01_ConflictingEntryIdsRejectTheBatchAndCorrectionsReplaceThePreviousHours()
    {
        var original = new RemoteEntry(1, 10, 101, 7, Day(1), 3);
        var corrected = original with { Hours = 1 };
        var data = Data(Issue(101) with { Progress = 50 });
        Assert.Throws<InvalidDataException>(() =>
            RedmineMapper.Map(data with { Entries = [original, corrected] }, Options()));
        Assert.Equal(3m, RedmineMapper.Map(data with { Entries = [original] }, Options()).ActualByProject[10]);
        var revised = RedmineMapper.Map(data with { Entries = [corrected] }, Options());
        Assert.Equal(1m, revised.ActualByProject[10]);
        Assert.Equal(1m, Planner.Calculate(revised.Plan).Works[101].Effort.Actual);
    }

    [Fact]
    public void V03_ReimportWithoutConfirmationDoesNotAuthorizeAChangedOwner()
    {
        var session = new PlanSession();
        var issue = Issue(101) with { Planned = 36 };
        var baseline = session.Sync(() => RedmineMapper.Map(Data(issue), Options()).Plan, AsOf);
        Assert.Equal(36m, baseline.Works[101].Effort.Remaining);
        var revised = session.Sync(() => RedmineMapper.Map(Data(issue with { WorkerId = 8 }), Options()).Plan, AsOf);
        Assert.Null(revised.Works[101].Effort.Remaining);
        Assert.Equal(36m, revised.Works[101].Work.Estimate.Initial);
        Assert.Equal(State.Review, revised.Works[101].State);
    }

    [Fact]
    public void C04_NestedParentHoursAreNotScheduledAndParentWorkIsCountedOnce()
    {
        var parent = new RemoteEntry(1, 10, 100, 7, Day(1), 1);
        var data = Data(Issue(100) with { Planned = 12 },
            Issue(101) with { ParentId = 100, Planned = 5 }, Issue(102) with { ParentId = 100, Planned = 7 },
            Issue(103) with { ParentId = 102, Planned = 7 }) with
        {
            Entries = [parent, parent, new(2, 10, null, 7, Day(1), 2)]
        };
        var mapped = RedmineMapper.Map(data, Options());
        Assert.Equal(new[] { 101, 103 }, mapped.Plan.Works.Select(w => w.Id));
        Assert.Equal(12m, mapped.Plan.Works.Sum(w => w.Estimate.Planned));
        Assert.Equal(3m, mapped.ActualByProject[10]);
        Assert.All(mapped.Plan.Works, work => Assert.Empty(work.Estimate.Entries!));
        Assert.Contains(mapped.Warnings, w => w.WorkId == 100 && w.Code == "ParentWork");
        Assert.Equal(12m, Planner.Calculate(mapped.Plan).Allocations.Sum(a => a.Period.Hours));
    }

    [Fact]
    public void ParentRelationsRespectEveryMandatoryChildWithoutCreatingExtraWork()
    {
        var data = Data(Issue(50), Issue(100), Issue(101) with { ParentId = 100 },
            Issue(102) with { ParentId = 100, WorkerId = 8 }, Issue(103) with { ParentId = 100 }, Issue(200)) with
        {
            Relations = [new(1, 50, 100, "precedes"), new(2, 200, 100, "follows"), new(3, 101, 102, "precedes")]
        };
        var mapped = RedmineMapper.Map(data, Options());
        Assert.Empty(mapped.Warnings);
        Assert.Equal(new[] { 101, 103 }, mapped.Plan.Links.Where(l => l.Before == 50).Select(l => l.After));
        Assert.Equal(new[] { 101, 102, 103 }, mapped.Plan.Links.Where(l => l.After == 200).Select(l => l.Before));
        var result = Planner.Calculate(mapped.Plan);
        Assert.DoesNotContain(100, result.Works.Keys);
        Assert.Equal(Day(4), result.Works[101].Start);
        Assert.Equal(Day(5), result.Works[102].Finish);
        Assert.Equal(Day(8), result.Works[200].Start);
    }

    [Fact]
    public void C02_ClosedPredecessorUsesLocalCompletionNotRegisteredDueOrLastUpdate()
    {
        var closed = Issue(101) with
        {
            StatusId = 3,
            Planned = null,
            WorkerId = null,
            Start = null,
            ClosedOn = new DateTimeOffset(2027, 2, 4, 16, 0, 0, TimeSpan.Zero),
            UpdatedOn = AsOf.AddDays(5)
        };
        var data = Data(closed, Issue(102)) with
        {
            Relations = [new(1, 101, 102, "precedes", 1), new(2, 102, 101, "follows", 1),
                new(1, 101, 102, "precedes", 1), new(3, 102, 101, "relates")]
        };
        var mapped = RedmineMapper.Map(data, Options() with { AsOf = AsOf.AddDays(5), Holidays = [Day(8)] });
        Assert.Empty(mapped.Warnings);
        Assert.Equal(new Link(101, 102, 1), Assert.Single(mapped.Plan.Links));
        var result = Planner.Calculate(mapped.Plan);
        Assert.Equal(Day(5), result.Works[101].Finish);
        Assert.Equal(Day(10), result.Works[102].Start);
        Assert.DoesNotContain(result.Allocations, a => a.WorkId == 101);
    }

    [Fact]
    public void C03_ExternalCancelledUndatedAndCyclicPredecessorsLeaveIndependentWorkAvailable()
    {
        var data = Data(Issue(100) with { StatusId = 4, ClosedOn = AsOf }, Issue(101), Issue(102),
            Issue(103), Issue(104), Issue(105) with { StatusId = 3, UpdatedOn = AsOf }, Issue(106),
            Issue(201) with { ProjectId = 20, WorkerId = 8 }) with
        {
            Projects = [new(10, "案件", "example"), new(20, "別件", "other")],
            Relations = [new(1, 100, 101, "precedes"), new(2, 102, 999, "follows"),
                new(3, 103, 104, "precedes"), new(4, 104, 103, "precedes"), new(5, 105, 106, "precedes")],
            Entries = [new(1, 10, 100, 7, Day(1), 2)]
        };
        var mapped = RedmineMapper.Map(data, Options());
        Assert.Equal(2m, mapped.ActualByProject[10]);
        Assert.Contains(mapped.Warnings, w => w.WorkId == 102 && w.RelatedId == 999);
        var result = Planner.Calculate(mapped.Plan);
        Assert.DoesNotContain(100, result.Works.Keys);
        Assert.Contains(result.Diagnostics, d => d.Code == "Cycle");
        foreach (int id in Enumerable.Range(101, 6)) Assert.Equal(State.Review, result.Works[id].State);
        Assert.Null(result.Projects["10"].Finish);
        Assert.Equal(Day(3), result.Projects["20"].Finish);
    }

    [Fact]
    public void BlocksRestrictsFinishOnlyAndDoesNotReleaseAChainBeforeTheAdjustedFinish()
    {
        var data = Data(Issue(101) with { Start = Day(5) }, Issue(102) with { WorkerId = 8 }, Issue(103)) with
        {
            Relations = [new(1, 101, 102, "blocks"), new(2, 102, 103, "precedes")]
        };
        var mapped = RedmineMapper.Map(data, Options());
        var result = Planner.Calculate(mapped.Plan);
        Assert.Equal(Day(3), result.Works[102].Start);
        Assert.Equal(Day(5), result.Works[102].Finish);
        Assert.Equal(State.Review, result.Works[103].State);
        Assert.Contains(mapped.Warnings, w => w.WorkId == 103 && w.RelatedId == 102);
    }

    [Fact]
    public void ManualDeadlineOverridesSelectedVersionAndNoDeadlineAllowsForecastWithoutLateness()
    {
        var issue = Issue(101) with { Due = Day(2) };
        var data = Data(issue) with { Versions = [new(99, 10, Day(2))] };
        var options = Options();
        var version = RedmineMapper.Map(data, options);
        Assert.Empty(version.Warnings);
        Assert.Equal(1, Planner.Calculate(version.Plan).Projects["10"].LateDays);
        var manual = RedmineMapper.Map(data, options with { Deadlines = new Dictionary<int, DateOnly> { [10] = Day(4) } });
        Assert.Equal(0, Planner.Calculate(manual.Plan).Projects["10"].LateDays);
        var unspecified = RedmineMapper.Map(Data(issue), options);
        Assert.Empty(unspecified.Warnings);
        var result = Planner.Calculate(unspecified.Plan).Projects["10"];
        Assert.Equal(Day(3), result.Finish);
        Assert.Null(result.LateDays);
    }

    [Fact]
    public void MissingEffortCanBeConfirmedButMissingAssignmentStatusStartOrHoursStillHoldPlacement()
    {
        var data = Data(Issue(101) with { Progress = null }, Issue(102) with { Progress = 100 },
            Issue(103) with { StatusId = 2 }, Issue(104) with { Planned = null },
            Issue(105) with { Start = null }, Issue(106) with { WorkerId = 99 },
            Issue(107) with { WorkerId = 8 }, Issue(108) with { StatusId = 99 }, Issue(109) with { WorkerId = null });
        var mapped = RedmineMapper.Map(data, Options() with { Workers = [Member(7), Member(8) with { Complete = false }] });
        var result = Planner.Calculate(mapped.Plan);
        Assert.All(result.Works.Values, w => Assert.Equal(State.Review, w.State));
        Assert.Equal(ProgressMeaning.Missing, result.Works[101].Work.Estimate.Meaning);
        Assert.True(result.Works[103].Work.Estimate.IsStarted);
        Assert.Null(result.Works[104].Work.Estimate.Planned);
        Assert.DoesNotContain(mapped.Plan.Workers, w => w.Id == 99);
        Assert.DoesNotContain(mapped.Warnings, w => w.WorkId is >= 101 and <= 104);
        var confirmed = Planner.Calculate(mapped.Plan, Enumerable.Range(101, 9).Select(i => new SetRemaining(i, 1)).ToArray());
        foreach (int id in Enumerable.Range(101, 4)) Assert.Equal(State.Scheduled, confirmed.Works[id].State);
        foreach (int id in Enumerable.Range(105, 5)) Assert.Equal(State.Review, confirmed.Works[id].State);
    }

    [Fact]
    public void InvalidCustomFieldsAndOrphanEntriesCannotSupplySkillsOrLeakTextIntoWarnings()
    {
        var issue = Issue(101) with
        {
            Fields = new Dictionary<int, string> { [6] = "3,0", [7] = "[\"private\",\"value\"]" }
        };
        var data = Data(issue) with { Entries = [new(1, 10, 999, 9, Day(2), 3)] };
        var mapped = RedmineMapper.Map(data, Options() with { StandardFieldId = 6, SkillFieldId = 7 });
        Assert.Null(Assert.Single(mapped.Plan.Works).Estimate.Standard);
        Assert.Equal(3m, mapped.ActualByProject[10]);
        Assert.Contains(mapped.Warnings, d => d.Code == "EntryIssue");
        Assert.Contains(mapped.Warnings, d => d.Code == "InvalidStandard");
        Assert.Contains(mapped.Warnings, d => d.Code == "MissingSkill");
        Assert.All(mapped.Warnings, d =>
        {
            Assert.DoesNotContain("private", d.Message);
            Assert.DoesNotContain(issue.Subject, d.Message);
            Assert.DoesNotContain(issue.WorkerName!, d.Message);
        });
        Assert.Equal(State.Review, Planner.Calculate(mapped.Plan).Works[101].State);
    }
}
