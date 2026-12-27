using Planning.Redmine;
using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public sealed class TransferSelectionTests
{
    private static readonly DateTimeOffset Time = new(2027,2,3,9,0,0,TimeSpan.FromHours(9));
    private static readonly Plan Plan = new(new Basis(1,1,1,1,Time), [new("12",Day(10))],
        [new(1,[.. new[] {3,4,5,8,9,10}.SelectMany(FullDay)],["dev"], ExtraLimit: 4),
         new(2,[.. new[] {3,4,5,8,9,10}.SelectMany(FullDay)],["dev"],Factors: new Dictionary<string,decimal>{{"dev",.75m}})],
        [new(101,"12",1,new(12,8),"dev",Day(3),Day(4)),new(102,"12",1,new(6),"dev",Day(5),Day(5))],
        [new(101,102)], []);
    private static readonly RedmineData Source = new([new(12,"試験","p")],[new(3,"open",false)],
        [new(101,12,"a",3,1,1,Start: Day(3),Due: Day(4),Planned: 12,Progress: 0,UpdatedOn: Time),
         new(102,12,"b",3,1,1,Start: Day(5),Due: Day(5),Planned: 6,Progress: 0,UpdatedOn: Time)],
        [new(1,101,102,"precedes")],[],[]);
    private static readonly Result Normal = Planner.Calculate(Plan);
    private static readonly Result Changed = Planner.Calculate(Plan,new Reassign(101,2));

    [Fact]
    public void QuoteAndNewAssigneeMustMoveTogether()
    {
        var items = TransferSelection.Preview(Plan,Normal,Changed,Source);
        var change = Assert.Single(items, i => i.Before.Id == 101);
        Assert.Equal(2,change.After.WorkerId);
        Assert.Equal(6,change.After.Planned);
        var pair = new TicketChange(change.Before, change.Before with { WorkerId = 2, Planned = 6 });
        Assert.Equal(pair, Assert.Single(TransferSelection.Validate(Plan,Normal,Changed,Source,[pair])));
        foreach (var item in new[] {change.Before with {Planned = 6}, change.Before with {WorkerId = 2},
            change.After with {Progress = 90}, change.After with {Planned = 9}, change.After with {Id = 999}})
            Assert.Throws<InvalidOperationException>(() =>
                TransferSelection.Validate(Plan,Normal,Changed,Source,[new(change.Before,item)]));
        Assert.Throws<InvalidOperationException>(() => TransferSelection.Validate(Plan,Normal,Changed,Source,[pair,pair]));
    }

    [Fact]
    public void PartialDatesThatBreakALinkOrMoveAnotherIssueAreRejected()
    {
        var a = TicketState.From(Source.Issues[0]);
        var b = TicketState.From(Source.Issues[1]);
        TicketChange first = new(a,a with { Due = Day(5) });
        TicketChange second = new(b,b with { Start = Day(8), Due = Day(8) });
        Assert.Throws<InvalidOperationException>(() => TransferSelection.Order(Plan,Source,new(){{101,first}}));
        Assert.Throws<InvalidOperationException>(() => TransferSelection.Order(Plan,Source,new(){{101,new(a,a with {Due=Day(3)})}}));
        Assert.Equal([102,101],TransferSelection.Order(Plan,Source,new(){{101,first},{102,second}}).Select(c => c.Before.Id));
    }

    [Fact]
    public void ForecastOnlyAndUnapprovedChangesAreNotWritable()
    {
        Assert.Empty(TransferSelection.Preview(Plan, Normal, Normal, Source));
        var overtime = Planner.Calculate(Plan, new Extra(1, [Slot(3,16,18)]));
        Assert.Contains(overtime.Works.Values, r => r.State == State.Conditional);
        Assert.Empty(TransferSelection.Preview(Plan,Normal,overtime,Source));
        var rush = Planner.Calculate(Plan,new Insert(new("仮",Day(5)),new(555,"仮",1,new(6),"dev",Urgent:true)));
        Assert.DoesNotContain(TransferSelection.Preview(Plan,Normal,rush,Source), c => c.Before.Id == 555);
    }

    [Fact]
    public void OneMissingRevisionPreventsWriting()
    {
        var old = Source with {Issues = [Source.Issues[0] with { UpdatedOn = null },Source.Issues[1]]};
        Assert.Throws<InvalidOperationException>(() => TransferSelection.Preview(Plan,Normal,Changed,old));
    }

    [Fact]
    public void UnexpectedSuccessorChangeIsDetectedAfterWrite()
    {
        var proposed = Source.Issues[0] with { WorkerId = 2, WorkerName = "代行", Planned = 6, UpdatedOn = Time.AddSeconds(1) };
        var verified = new Dictionary<int,TicketState> { [101] = TicketState.From(proposed) };
        var right = Source with { Issues = [proposed, Source.Issues[1]] };
        var unexpected = right with { Issues = [proposed, Source.Issues[1] with { Start = Day(4) }] };
        Assert.True(TransferSelection.MatchesAfter(Source,right,verified));
        Assert.False(TransferSelection.MatchesAfter(Source,unexpected,verified));
    }

    [Fact]
    public void ScopeRecheckAlsoDetectsChangesOutsideTheTicketTimestamp()
    {
        Assert.True(TransferSelection.IsCurrent(Source,Source with { Issues = Source.Issues.Reverse().ToArray() }));
        Assert.False(TransferSelection.IsCurrent(Source,Source with { Entries = [new(4,12,102,1,Day(3),1)] }));
        Assert.False(TransferSelection.IsCurrent(Source,Source with { Relations = [] }));
        Assert.False(TransferSelection.IsCurrent(Source,Source with { Versions = [new(5,12,Day(5))] }));
        var revised = Source.Issues[0] with {Fields = new Dictionary<int,string>{{11,"changed"}}};
        Assert.False(TransferSelection.IsCurrent(Source,Source with { Issues = [revised, Source.Issues[1]] }));
    }
}
