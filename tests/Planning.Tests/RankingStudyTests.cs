using Planning.Desktop;
using Planning.Examples;
using Xunit;

namespace Planning.Tests;

public class RankingStudyTests
{
    private static readonly DateOnly Since = new(2026,2,3);

    [Fact]
    public void ComparisonSeparatesPendingAndExplainsRecommendation()
    {
        var ws = new Workspace();
        ws.Revise(Samples.RankingExample());
        var ranking = RiskRanking.Calculate(ws.Plan,"C",Since);
        Assert.Equal(40,ranking.Baseline.Risk.LatePercent);
        Assert.Equal(30,ranking.Best!.Risk.LatePercent);
        Assert.Equal(20,ranking.Pending!.Risk.LatePercent);
        Assert.Equal(3,ranking.Pending.Overtime);
        Assert.Equal("中",ranking.Best.Risk.Confidence);
        Assert.Equal("推奨",RankingStudy.Label(ranking,ranking.Best));
        Assert.Equal("承認候補",RankingStudy.Label(ranking,ranking.Pending));
        Assert.Contains("4 → 3件",RankingStudy.Reason(ranking,ranking.Best));
        var csv = RankingStudy.Csv(ranking,ws.Names);
        Assert.Equal(ranking.Rows.Length+1,csv.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("承認候補",csv);
        Assert.Contains("推奨",csv.Split('\n')[1]);
        Assert.Equal(10,ranking.Best.OtherLateCases);
        Assert.Equal(0,ranking.Best.WorsenedCases);
        Assert.Equal(csv,RankingStudy.Csv(RiskRanking.Calculate(ws.Plan,"C",Since),ws.Names));
        Assert.Empty(ws.Normal.Changes);
        var costly = RiskRanking.Calculate(ws.Plan,"C",Since,preparation:3);
        Assert.Same(costly.Baseline,costly.Best);
        Assert.Equal("維持",RankingStudy.Label(costly,costly.Baseline));
    }

    [Fact]
    public void ComparisonRestoresPreparationOnceAfterSaving()
    {
        var ws = new Workspace();
        ws.Revise(Samples.RankingExample());
        var ranking = RiskRanking.Calculate(ws.Plan,"C",Since,preparation:0.5m);
        ws.AddRecommendation("再計画の推奨",ranking.Best!.Result.Changes);
        var path = Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".replan.json");
        try
        {
            ws.Save(path);
            var loaded = Workspace.Load(path);
            Assert.Equal(0.5m,Assert.Single(loaded.Selected.Result.Changes.OfType<Reassign>()).Preparation);
            Assert.Equal(9.5m,loaded.Selected.Result.Works[601].Effort.Remaining);
            Assert.Equal(12m,loaded.Normal.Works[601].Effort.Remaining);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ShortHistoryExportsNoRecommendation()
    {
        var ranking = RiskRanking.Calculate(Samples.RankingExample(),"C",Since,history:["R01","R02"]);
        var csv = RankingStudy.Csv(ranking,new Workspace().Names);
        Assert.Contains("保留",csv);
        Assert.DoesNotContain("推奨",csv);
        Assert.DoesNotContain("承認候補",csv);
        Assert.Contains(ranking.Hold!,csv);
    }
}
