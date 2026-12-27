using Planning.Desktop;
using Planning.Examples;
using Xunit;

namespace Planning.Tests;

public class RiskStudyTests
{
    private static readonly DateOnly Since = new(2026,2,3);

    [Fact]
    public void SampleKeepsWeekendsAndOneProjectPerObservation()
    {
        var plan = Samples.RiskExample();
        var risk = DeliveryRisk.Calculate(plan,"C",Since);
        Assert.Equal(10,risk.Samples);
        Assert.Equal(2,risk.Excluded);
        Assert.Equal(Samples.Day(5),risk.Baseline);
        Assert.Equal(Samples.Day(5),risk.P50);
        Assert.Equal(Samples.Day(8),risk.P80);
        Assert.Equal(Samples.Day(9),risk.P90);
        Assert.Equal(40,risk.LatePercent);
        Assert.Equal(20,risk.RequestLatePercent);
        var ws = new Workspace();
        var csv = RiskStudy.Csv(risk,ws.Names);
        var lines = csv.Split("\r\n",StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(14,lines.Length);
        Assert.All(lines,row => Assert.Equal(30,row.Split(',').Length));
        Assert.Contains("4/10",RiskStudy.Reply(risk,ws.Names,"通常勤務"));
        Assert.Contains("2027/02/08",RiskStudy.Reply(risk,ws.Names,"通常勤務"));
    }

    [Fact]
    public void ReplayingGeneratedWbsPreservesThePreviewAndSource()
    {
        var ws = new Workspace();
        ws.Revise(Samples.RiskExample());
        var draft = WbsDraft.Create(ws);
        var result = Wbs.Generate(WbsDraft.Input(ws),draft.Read());
        var previous = ws.Normal;
        var plan = Assert.IsType<Plan>(result.ScheduledPlan);
        var risk = DeliveryRisk.Calculate(plan,draft.ProjectId,Since);
        Assert.Equal(result.After.Projects[draft.ProjectId].Finish,risk.Baseline);
        Assert.Equal(10,risk.Samples);
        Assert.Equal(5,risk.Factors.Length);
        Assert.Null(risk.Hold);
        Assert.Same(previous,ws.Normal);
        Assert.DoesNotContain(ws.Plan.Projects,p => p.Id==draft.ProjectId);
    }

    [Fact]
    public void PreserveTheChosenDeliveryAlternativeAndHoldSparseHistory()
    {
        var plan = Samples.RiskExample();
        var study = DeliveryStudy.Calculate(plan,"C");
        var chosen = study.Rows[0];
        var preview = DeliveryRisk.Calculate(plan,"C",Since,chosen.Result.Changes,study.Requested);
        Assert.Equal(chosen.Finish,preview.Baseline);
        var hold = DeliveryRisk.Calculate(plan,"C",Since,history:["R06","R07","R06"]);
        Assert.Equal(2,hold.Samples);
        Assert.Null(hold.BufferDays);
        Assert.Null(hold.RequestLateCases);
        Assert.Contains("保留",RiskStudy.Reply(hold,new(),"通常勤務"));
        Assert.DoesNotContain("%",RiskStudy.Reply(hold,new(),"通常勤務"));
    }
}
