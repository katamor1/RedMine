using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public sealed class WbsTests
{
    private static Worker Member(int id, decimal factor = 1) => new(id,
        [..new[] { 3,4,5,8,9,10,11,12 }.SelectMany(FullDay)], ["dev"],
        Factors:new Dictionary<string,decimal> { ["dev"] = factor });

    private static Plan Empty(params Worker[] people) => new(Standard().Basis,
        [new("A",Day(12))],people.Length == 0 ? [Member(1)] : people,[],[],[]);

    private static WbsPhase Phase(decimal percent = 100, int? member = null, params int[] predecessors) =>
        new("実装",percent,"dev",member,predecessors);

    private static WbsRequest Request(decimal hours, params WbsPhase[] phases) =>
        new("A","受注照会機能",Day(3),hours,phases.Length == 0 ? [Phase()] : phases);

    [Fact]
    public void DistributePreservesTotalAndBreaksRemainderTiesByPhaseNumber()
    {
        Assert.Equal(new[] { .25m,.25m,.51m }, Wbs.Distribute(1.01m,[Phase(25),Phase(25),Phase(50)]));
        Assert.Equal(new[] { .03m,.02m }, Wbs.Distribute(.05m,[Phase(50),Phase(50)]));
        Assert.Equal(new[] { 3.33m,3.33m,3.34m }, Wbs.Distribute(10,[Phase(33.3m),Phase(33.3m),Phase(33.4m)]));
        Assert.Equal(750.17m,Wbs.Distribute(750.17m,[Phase(10),Phase(20),Phase(35),Phase(25),Phase(10)]).Sum());
    }

    [Fact]
    public void InitialEstimateIsAdjustedOnceAndRoundedUpToAQuarterHour()
    {
        var empty = Empty(Member(1,1.2m));
        var result = Wbs.Generate(empty,Request(5.01m));
        Assert.False(result.Before.Feasible);
        var line = Assert.Single(result.Lines);
        Assert.Equal(5.01m,line.Standard);
        Assert.Equal(1.2m,line.Factor);
        Assert.Equal(6.25m,line.Planned);
        Assert.Equal(Day(3),line.Start);
        Assert.Equal(Day(4),line.Due);
        var task = result.After.Works[line.WorkId];
        Assert.Equal(line.Planned,task.Effort.Remaining);
        Assert.Equal(line.Planned,task.Work.Estimate.Initial);
        Assert.Equal(line.Standard,task.Work.Estimate.Standard);
        Assert.Equal(line.Planned,result.After.Allocations.Sum(a => a.Period.Hours));
        Assert.Empty(empty.Works);
    }

    [Fact]
    public void ParallelBranchesJoinOnNextWorkingDayAndRespectLeave()
    {
        var plan = Empty(Member(1),Member(2) with { Unavailable=FullDay(4) }) with { Holidays=[Day(5)] };
        var request = Request(12,Phase(25,1),Phase(25,2),Phase(50,1,1,2)) with { Start=Day(4) };
        var result = Wbs.Generate(plan,request);
        Assert.Equal(new[] { Day(4),Day(8),Day(9) },result.Lines.Select(l => l.Start));
        Assert.Equal(Day(9),result.After.Projects["A"].Finish);
        Assert.Equal(0,result.After.ExtraHours);
        Assert.All(result.Lines,line =>
        {
            var work = result.After.Works[line.WorkId];
            Assert.Equal(line.Start,work.Work.Start);
            Assert.Equal(line.Due,work.Work.Due);
            Assert.Equal(line.Due,work.Finish);
        });
        request.Phases[2].Predecessors[0] = 2;
        Assert.Equal(new[] {1,2},result.Request.Phases[2].Predecessors);
    }

    [Fact]
    public void AutomaticAssignmentUsesAvailabilityEvenForTheSlowerWorker()
    {
        var existing = new Work(77,"B",1,new(24,Progress:50),"dev");
        var plan = Empty(Member(1),Member(2,1.5m)) with
        {
            Projects=[new("A",Day(12)),new("B",Day(10))],Works=[existing]
        };
        var result = Wbs.Generate(plan,Request(6));
        var assigned = Assert.Single(result.Lines);
        Assert.Equal(2,assigned.WorkerId);
        Assert.Equal(9,assigned.Planned);
        Assert.Equal(Day(4),assigned.Due);
        Assert.Equal(existing,result.After.Works[77].Work);
        Assert.Equal(result.Before.Projects["B"],result.After.Projects["B"]);
        Assert.Same(existing,Assert.Single(plan.Works));
    }

    [Fact]
    public void AvoidMakingAnotherProjectLateEvenIfFirstAvailablePersonWouldFinishEarlier()
    {
        var plan = Empty(Member(1),Member(2) with { Unavailable=FullDay(3) }) with
        {
            Projects=[new("A",Day(10),Priority:10),new("B",Day(3))],
            Works=[new(201,"B",1,new(6),"dev")]
        };
        var automatic = Wbs.Generate(plan,Request(6));
        Assert.Equal(2,automatic.Lines[0].WorkerId);
        Assert.Equal(Day(3),automatic.After.Projects["B"].Finish);
        Assert.Equal(Day(4),automatic.Lines[0].Due);
        var fixedOwner = Wbs.Generate(plan,Request(6,Phase(100,1)));
        Assert.Equal(Day(4),fixedOwner.After.Projects["B"].Finish);
        Assert.Equal(Day(3),fixedOwner.Lines[0].Due);
    }

    [Fact]
    public void AutoRequiresEligibilityAndUsesStableTies()
    {
        var persons = new[] { Member(9),Member(2),Member(1,.1m) with { Skills=[] },
            Member(3) with { Factors=null },Member(4,.2m) with { Complete=false } };
        Assert.Equal(2,Wbs.Generate(Empty(persons),Request(6)).Lines[0].WorkerId);
        var unavailable = Empty(persons[2..]);
        Assert.Throws<InvalidOperationException>(() => Wbs.Generate(unavailable,Request(6)));
        Assert.Throws<InvalidOperationException>(() => Wbs.Generate(unavailable,Request(6,Phase(100,3))));
    }

    [Fact]
    public void ManualAssessmentIsLocalToThatPhaseAndDoesNotGrantFutureQualifications()
    {
        var empty = Empty(Member(7) with { Skills=[],Factors=null });
        var manual = Phase(100,7) with { Factor=1.25m };
        var only = Wbs.Generate(empty,Request(8,manual));
        Assert.Equal(10,only.Lines[0].Planned);
        Assert.Empty(empty.Workers[0].Skills);
        Assert.Null(empty.Workers[0].Factors);
        Assert.Throws<InvalidOperationException>(() =>
            Wbs.Generate(empty,Request(8,manual with { Percent=50 },Phase(50,null,1))));
    }

    [Fact]
    public void ManualAssessmentDoesNotChangeTheRegisteredFactorForAnotherPhase()
    {
        var plan = Empty(Member(1,1.25m));
        var first = Phase(50,1) with { Factor=.5m };
        var result = Wbs.Generate(plan,Request(8,first,Phase(50,1,1)));
        Assert.Equal(new[] { 2m,5m },result.Lines.Select(l => l.Planned));
        Assert.Equal(1.25m,plan.Workers[0].Factors!["dev"]);
    }

    [Fact]
    public void RejectImpossibleOrUnverifiedDates()
    {
        var plan = Empty();
        var request = Request(8);
        Assert.Throws<ArgumentException>(() => Wbs.Generate(plan,request with { Start=Day(2) }));
        Assert.Throws<ArgumentException>(() => Wbs.Generate(plan,request with { Start=Day(3).AddDays(plan.Days) }));
        Assert.Throws<ArgumentException>(() => Wbs.Generate(plan,request with { ProjectId="absent" }));
        Assert.Throws<ArgumentException>(() => Wbs.Generate(plan,request with { Subject=" " }));
        Assert.Throws<InvalidOperationException>(() => Wbs.Generate(plan,Request(90)));
        Assert.Throws<InvalidOperationException>(() => Wbs.Generate(
            plan with { Works=[new(1,"A",1,new(null),"dev")] },request));
        Assert.Throws<OperationCanceledException>(() => Wbs.Generate(plan,request,new(true)));
    }

    [Fact]
    public void TemplatesAndRequestsShareValidationRules()
    {
        foreach (var phase in new[] { Phase(90),Phase(0),Phase(101),Phase(100,0),Phase(100,1,1),
                     Phase() with { TrackerId=0 },Phase() with { Name="" },Phase() with { Skill=" " },
                     Phase() with { Factor=1 },Phase(100,1) with { Factor=0 } })
            Assert.Throws<ArgumentException>(() => Wbs.Distribute(8,[phase]));
        foreach (var phases in new[] { Array.Empty<WbsPhase>(),Enumerable.Repeat(Phase(),31).ToArray(),
                     new[] { Phase(50),Phase(50,1,1,1) },new[] { Phase(50),Phase(50,1,0) } })
            Assert.Throws<ArgumentException>(() => Wbs.Distribute(8,phases));
        foreach (var hours in new[] { 0m,-1m,.001m,.01m,decimal.MaxValue })
            Assert.Throws<ArgumentException>(() => Wbs.Distribute(hours,[Phase(50),Phase(50)]));
    }
}
