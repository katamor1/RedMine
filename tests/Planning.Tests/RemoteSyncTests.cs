using System.Net;
using System.Net.Sockets;
using System.Text;
using Planning.Desktop;
using Xunit;
using static Planning.Desktop.RedmineFixture;

namespace Planning.Tests;

public class RemoteSyncTests
{
    private const string TestKey = "synthetic-unit-test-only";

    [Fact]
    public async Task ReadOnlyHttpOnLoopbackReachesReportAndExcludesUnneededFields()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/redmine/";
        var token = timeout.Token;
        var sync = new RemoteSync();
        using var fixture = new RedmineFixture();
        var requests = new List<string>();
        async Task Serve()
        {
            for (int i = 0; i < 4; i++)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = (await reader.ReadLineAsync(token))!;
                requests.Add(request);
                var headers = new List<string>();
                while (await reader.ReadLineAsync(token) is { Length: > 0 } header) headers.Add(header);
                Assert.Contains(headers, h => h.Equals("X-Redmine-API-Key: " + TestKey, StringComparison.OrdinalIgnoreCase));
                var body = Encoding.UTF8.GetBytes(fixture.Json(request.Split(' ')[1]));
                var meta = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(meta, token);
                await stream.WriteAsync(body, token);
            }
        }
        var server = Serve();
        var loaded = await sync.RefreshAsync(Settings with { Address = url }, TestKey, token, clock: At);
        Assert.True(loaded, sync.Failure);
        await server;
        Assert.All(requests, request =>
        {
            Assert.StartsWith("GET /redmine/", request);
            Assert.DoesNotContain(TestKey, request);
        });
        var data = sync.Current!;
        var report = data.CreateReport();
        var text = report.Reply + report.ImpactCsv() + report.TransferCsv() + report.AllocationCsv();
        Assert.Contains("在庫引当の改修", text);
        Assert.Contains("清水", text);
        Assert.DoesNotContain("受注画面の改修", text);
        Assert.DoesNotContain(TestKey, text);
        Assert.DoesNotContain("private-", text);
        Assert.Equal(8, data.Remote!.ActualByProject[12]);
        Assert.Contains("\"24\",\"24\"", report.ImpactCsv());
        Assert.Throws<InvalidOperationException>(() => data.Save("unused.json"));
    }

    [Fact]
    public async Task PartialFailureKeepsLastWholeBatchAndRetryReplacesCorrectedActuals()
    {
        var sync = new RemoteSync();
        Assert.False(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(denyTime: true), At));
        Assert.Null(sync.Current);
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(), At));
        var before = sync.Current!;
        before.Add("案1", new SetRemaining(101, 6));
        Assert.False(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(denyTime: true), At));
        Assert.DoesNotContain("private", sync.Failure);
        Assert.Same(before, sync.Current);
        Assert.Throws<InvalidOperationException>(() => before.CreateReport());
        Assert.Throws<InvalidOperationException>(() => before.Revise(before.Plan));
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(actual: 4), At));
        var after = sync.Current!;
        Assert.Equal(2, after.Normal.Basis.Snapshot);
        Assert.Equal(4, after.Normal.Works[101].Effort.Actual);
        Assert.Equal(6, after.Previous!.Works[101].Effort.Actual);
        Assert.Single(after.Scenarios);
        Assert.Equal("案1", after.PreviousSelection!.Name);
        Assert.Throws<InvalidOperationException>(() => before.CreateReport());
    }

    [Fact]
    public async Task DifferentIdentityDoesNotInheritEarlierResults()
    {
        var sync = new RemoteSync();
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(), At));
        Assert.False(await sync.RefreshAsync(Settings, "another-user", default, new RedmineFixture(denyTime: true), At));
        Assert.Null(sync.Current);
        Assert.True(await sync.RefreshAsync(Settings, "another-user", default, new RedmineFixture(), At));
        Assert.Null(sync.Current!.Previous);
    }

    [Fact]
    public async Task ReassignmentRequiresPlannedHoursAndFreshPersonalConfirmation()
    {
        var sync = new RemoteSync();
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(), At));
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(owner: 2), At));
        var data = sync.Current!;
        Assert.False(data.Normal.Feasible);
        Assert.Equal(0, data.Plan.Works[0].Estimate.PlannedFor);
        var plan = data.Plan;
        var task = plan.Works[0];
        var revision = task.Estimate.Revision;
        plan.Works[0] = task with { Estimate = task.Estimate with { PlannedFor = 2, Confirmation = new(7, 2, new(2027, 2, 2), revision) } };
        data.Revise(plan);
        Assert.Equal(2, data.Normal.Basis.Snapshot);
        Assert.Equal(7, data.Normal.Works[101].Effort.Remaining);
        Assert.True(await sync.RefreshAsync(Settings, TestKey, default, new RedmineFixture(owner: 2), At));
        Assert.Equal(7, sync.Current!.Normal.Works[101].Effort.Remaining);
    }

    [Fact]
    public async Task NoCoverageAndCancellationCannotEnableExport()
    {
        var sync = new RemoteSync();
        Assert.True(await sync.RefreshAsync(Settings with { Confirmed = false, Members = "" }, TestKey, default, new RedmineFixture(), At));
        Assert.NotEmpty(sync.Current!.Remote!.Warnings);
        Assert.Throws<InvalidOperationException>(() => sync.Current.CreateReport());
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.False(await sync.RefreshAsync(Settings, TestKey, source.Token, new RedmineFixture(), At));
        Assert.True(sync.Current.Stale);
        Assert.Contains("中止", sync.Failure);
    }

    [Fact]
    public async Task UnrecognizedStatusAndElapsedSlotsAreNotSilentlyAccepted()
    {
        var settings = Settings with { Started = "987" };
        var sync = new RemoteSync();
        Assert.True(await sync.RefreshAsync(settings, TestKey, default, new RedmineFixture(), At.AddMinutes(26)));
        var workspace = sync.Current!;
        Assert.Equal(At.AddMinutes(30).DateTime, workspace.Plan.Workers[0].Hours.First().Start);
        Assert.Contains(workspace.Remote!.Warnings, d => d.Code == "MissingStatus");
        Assert.Throws<InvalidOperationException>(() => workspace.CreateReport());
    }

    [Fact]
    public void SettingsResolveDatesHolidaysAndOnlyExplicitMembers()
    {
        var input = Settings with { Projects = "12、18", Deadlines = "12=v11 18=2027-03-31", Holidays = "2027-02-04", DailyHours = "7" };
        var (_, scope, options) = input.Parse(At);
        Assert.Equal(11, scope.VersionIds![12]);
        Assert.Equal(new DateOnly(2027, 3, 31), options.Deadlines![18]);
        Assert.Equal(2, options.Workers.Length);
        var hours = options.Workers[0].Hours;
        Assert.Equal(7, hours.Where(p => p.Day == new DateOnly(2027, 2, 3)).Sum(p => p.Hours));
        Assert.DoesNotContain(hours, p => p.Day == new DateOnly(2027, 2, 4) || p.Day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        Assert.Throws<ArgumentException>(() => (input with { Deadlines = "21=v1" }).Parse(At));
        Assert.Throws<ArgumentException>(() => (input with { Started = "4", Cancelled = "4" }).Parse(At));
        Assert.Throws<ArgumentException>(() => (input with { Address = "http://example.org" }).Parse(At));
    }
}
