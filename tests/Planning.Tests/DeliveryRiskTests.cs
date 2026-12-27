using Xunit;

namespace Planning.Tests;

public class DeliveryRiskTests
{
    // Monday, February 1. Two three-hour shifts per business day.
    private static DateOnly Day(int offset) => new DateOnly(2027,2,1).AddDays(offset);
    private static readonly DateOnly Since = Day(-90);
    private static Period[] Shift(int day) => [Period.On(Day(day),9,12),Period.On(Day(day),13,16)];

    private static Work Done(int id, string project, decimal actual, decimal planned = 12,
        int worker = 1, string skill = "dev", int offset = -7)
    {
        var day = Day(offset);
        return new(id,project,worker,new(planned,Standard:8,Progress:100,Completed:true,
            Entries:[new(id,worker,day,actual)]),skill,day,day,Finished:day);
    }

    private static Plan Example(params decimal[] hours)
    {
        var past = hours.Select((h,i) => Done(100+i,$"H{i}",h,offset:-7*(i+1))).ToArray();
        var slots = Enumerable.Range(0,12).SelectMany(Shift).ToArray();
        return new(new(1,1,1,1,new(2027,2,1,9,0,0,TimeSpan.FromHours(9))),
            [new("A",Day(1)), ..past.Select(w => new Project(w.ProjectId,w.Finished))],
            [new(1,slots,["dev"],ExtraLimit:6,Factors:new Dictionary<string,decimal> { ["dev"]=1.5m }),
             new(2,slots,["dev","test"])],
            [new(1,"A",1,new(12,8),"dev",Day(0),Day(1)),..past],[],[],Days:12);
    }

    [Fact]
    public void EmpiricalDatesAreNearestRanksAndOnlyStrictlyLaterDatesAreLate()
    {
        var p = Example(6,9,10,11,12,12,15,18,21,24);
        var original = p.Works.ToArray();
        var r = DeliveryRisk.Calculate(p,"A",Since,requested:Day(2));
        Assert.Null(r.Hold);
        Assert.Equal(10,r.Samples);
        Assert.Equal(0,r.Unresolved);
        Assert.Equal(Day(1),r.Baseline);
        Assert.Equal(Day(1),r.Deadline);
        Assert.Equal(Day(2),r.Requested);
        Assert.Equal(Day(1),r.P50);
        Assert.Equal(Day(2),r.P80);
        Assert.Equal(Day(3),r.P90);
        Assert.Equal(40m,r.LatePercent);
        Assert.Equal(20m,r.RequestLatePercent);
        Assert.Equal(4,r.LateCases);
        Assert.Equal(2,r.RequestLateCases);
        Assert.Equal(1,r.BufferDays);
        Assert.Equal("中",r.Confidence);
        Assert.Equal(original,p.Works);
        Assert.Equal(12m,p.Works[0].Estimate.Planned);
        Assert.Null(p.Projects[0].Requested);
    }

    [Fact]
    public void SameProjectAndSkillUseRatioOfSumsAndOnlyOneVote()
    {
        var p = Example(6,12,12,12,12,18);
        p.Works[1] = Done(100,"H0",6,3);
        // (6+6)/(3+9) = 1, whereas an unweighted average of ratios would exceed 1.
        p = p with { Works=[..p.Works,Done(201,"H0",6,9)] };
        var r = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Equal(6,r.Samples);
        Assert.Equal(Day(1),Assert.Single(r.Cases,c => c.ProjectId=="H0").Finish);
        Assert.Equal(16.7m,r.LatePercent);
        Assert.Equal(Day(1),r.P80);
        Assert.Equal(Day(2),r.P90);
        Assert.Null(r.RequestLatePercent);
    }

    [Fact]
    public void PreferPersonalEvidenceAndUsePeersOnlyWhenThePersonIsMissing()
    {
        var p = Example(12,12,12,12,12);
        p.Works[2] = Done(101,"H1",18,worker:2);
        p = p with { Works=[..p.Works,Done(211,"H0",24,worker:2)] };
        var r = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Equal(5,r.Samples);
        Assert.Equal(4,Assert.Single(r.Factors).Personal);
        Assert.Equal(Day(1),Assert.Single(r.Cases,c => c.ProjectId=="H0").Finish);
        Assert.Equal(Day(2),Assert.Single(r.Cases,c => c.ProjectId=="H1").Finish);
        Assert.Equal(20m,r.LatePercent);
    }

    [Fact]
    public void InProgressWorkVariesOnlyTheRemainingHoursConfirmedByTheOwner()
    {
        var p = Example(18,18,18,18,18);
        p.Works[0] = p.Works[0] with
        {
            Estimate = new(36,24,50,true,Entries:[new(77,1,Day(-3),20)],
                Confirmation:new(6,1,Day(-1)))
        };
        var r = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Equal(Day(0),r.Baseline);
        var factor = Assert.Single(r.Factors);
        Assert.Equal(6m,factor.Remaining);
        Assert.True(factor.Started);
        Assert.Equal(Day(1),r.P50); // 6 remaining × 1.5 = 9 hours.
        Assert.Equal(0m,r.LatePercent);
        Assert.Equal(6m,Planner.Calculate(p).Works[1].Effort.Remaining);
    }

    [Fact]
    public void PreserveWithinProjectCorrelationsDependenciesAndAbsences()
    {
        var p = Example(24,24,24,6,6,12);
        p.Works[0] = p.Works[0] with { Estimate=new(6) };
        p.Workers[1] = p.Workers[1] with { Unavailable=Shift(1) };
        var tests = Enumerable.Range(0,5).Select(i => Done(200+i,$"H{i}",i<3 ? 6 : 24,worker:2,skill:"test"));
        p = p with
        {
            Works=[..p.Works,new(2,"A",2,new(6),"test",Day(0),Day(3)),..tests],
            Links=[new(1,2)]
        };
        var r = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Equal(5,r.Samples);
        Assert.DoesNotContain(r.Cases,c => c.ProjectId=="H5"); // No matching test stage.
        // Long dev finishes Tuesday. Short dev finishes Monday, but the tester is away Tuesday.
        Assert.Equal(Day(2),r.Baseline);
        Assert.Equal(Day(2),r.P50);
        Assert.Equal(Day(3),r.P80);
        Assert.Equal(Day(3),r.P90);
    }

    [Fact]
    public void UnapprovedOvertimeOnlyAffectsTheChosenScenario()
    {
        var p = Example(18,18,18,18,18);
        var shift = new Extra(1,[Period.On(Day(0),16,19),Period.On(Day(1),16,19)]);
        var r = DeliveryRisk.Calculate(p,"A",Since,[shift]);
        Assert.Equal(Day(1),r.P80);
        Assert.Equal(0m,r.LatePercent);
        Assert.True(r.Conditional);
        Assert.All(r.Cases,c => Assert.True(c.Conditional));
        var approved = DeliveryRisk.Calculate(p,"A",Since,[shift with { Approved=true }]);
        Assert.False(approved.Conditional);
        Assert.Equal(r.P80,approved.P80);
        var normal = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Equal(Day(2),normal.P80);
        Assert.Equal(100m,normal.LatePercent);
    }

    [Fact]
    public void DistinguishLargePersonalSampleFromFlatOrPeerOnlyEvidence()
    {
        var hours = Enumerable.Range(0,20).Select(i => i%2 == 0 ? 12m : 18m).ToArray();
        var p = Example(hours);
        var since = Day(-160);
        Assert.Equal("高",DeliveryRisk.Calculate(p,"A",since).Confidence);
        var peers = p with { Works=[p.Works[0] with { WorkerId=2 },..p.Works.Skip(1)] };
        var result = DeliveryRisk.Calculate(peers,"A",since);
        Assert.Equal(0,Assert.Single(result.Factors).Personal);
        Assert.Equal("低",result.Confidence);
        Assert.Equal("低",DeliveryRisk.Calculate(Example(Enumerable.Repeat(12m,20).ToArray()),"A",since).Confidence);
    }

    [Fact]
    public void ChangesUseTheRevisedRemainingOnceAndPreserveFixedDeadlineMisses()
    {
        var p = Example(12,12,12,12,18);
        p.Projects[0] = p.Projects[0] with { Deadline=Day(0),FixedDeadline=true };
        var r = DeliveryRisk.Calculate(p,"A",Since,[new SetRemaining(1,6)]);
        Assert.Equal(Day(0),r.Baseline);
        Assert.Equal(6m,Assert.Single(r.Factors).Remaining);
        Assert.Equal(Day(1),r.P90);
        Assert.Equal(20m,r.LatePercent);
        Assert.Equal(0,r.Unresolved);
    }

    [Fact]
    public void ASharedWorkersHigherPriorityProjectUsesRealCapacity()
    {
        var p = Example(12,12,12,12,12);
        p = p with
        {
            Projects=[..p.Projects,new("B",Day(0),Priority:3)],
            Works=[..p.Works,new(2,"B",1,new(6),"dev",Day(0),Day(0),Urgent:true)]
        };
        var r = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Equal(Day(2),r.Baseline);
        Assert.Equal(Day(2),r.P50);
        Assert.Equal(100m,r.LatePercent);
    }

    [Fact]
    public void MissingDeadlineDoesNotTurnIntoZeroPercentRisk()
    {
        var p = Example(12,12,12,12,18);
        p.Projects[0] = p.Projects[0] with { Deadline=null };
        var r = DeliveryRisk.Calculate(p,"A",Since,requested:Day(1));
        Assert.Null(r.Deadline);
        Assert.Null(r.LatePercent);
        Assert.Equal(20m,r.RequestLatePercent);
        Assert.Equal(Day(2),r.P90);
    }

    [Fact]
    public void ExcludeUnattributableAndInvalidHistoryAndCountDuplicateEntriesOnce()
    {
        var p = Example(6,12,12,12,12,12,12,12,12,12,12,12);
        void Replace(int index, params ActualEntry[] entries)
        {
            var w = p.Works[index];
            p.Works[index] = w with { Estimate=w.Estimate with { Entries=entries } };
        }
        var e = p.Works[1].Estimate.Entries!.Single();
        Replace(1,e,e);
        Replace(6,new(600,1,Day(-45),6),new(601,2,Day(-45),6));
        Replace(7);
        p.Works[8] = p.Works[8] with { Finished=Day(1) };
        p.Works[9] = p.Works[9] with { Estimate=p.Works[9].Estimate with { Planned=null } };
        Replace(10,new ActualEntry(800,1,Day(-84),6));
        Replace(11,new ActualEntry(800,1,Day(-84),9));
        p.Works[12] = p.Works[12] with { Finished=null,Start=Day(0),Due=Day(4),WorkerId=2,Estimate=new(6) };
        var r = DeliveryRisk.Calculate(p,"A",Since);
        Assert.Null(r.Hold);
        Assert.Equal(5,r.Samples);
        Assert.Equal(Day(0),Assert.Single(r.Cases,c => c.ProjectId=="H0").Finish);
    }

    [Fact]
    public void FiltersUseInclusiveFinishDatesAndAreAppliedBeforeEvidenceThreshold()
    {
        var p = Example(6,12,12,12,18,24);
        var filtered = DeliveryRisk.Calculate(p,"A",Day(-35));
        Assert.Equal(5,filtered.Samples);
        Assert.Equal(20m,filtered.LatePercent);
        var shortList = DeliveryRisk.Calculate(p,"A",Since,history:["H0","H1","H2","H3"]);
        Assert.Equal(4,shortList.Samples);
        Assert.NotNull(shortList.Hold);
        Assert.Equal("保留",shortList.Confidence);
        Assert.Null(shortList.P50);
        Assert.Null(shortList.P80);
        Assert.Null(shortList.P90);
        Assert.Null(shortList.LatePercent);
        var none = DeliveryRisk.Calculate(p,"A",Day(0));
        Assert.Equal(0,none.Samples);
        Assert.NotNull(none.Hold);
        Assert.Null(none.LatePercent);
    }

    [Fact]
    public void UnplaceableTailMustNotBeDroppedToReportAnOptimisticResult()
    {
        var p = Example(6,6,9,12,12,24) with { Days=2 };
        var r = DeliveryRisk.Calculate(p,"A",Since,requested:Day(1));
        Assert.Equal(6,r.Samples);
        Assert.Equal(1,r.Unresolved);
        Assert.NotNull(r.Hold);
        Assert.Null(r.P50);
        Assert.Null(r.P80);
        Assert.Null(r.P90);
        Assert.Null(r.LatePercent);
        Assert.Null(r.RequestLatePercent);
    }

    [Fact]
    public void RejectUnknownScopeAndHonorCancellation()
    {
        var p = Example(6,9,12,12,18);
        Assert.ThrowsAny<ArgumentException>(() => DeliveryRisk.Calculate(p,"bad",Since));
        Assert.ThrowsAny<ArgumentException>(() => DeliveryRisk.Calculate(p,"A",Day(1)));
        Assert.ThrowsAny<ArgumentException>(() => DeliveryRisk.Calculate(p,"A",Since,history:["bad"]));
        Assert.ThrowsAny<ArgumentException>(() => DeliveryRisk.Calculate(p,"A",Since,history:["A"]));
        Assert.ThrowsAny<OperationCanceledException>(() => DeliveryRisk.Calculate(p,"A",Since,token:new(true)));
    }
}
