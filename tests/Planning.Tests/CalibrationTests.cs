using Planning.Desktop;
using Planning.Examples;
using Xunit;

namespace Planning.Tests;

public class CalibrationTests
{
    private static readonly DateOnly Since = new(2026,1,1);
    private static readonly string[] Codes = ["survey","design","dev","test","review"];
    private static CalibrationResult Study(Plan p) => Calibration.Analyze(p,Codes,Since);
    private static Workspace Example()
    {
        var ws = new Workspace();
        ws.Revise(Samples.CalibrationExample());
        return ws;
    }

    [Fact]
    public void EstimatesUseMedianAndNeverReplayPlannedHours()
    {
        var p = Samples.CalibrationExample();
        var work = p.Works.Single(w => w.Id == 1032);
        var entry = work.Estimate.Entries!.First();
        var revised = work with { Estimate = work.Estimate with { Planned = 400, Entries = [entry with { Hours=500 }] } };
        var a = Study(p with { Works=p.Works.Select(w => w.Id==work.Id ? revised : w).ToArray() });
        var dev = a.Factors.Single(f => f.Skill=="dev");
        Assert.Equal(0.8m,dev.Proposed);
        Assert.Equal(3,dev.Projects);
        Assert.Equal(3,dev.Tickets);
        Assert.Equal(15,a.UsedTickets);
        Assert.Equal(3,a.SkippedTickets);
    }

    [Fact]
    public void RemoveWorkerMixBeforeGivingEachProjectOneVote()
    {
        var p = Samples.CalibrationExample();
        var analysis = Study(p);
        Assert.Equal([10m,25m,35m,20m,10m],analysis.Shares.Select(s => s.Percent).ToArray());
        Assert.Equal(100m,analysis.Shares.Sum(s => s.Percent));
        Assert.Equal(3,analysis.CompleteProjects);
        var changed = p.Works.Select(w => w.Id==1010 ? w with
            { Estimate=w.Estimate with { Entries=[new(1010,w.WorkerId,w.Finished!.Value,16)] } } : w).ToArray();
        var after = Study(p with { Works=changed });
        Assert.Equal(12.73m,after.Shares[0].Percent);
        Assert.Equal(100m,after.Shares.Sum(s => s.Percent));
    }

    [Fact]
    public void EstimatesWithNoStandardNeverFallBackToPlanned()
    {
        var p = Samples.CalibrationExample();
        var changed = p.Works.Select(w => w.Skill=="design" ? w with { Estimate=w.Estimate with { Standard=null } } : w);
        var result = Study(p with { Works=changed.ToArray() });
        var row = result.Factors.Single(f => f.Skill=="design");
        Assert.Null(row.Proposed);
        Assert.Equal(0,row.Tickets);
        Assert.Equal(3,result.CompleteProjects);
        Assert.True(result.Shares.Single(s => s.Skill=="design").Percent > 25m);
        var missing = p.Workers.Select(w => w.Id==5 ? w with { Factors=null } : w).ToArray();
        Assert.Empty(Study(p with { Works=changed.ToArray(), Workers=missing }).Shares);
    }

    [Fact]
    public void RepeatedEntryIsCountedOnceAndCrossTicketConflictsExcluded()
    {
        var p = Samples.CalibrationExample();
        var task = p.Works.Single(w => w.Id == 1011);
        var e = task.Estimate.Entries!.First();
        Work Duplicate(Work w) => w with { Estimate=w.Estimate with { Entries=[..w.Estimate.Entries!,e] } };
        var good = p.Works.Select(w => w.Id==1011 ? Duplicate(w) : w).ToArray();
        Assert.Equal(Study(p).Factors,Study(p with { Works=good }).Factors);
        var bad = Study(p with { Works=p.Works.Select(w => w.Id==1021 ? Duplicate(w) : w).ToArray() });
        Assert.Equal(13,bad.UsedTickets);
        Assert.Empty(bad.Shares);
    }

    [Fact]
    public void OtherContributorsFutureAndIncompleteStagesDisqualifyProjects()
    {
        var p = Samples.CalibrationExample();
        var works = p.Works.Select(w => w.Id switch
        {
            1011 => w with { Estimate=w.Estimate with { Entries=[..w.Estimate.Entries!,new(9900,2,Since,1)] } },
            1021 => w with { Finished = new DateOnly(2028,1,1) },
            1031 => w with { Estimate=w.Estimate with { Entries=[] } },
            _ => w
        }).ToArray();
        var result = Study(p with { Works=works });
        Assert.Equal(12,result.UsedTickets);
        Assert.Equal(0,result.CompleteProjects);
        Assert.Empty(result.Shares);
        Assert.DoesNotContain(result.Factors,f => f.Skill=="design");
        Assert.Equal(result.SkippedTickets,result.Exclusions.Values.Sum());
    }

    [Fact]
    public void SingleProjectOrExtremeRatioDoesNotUpdateFactor()
    {
        var p = Samples.CalibrationExample();
        var one = Study(p with { Works=p.Works.Select(w => w with { ProjectId="H1" }).ToArray() });
        Assert.All(one.Factors,f => Assert.Null(f.Proposed));
        var high = Study(p with { Works=p.Works.Select(w => w with { Estimate=w.Estimate with { Standard=1 } }).ToArray() });
        Assert.All(high.Factors,f => Assert.Null(f.Proposed));
    }

    [Fact]
    public void DateAndProjectFiltersRequireEnoughEvidence()
    {
        var ws = Example();
        var draft = WbsDraft.Create(ws);
        var limited = CalibrationStudy.CalculateFrom(ws,draft,Since,"H1、H2");
        Assert.Empty(limited.Shares);
        Assert.All(limited.Factors,f => Assert.Null(f.Proposed));
        Assert.Equal(10,limited.UsedTickets);
        Assert.Equal(5,CalibrationStudy.Calculate(ws,draft,new(2026,10,1)).UsedTickets);
        Assert.Throws<ArgumentException>(() => CalibrationStudy.CalculateFrom(ws,draft,Since,"H4"));
        Assert.Throws<ArgumentException>(() => CalibrationStudy.Calculate(ws,draft,new(2028,1,1)));
        Assert.Throws<OperationCanceledException>(() => Calibration.Analyze(ws.Plan,Codes,Since,new(true)));
    }

    [Fact]
    public void RepeatedCodesKeepTheirSplitAndAllDependencies()
    {
        var ws = Example();
        var d = WbsDraft.Create(ws);
        d.Rows[2].Percent="10";
        d.Rows.Insert(3,new() { Name="連携",Skill="dev",Percent="30",Previous="2" });
        d.Rows[4].Previous="3,4"; d.Rows[5].Previous="5";
        var result = CalibrationStudy.Calculate(ws,d,Since);
        var previous = ws.Normal;
        CalibrationStudy.Apply(ws,d,result,[],true);
        Assert.Equal("8.75",d.Rows[2].Percent);
        Assert.Equal("26.25",d.Rows[3].Percent);
        Assert.Equal("3,4",d.Rows[4].Previous);
        Assert.Equal(100m,d.Phases().Sum(p => p.Percent));
        Assert.Same(previous,ws.Normal);
    }

    [Fact]
    public void SelectiveApplyLeavesOtherWorkersAndTicketEstimatesUntouched()
    {
        var ws = Example();
        var draft = WbsDraft.Create(ws);
        var result = CalibrationStudy.Calculate(ws,draft,Since);
        var original = ws.Plan;
        var dev = result.Factors.Single(f => f.Skill=="dev");
        CalibrationStudy.Apply(ws,draft,result,[dev],false);
        Assert.Equal(.8m,ws.Plan.Workers.Single(w => w.Id==2).Factors!["dev"]);
        Assert.Equal(.75m,ws.Plan.Workers.Single(w => w.Id==5).Factors!["design"]);
        Assert.Equal(original.Works.Select(w => w.Estimate.Planned),ws.Plan.Works.Select(w => w.Estimate.Planned));
        Assert.Equal("40",draft.Rows[2].Percent);
        Assert.Throws<InvalidOperationException>(() => CalibrationStudy.Apply(ws,draft,result,[dev],true));
        Assert.Equal("40",draft.Rows[2].Percent);
    }

    [Fact]
    public void ApplyAllRecomputesWbsOnceWithNoCompounding()
    {
        var ws = Example();
        var draft = WbsDraft.Create(ws);
        for (int i=0; i<2; i++)
        {
            var result = CalibrationStudy.Calculate(ws,draft,Since);
            CalibrationStudy.Apply(ws,draft,result,result.Factors,true);
            var wbs = Wbs.Generate(WbsDraft.Input(ws),draft.Read());
            Assert.Equal(80,wbs.Lines.Sum(l => l.Standard));
            Assert.Equal(75.75m,wbs.Lines.Sum(l => l.Planned));
        }
    }

    [Fact]
    public void CannotApplyStaleOrTamperedSelection()
    {
        var ws = Example();
        var d = WbsDraft.Create(ws);
        var result = CalibrationStudy.Calculate(ws,d,Since);
        var original = ws.Normal;
        Assert.Throws<InvalidOperationException>(() => CalibrationStudy.Apply(ws,d,result,
            [result.Factors[1],result.Factors[2] with { Proposed=0.72m }],true));
        Assert.Same(original,ws.Normal);
        ws.Invalidate();
        Assert.Throws<InvalidOperationException>(() => CalibrationStudy.Apply(ws,d,result,result.Factors,true));
        Assert.Throws<InvalidOperationException>(() => CalibrationStudy.Calculate(ws,d,Since));
    }
}
