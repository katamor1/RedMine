using System.Text.Json;
using Planning.Desktop;
using Xunit;
using static Planning.Desktop.RedmineFixture;

namespace Planning.Tests;

public class TrialTests
{
    private const string TestKey = "synthetic-trial-key";
    private static DateOnly Day(int day) => new(2027, 2, day);
    private static TrialProject Baseline => new(12, Day(5), Day(9), Day(5), 24m, 8m,
        [new(101, null), new(102, null)], Manual: Day(8));

    // Sunday 15:30 UTC is Monday 00:30 JST. Reverse ticket order to test ID matching.
    private static TrialProject Finished => new(12, Day(8), Day(8), Day(5), 26.5m, 26.5m,
        [new(102, new DateTimeOffset(2027, 2, 7, 15, 30, 0, TimeSpan.Zero)), new(101, At.AddDays(2))]);

    private static TrialRun Before => new(1, new string('A', 64), At, [Baseline]);
    private static TrialRun After => Before with { AsOf = At.AddDays(7), Projects = [Finished] };

    [Fact]
    public void ThreeProjectTrialMatchesTwoAndExcludesOpenWithoutOverwritingOriginal()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".trial.json");
        var baseline = Trial.Capture(TrialFixture.Load(false));
        var actuals = Trial.Capture(TrialFixture.Load(true));
        try
        {
            Trial.Save(baseline, file);
            Assert.Throws<IOException>(() => Trial.Save(actuals, file));
            var rows = Trial.Compare(Trial.Load(file), actuals);
            Assert.Equal(3, rows.Length);
            Assert.Equal(3, rows[0].Error);
            Assert.Equal(2, rows[0].HoursError);
            Assert.True(rows[0].Missed);
            Assert.Equal(0, rows[1].Error);
            Assert.Equal(-1, rows[1].HoursError);
            Assert.Null(rows[2].Error);
            Assert.Equal(1.5m, Trial.MeanAbsolute(rows.Select(r => r.Error)));
            Assert.Null(Trial.MeanAbsolute([null]));
            var json = File.ReadAllText(file);
            Assert.DoesNotContain("example.invalid", json);
            Assert.DoesNotContain("架空", json);
            File.WriteAllText(file, "{}");
            Assert.Throws<InvalidDataException>(() => Trial.Load(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void LastClosureUsesJapanCalendarAndOriginalPredictions()
    {
        var row = Assert.Single(Trial.Compare(Before, After));
        Assert.Equal(Day(8), row.Actual);
        Assert.Equal(3, row.Error);
        Assert.Equal(-1, row.RegisteredError);
        Assert.Equal(0, row.ManualError);
        Assert.True(row.Missed);
        Assert.False(row.DeadlineChanged);
        Assert.Equal(26.5m, row.Hours);
        Assert.Equal(2.5m, row.HoursError);
    }

    [Fact]
    public void AlreadyFinishedPhaseCanRemainInAnEarlyCompletion()
    {
        var phase = new TrialTicket(101, At.AddDays(-1));
        var before = Before with { Projects = [Baseline with { Tickets = [phase, new(102, null)] }] };
        var after = After with { Projects = [Finished with { Tickets = [phase, new(102, At.AddHours(2))] }] };
        var row = Assert.Single(Trial.Compare(before, after));
        Assert.Equal(Day(3), row.Actual);
        Assert.Equal(-2, row.Error);
        Assert.False(row.Missed);
    }

    [Fact]
    public void CorrectedHoursAndMovedDeadlineDoNotEraseTheCompletionDate()
    {
        var after = After with { Projects = [Finished with { ForecastHours = 7m, ActualHours = 7m, Deadline = Day(10) }] };
        var row = Assert.Single(Trial.Compare(Before, after));
        Assert.True(row.DeadlineChanged);
        Assert.Equal(Day(8), row.Actual);
        Assert.Null(row.Hours);
        Assert.Null(row.HoursError);
    }

    [Fact]
    public void MissingProjectOpenTicketAndChangedScopeStayUnscored()
    {
        var closed = Finished.Tickets[0];
        TrialProject[] cases =
        [
            Finished with { Id = 13 },
            Finished with { Tickets = [closed, new(101, null)] },
            Finished with { Tickets = [closed] },
            Finished with { Tickets = [closed, new(103, At.AddDays(1))] },
            Finished with { Tickets = [.. Finished.Tickets, new(103, At.AddDays(1))] }
        ];
        foreach (var project in cases)
        {
            var row = Assert.Single(Trial.Compare(Before, After with { Projects = [project] }));
            Assert.Equal(12, row.Baseline.Id);
            Assert.Null(row.Actual);
            Assert.Null(row.Error);
            Assert.Null(row.Missed);
        }
    }

    [Fact]
    public void CompletedAndBackdatedProjectsAreNotProspectiveForecasts()
    {
        var past = Baseline with { Tickets = [new(101, At.AddDays(-2)), new(102, At.AddDays(-1))] };
        var completed = Before with { Projects = [past] };
        Assert.Null(Assert.Single(Trial.Compare(completed, After with { Projects = [past] })).Actual);
        var backdated = Finished with { Tickets = [past.Tickets[0], Finished.Tickets[0]] };
        Assert.Null(Assert.Single(Trial.Compare(Before, After with { Projects = [backdated] })).Actual);
    }

    [Fact]
    public void ComparisonAndCsvRequireSameSourceAndStrictlyLaterObservation()
    {
        TrialRun[] invalid =
        [
            After with { Source = new string('B', 64) },
            Before,
            Before with { AsOf = At.AddMinutes(-1) }
        ];
        foreach (var after in invalid)
        {
            Assert.Throws<InvalidDataException>(() => Trial.Compare(Before, after));
            Assert.Throws<InvalidDataException>(() => Trial.Csv(Before, after));
        }
    }

    [Fact]
    public void CsvIncludesOriginalForecastAndSubsequentResult()
    {
        var lines = Trial.Csv(Before, After).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("登録期日,現行手順予測,通常予測,完了実績", lines[0]);
        Assert.Contains("2027-02-09,2027-02-08,2027-02-05,2027-02-08,-1,0,3,3,有", lines[1]);
        Assert.EndsWith(",8,24,26.5,2.5", lines[1]);
    }

    [Fact]
    public async Task CaptureKeepsOnlyForecastAndComparisonData()
    {
        var sync = new RemoteSync();
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(), At));
        var workspace = sync.Current!;
        var run = Trial.Capture(workspace);
        Assert.Equal(1, run.Version);
        Assert.Equal(At, run.AsOf);
        Assert.Matches("^[A-Fa-f0-9]{64}$", run.Source);
        var project = Assert.Single(run.Projects);
        Assert.Equal(12, project.Id);
        Assert.Equal(workspace.Normal.Projects["12"].Finish, project.Forecast);
        Assert.Equal(Day(5), project.Registered);
        Assert.Equal(Day(5), project.Deadline);
        Assert.Equal(24m, project.ForecastHours);
        Assert.Equal(8m, project.ActualHours);
        Assert.Equal(new[] { 101, 102 }, project.Tickets.Select(t => t.Id).Order());
        Assert.All(project.Tickets, t => Assert.Null(t.Closed));
        var json = JsonSerializer.Serialize(run);
        Assert.DoesNotContain(TestKey, json);
        Assert.DoesNotContain("example.invalid", json);
        Assert.DoesNotContain("private-", json);
    }

    [Fact]
    public async Task CaptureRejectsSampleInfeasibleAndStaleWorkspace()
    {
        Assert.Throws<InvalidOperationException>(() => Trial.Capture(new Workspace()));
        var sync = new RemoteSync();
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(), At));
        var previous = sync.Current!;
        Assert.False(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(denyTime: true), At));
        Assert.Throws<InvalidOperationException>(() => Trial.Capture(previous));
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(owner: 2), At));
        Assert.False(sync.Current!.Normal.Feasible);
        Assert.Throws<InvalidOperationException>(() => Trial.Capture(sync.Current));
    }
}
