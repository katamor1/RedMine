using Planning.Desktop;
using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class WorkforceTests
{
    [Theory]
    [InlineData("2027-02-05 08:10-10:00", "", "")]
    [InlineData("2027-02-06 09:00-12:00", "", "")]
    [InlineData("2027-02-05 08:00-10:00", "", "2027-02-05 09:00-11:00 承認済")]
    [InlineData("", "2027-02-05", "2027-02-05 16:00-17:00 未承認")]
    [InlineData("", "", "2027-02-06 09:00-10:00 未承認 2027-02-08")]
    [InlineData("", "", "2027-02-06 09:00-11:00 未承認\n2027-02-06 10:00-12:00 承認済")]
    public void InvalidCoverageCannotBeSaved(string regular, string leave, string extras)
    {
        var p = Standard();
        Assert.Throws<ArgumentException>(() => CapacityRules.Read(p, p.Workers[0], [("dev", "1")], "4", regular, leave, extras));
    }

    [Fact]
    public void OffersAreDetachedFromAPlanAndRoundTripInSampleFiles()
    {
        var ws = new Workspace();
        var input = ws.Plan;
        input.Workers[0] = input.Workers[0] with { Offers = [new Extra(1, [Slot(3, 16, 18)])] };
        ws.Revise(input);
        input.Workers[0].Offers![0].Hours[0] = Slot(3, 16, 19);
        var edited = ws.Plan;
        edited.Workers[0].Offers![0].Hours[0] = Slot(3, 16, 20);
        string path = Path.GetTempFileName();
        try
        {
            ws.Save(path);
            var loaded = Workspace.Load(path);
            Assert.Equal(Slot(3, 16, 18), loaded.Plan.Workers[0].Offers!.Single().Hours.Single());
            Assert.Equal(0m, loaded.Normal.ExtraHours);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ExistingRecommendationsStopWhenTheirHoursOrApprovalDisappear()
    {
        var ws = new Workspace();
        var input = ws.Plan;
        var offers = new[] { new Extra(1, [Slot(3, 16, 18)], true), new Extra(1, [Slot(5, 16, 18)], true) };
        input.Workers[0] = input.Workers[0] with { Offers = offers };
        ws.Revise(input);
        var choice = Assert.Single(Recommendations.Evaluate(ws.Plan).Candidates, c => c.ExtraHours == 4);
        ws.AddRecommendation("承認済み試算", choice.Result.Changes);
        Assert.True(ws.Selected.Result.Feasible);
        Assert.Empty(ws.Compare().Conditions);
        var path = Path.GetTempFileName();
        try
        {
            ws.Save(path);
            ws = Workspace.Load(path);
            Assert.True(ws.Selected.FromSearch);
            WorkforceFile.Save(ws, path);
            WorkforceFile.Load(ws, path);
            Assert.False(ws.Selected.Result.Feasible);
            Assert.Throws<InvalidOperationException>(() => ws.CreateReport());
            var pending = Assert.Single(Recommendations.Evaluate(ws.Plan).Candidates, c => c.ExtraHours == 4);
            Assert.True(pending.Conditional);
            ws.AddRecommendation("再検索", pending.Result.Changes);
            Assert.NotEmpty(ws.Compare().Conditions);
            var revised = ws.Plan;
            revised.Workers[0] = revised.Workers[0] with { Offers = [] };
            ws.Revise(revised);
            Assert.False(ws.Selected.Result.Feasible);
            Assert.Contains(ws.Selected.Result.Diagnostics, d => d.Code == "InvalidChange");
            Assert.Throws<InvalidOperationException>(() => ws.CreateReport());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ProfilesKeepShiftOverridesAcrossRefreshAndDoNotTransferSecretsOrApprovals()
    {
        var sync = new RemoteSync();
        var settings = RedmineFixture.Settings;
        async Task<Workspace> Read(ConnectionSettings source, int minutes)
        {
            Assert.True(await sync.RefreshAsync(source, "test-secret-key", default, new RedmineFixture(), RedmineFixture.At.AddMinutes(minutes)));
            return sync.Current!;
        }
        var ws = await Read(settings, 0);
        var input = ws.Plan;
        var worker = input.Workers[0];
        input.Workers[0] = worker with
        {
            Skills = ["8", "9"], Factors = new Dictionary<string, decimal> { ["9"] = 1.3m },
            ExtraLimit = 2, Offers = [new Extra(1, [Slot(5, 16, 18)], Approved: true)],
            Hours = worker.Hours.Where(p => p.Day != Day(5)).Append(Slot(5, 9, 12)).ToArray(),
            Unavailable = [Slot(4, 10, 11)]
        };
        ws.Revise(input);
        var path = Path.GetTempFileName();
        try
        {
            WorkforceFile.Save(ws, path);
            var json = File.ReadAllText(path);
            foreach (string item in new[] { "test-secret-key", settings.Address, "引当", "清水", "private-comment" })
                Assert.DoesNotContain(item, json);
            var refreshed = await Read(settings, 16);
            var current = refreshed.Plan.Workers[0];
            Assert.Equal(1.3m, current.Factors!["9"]);
            Assert.True(current.Offers!.Single().Approved);
            Assert.Equal(new TimeSpan(9, 30, 0), current.Hours.First().Start.TimeOfDay);
            Assert.Single(current.Hours.Where(p => p.Day == Day(5)).ToArray());
            Assert.Equal(Slot(4, 10, 11), current.Unavailable!.Single());
            var other = await Read(settings with { Address = "https://different.invalid" }, 17);
            Assert.Null(other.Plan.Workers[0].Offers);
            Assert.Throws<InvalidDataException>(() => WorkforceFile.Load(other, path));
            var back = await Read(settings, 18);
            WorkforceFile.Load(back, path);
            Assert.False(back.Plan.Workers[0].Offers!.Single().Approved);
            Assert.Contains("9", back.Plan.Workers[0].Skills);
            Assert.Equal(0m, back.Normal.ExtraHours);
        }
        finally { File.Delete(path); }
    }
}
