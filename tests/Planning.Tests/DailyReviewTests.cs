using Planning.Desktop;
using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public sealed class DailyReviewTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(),Guid.NewGuid() + ".daily.json");
    public void Dispose() => File.Delete(path);
    private static DayTicket Ticket => new(101,new(1,Day(3),Day(5),12),4,2,50,10,6,6,Day(3),Day(5),false,State.Scheduled,[],null);
    private static DayProject Project => new("12",Day(5),Day(5),6,12,[Ticket]);
    private static DayRecord Snapshot => new(1,new string('A',64),RedmineFixture.At,[1,2],[Project]);
    private static ProjectDelta Diff(DayProject old, DayProject next) => Assert.Single(DailyReview.Compare(
        Snapshot with { Projects = [old] },Snapshot with { Projects = [next], AsOf = Snapshot.AsOf.AddDays(1) },true));

    [Fact]
    public void FirstObservationDoesNotInventPriorChanges()
    {
        var p = Assert.Single(DailyReview.Compare(null,Snapshot));
        Assert.True(p.Initial);
        Assert.False(p.Changed);
        Assert.Null(p.Days);
        Assert.False(p.NewlyLate);
        Assert.False(Diff(Project,Project).Changed);
    }

    [Fact]
    public void ChangeOfPromiseIsIndependentOfTheForecast()
    {
        var p = Diff(Project,Project with { Deadline = Day(4) });
        Assert.True(p.Changed && p.ActiveLate && p.NewlyLate);
        Assert.Equal(0,p.Days);
        Assert.Contains("納期",p.Summary);
        var early = Diff(Project with { Finish = Day(9) },Project with { Finish = Day(6) });
        Assert.True(early.ActiveLate);
        Assert.False(early.NewlyLate);
        Assert.Equal(-3,early.Days);
        Assert.Equal("納期超過",early.Verdict);
    }

    [Fact]
    public void ScopeIsNotMistakenForClosureOrDelay()
    {
        var current = Snapshot with { Projects = [Project with { Tickets = [Ticket with {Id=999}] }] };
        var project = Assert.Single(DailyReview.Compare(Snapshot,current));
        Assert.Contains(project.Tickets,t => t.Id == 101 && t.Attention && t.Now == null);
        Assert.Contains(project.Tickets,t => t.Id == 999 && t.Old == null);
        Assert.False(project.Now!.Closed);
        Assert.False(project.ActiveLate);
    }

    [Fact]
    public void ReopenedAndUnresolvedWorkHasNoMadeUpZero()
    {
        var p = Diff(Project with {Tickets=[Ticket with { Closed = true }]},
            Project with {Finish=null, Total=null,Tickets=[Ticket with { Remaining=null,State=State.Review }]});
        Assert.True(p.Changed && p.Review);
        Assert.Null(p.Days);
        Assert.False(p.Late);
        Assert.Contains("再開",p.Tickets[0].Notes);
        Assert.Contains("要確認",p.Verdict);
    }

    [Fact]
    public void SameDateStillShowsStaffHoursPredecessorsAndCorrections()
    {
        var ticket = Ticket with { Registered = Ticket.Registered with { Worker=2 }, Progress=40, Actual=4,
            Remaining=8, Predecessors=[new(5,1,false)] };
        var p = Diff(Project,Project with {Tickets=[ticket],Actual=4});
        Assert.True(p.Changed && p.Review);
        var t = Assert.Single(p.Tickets);
        Assert.True(t.Involves(1) && t.Involves(2));
        foreach (var note in new[] {"予定時間を確認", "進捗 50% → 40%", "実績 6h → 4h", "残り 6h → 8h", "先行関係変更"})
            Assert.Contains(note,t.Notes);
    }

    [Theory]
    [InlineData(1,12,MatchState.Original)]
    [InlineData(2,12,MatchState.Partial)]
    [InlineData(2,8,MatchState.Matched)]
    [InlineData(2,10,MatchState.Different)]
    public void ComparisonUsesOnlyProposedFields(int worker, int hours, object expected)
    {
        var t = Ticket with { Target=Ticket.Registered with { Worker=2,Hours=8 } };
        var p = Diff(Project with { Tickets=[t] },Project with
        {
            Tickets=[Ticket with { Registered=Ticket.Registered with { Worker=worker,Hours=hours,Due=Day(8) } }]
        });
        var row = Assert.Single(p.Tickets);
        Assert.Equal((MatchState)expected,row.Match);
        Assert.DoesNotContain("期日",row.Verification);
        Assert.Contains("期日",row.Notes);
    }

    [Fact]
    public void RejectsTimeTravelOtherServersAndUnrelatedFiles()
    {
        var s = Snapshot;
        Assert.Throws<InvalidOperationException>(() => DailyReview.Compare(s,s,true));
        Assert.Throws<InvalidOperationException>(() => DailyReview.Compare(s,s with { AsOf=s.AsOf.AddMinutes(-1) }));
        Assert.Throws<InvalidOperationException>(() => DailyReview.Compare(s,s with { Source=new string('B',64) }));
        Assert.Throws<InvalidOperationException>(() => DailyReview.Compare(s,s with { AsOf=s.AsOf.AddDays(1),
            Projects=[Project with { Id="99" }] },true));
    }

    [Fact]
    public async Task ActualSyncKeepsThePreviousSelectionAndDoesNotAdvanceItOnLocalEdits()
    {
        var sync = new RemoteSync();
        async Task<Workspace> Load(string key,int hours) {
            Assert.True(await sync.RefreshAsync(RedmineFixture.Settings,key,default,new RedmineFixture(),RedmineFixture.At.AddHours(hours)));
            return sync.Current!;
        }
        var first = await Load("key-a",0);
        Assert.Null(first.DailyBaseline);
        first.Add("試算",new SetRemaining(101,6));
        var second = await Load("key-a",1);
        var previous = second.LastSync!;
        Assert.Equal(RedmineFixture.At,previous.AsOf);
        Assert.Contains(previous.Projects.Single().Tickets,t => t.Target != null);
        second.Revise(second.Plan);
        Assert.Same(previous,second.DailyBaseline);
        Assert.False(await sync.RefreshAsync(RedmineFixture.Settings,"key-a",default,new RedmineFixture(denyTime:true),RedmineFixture.At.AddHours(2)));
        Assert.Throws<InvalidOperationException>(() => DailyRecord.Capture(second));
        var restored = await Load("key-a",3);
        Assert.Equal(RedmineFixture.At.AddHours(1),restored.LastSync!.AsOf);
        Assert.Null((await Load("key-b",4)).DailyBaseline);
    }

    [Fact]
    public void RecordRoundTripIsMinimalAndOriginalCannotBeOverwritten()
    {
        var record = DailyRecord.Capture(TrialFixture.Load(false));
        DailyRecord.Save(record,path);
        var body = File.ReadAllText(path);
        foreach (var secret in new[] {"https:", "trial.example", "架空", "Subject", "Name", "apiKey", "Server", "Password"})
            Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<IOException>(() => DailyRecord.Save(record,path));
        var after = DailyRecord.Capture(TrialFixture.Load(true));
        var rows = DailyReview.Compare(DailyRecord.Load(path),after,true);
        Assert.Equal(3,rows.Length);
        Assert.Equal(15,rows.Sum(r => r.Tickets.Length));
        var csv = DailyReview.Csv(rows,record.AsOf,after.AsOf);
        Assert.DoesNotContain("架空",csv);
        Assert.Contains("完了",csv);
        Assert.Contains("実績",csv);
    }

    [Fact]
    public void InconsistentOrOverflowingTotalsCannotBeDisplayed()
    {
        foreach (var project in new[]
        {
            Project with { Total = 15 },
            Project with { Actual = 1, Total = 7 },
            Project with { Tickets = [Ticket with { Remaining = decimal.MaxValue }] }
        })
            Assert.Throws<InvalidDataException>(() => DailyRecord.Save(Snapshot with { Projects = [project] },path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void BadFilesAndSamplesCannotBecomeDailyRecords()
    {
        Assert.Throws<InvalidDataException>(() => DailyRecord.Save(DailyRecord.Capture(new Workspace()),path));
        Assert.Throws<InvalidDataException>(() => DailyRecord.Save(Snapshot with { Projects=[Project,Project] },path));
        File.WriteAllText(path,"{\"Version\":1,\"Version\":1}");
        Assert.Throws<InvalidDataException>(() => DailyRecord.Load(path));
    }
}
