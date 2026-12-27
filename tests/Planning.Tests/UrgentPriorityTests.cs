using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Planning.Desktop;
using Planning.Redmine;
using Xunit;
using static Planning.Desktop.RedmineFixture;

namespace Planning.Tests;

public sealed class UrgentPriorityTests
{
    [Fact]
    public void OptionalPrioritySurvivesProfileRoundTripWithoutChangingOldProfiles()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".connection.json");
        try
        {
            Settings.SaveProfile(path);
            Assert.DoesNotContain("UrgentPriority", File.ReadAllText(path));
            var old = ConnectionSettings.LoadProfile(path);
            Assert.Null(old.Parse(At).Options.UrgentPriorityId);

            (Settings with { UrgentPriority = "7" }).SaveProfile(path);
            var loaded = ConnectionSettings.LoadProfile(path);
            Assert.False(loaded.Confirmed);
            Assert.Equal("7", loaded.UrgentPriority);
            Assert.Equal(7, loaded.Parse(At).Options.UrgentPriorityId);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1,2")]
    [InlineData("1.5")]
    [InlineData("urgent")]
    public void RequiresOnePositiveIdWhenSpecified(string input)
    {
        var settings = Settings with { UrgentPriority = input };
        var ex = Assert.Throws<ArgumentException>(() => settings.Parse(At));
        Assert.Contains("優先度ID", ex.Message);
    }

    [Fact]
    public void BothAbsentAndUnmatchedPrioritiesStayOrdinary()
    {
        var options = Settings.Parse(At).Options;
        var data = new RedmineData([new(12, "保守", "support")], [new(4, "新規", false)],
            [new(101, 12, "障害", 4, 2, PriorityId: 7), new(102, 12, "調査", 4, 2, PriorityId: 8),
             new(103, 12, "追加", 4, 2)], [], [], []);
        var ordinary = RedmineMapper.Map(data, options).Plan;
        Assert.All(ordinary.Works, work => Assert.False(work.Urgent));
        var urgent = RedmineMapper.Map(data, options with { UrgentPriorityId = 7 }).Plan;
        Assert.Equal(101, Assert.Single(urgent.Works, work => work.Urgent).Id);
        Assert.Throws<ArgumentException>(() => RedmineMapper.Map(data, options with { UrgentPriorityId = 0 }));
    }

    private sealed class Fixture(int priority) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            using var source = new RedmineFixture();
            var data = JsonNode.Parse(source.Json(path))!;
            if (data["issues"] is JsonArray issues)
                issues[0]!["priority"] = new JsonObject { ["id"] = priority };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task RefreshMatchesTheCurrentRemotePriorityAndCurrentMapping()
    {
        var sync = new RemoteSync();
        var configured = Settings with { UrgentPriority = "7" };
        async Task<Workspace> Refresh(ConnectionSettings settings, int priority)
        {
            Assert.True(await sync.RefreshAsync(settings, "fixture", default, new Fixture(priority), At));
            return sync.Current!;
        }
        var prior = await Refresh(configured, 7);
        Assert.Equal(7, prior.Remote!.UrgentPriorityId);
        Assert.True(prior.Normal.Works[101].Work.Urgent);
        Assert.False(prior.Normal.Works[102].Work.Urgent);
        var changed = await Refresh(configured, 3);
        Assert.False(changed.Normal.Works[101].Work.Urgent);
        var cleared = await Refresh(Settings, 7);
        Assert.Null(cleared.Remote!.UrgentPriorityId);
        Assert.False(cleared.Normal.Works[101].Work.Urgent);
    }
}
