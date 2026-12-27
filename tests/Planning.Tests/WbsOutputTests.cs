using Planning.Desktop;
using Planning.Redmine;
using Xunit;

namespace Planning.Tests;

public class WbsOutputTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".wbs.json");
    public void Dispose() => File.Delete(path);

    [Fact]
    public void HoursAndMonthsRepresentTheSameEstimate()
    {
        var ws = new Workspace();
        var draft = WbsDraft.Create(ws);
        Assert.Equal(80m,draft.Hours());
        draft.Amount = "0.5";
        draft.Months = true;
        Assert.Equal(80m,draft.Read().StandardHours);
        draft.MonthHours = "140";
        Assert.Equal(70m,draft.Hours());
        draft.MonthHours = "0";
        Assert.Throws<ArgumentException>(() => draft.Hours());
        draft.Months = false;
        Assert.Equal(0.5m,draft.Hours());
        draft.Amount = "1.001";
        Assert.Throws<ArgumentException>(() => draft.Hours());
        draft.Amount = "1,000";
        Assert.Throws<ArgumentException>(() => draft.Hours());
    }

    [Fact]
    public void CsvCountsOnlyLeavesAndKeepsNamesSafe()
    {
        var ws = new Workspace();
        var draft = WbsDraft.Create(ws);
        draft.Subject = "=1+2";
        var built = Wbs.Generate(WbsDraft.Input(ws),draft.Read());
        var csv = WbsOutput.Csv(built,ws.Names);
        var lines = csv.Split("\r\n",StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(7,lines.Length);
        Assert.Contains("'=1+2",lines[1]);
        Assert.DoesNotContain("係数",csv);
        Assert.Equal(80m,built.Lines.Sum(l => l.Standard));
        Assert.DoesNotContain("80",lines[1]);
        Assert.Throws<InvalidOperationException>(() => WbsOutput.Batch(built));
        Assert.Equal(2,ws.Plan.Projects.Length);
    }

    [Fact]
    public void TemplateCanBeReusedWithoutAssigneesOverridesOrProjectData()
    {
        var draft = WbsDraft.Create(new Workspace());
        draft.Rows[4].Previous = "2、4";
        draft.SaveTemplate(path);
        var json = File.ReadAllText(path);
        foreach (var key in new[] {"Factor","Worker","Subject","Project","Start","Amount","Address","Key"})
            Assert.DoesNotContain(key,json,StringComparison.OrdinalIgnoreCase);
        var other = WbsDraft.Create(new Workspace(true));
        other.Subject = "別案件";
        other.LoadTemplate(path);
        Assert.Equal("別案件",other.Subject);
        Assert.Equal("2,4",other.Rows[4].Previous);
        Assert.All(other.Rows,r => { Assert.Null(r.Worker); Assert.Empty(r.Factor); });
        Assert.Equal(100,other.Read().Phases.Sum(p => p.Percent));
        File.WriteAllText(path,"""{"Version":1,"Stages":[null]}""");
        Assert.Throws<InvalidDataException>(() => other.LoadTemplate(path));
        Assert.Equal(5,other.Rows.Count);
    }

    [Fact]
    public async Task OnlyASingleBlankTargetIsExemptFromMissingWork()
    {
        var current = new RemoteSync();
        Assert.True(await current.RefreshAsync(RedmineFixture.Settings,"test-key",default,new RedmineFixture(),RedmineFixture.At));
        var data = current.Current!.Remote!.Data with { Issues=[], Relations=[], Entries=[] };
        var options = RedmineFixture.Settings.Parse(RedmineFixture.At).Options;
        var info = current.Current.Remote with { Data=data,Warnings=[new("NoTasks","空")] };
        var import = RedmineMapper.Map(data,options);
        var empty = new Workspace(info,import,null,1);
        Assert.Null(WbsOutput.Hold(empty,"12"));
        Assert.NotNull(empty.Hold);
        Assert.NotNull(WbsOutput.Hold(empty,"25"));
        Assert.NotNull(WbsOutput.Hold(new Workspace(info with { Warnings=[new("Attendance","未確認")] },import,null,1),"12"));
        Assert.NotNull(WbsOutput.Hold(new Workspace(info with { Warnings=[..info.Warnings,new("NoTasks","空2")] },import,null,1),"12"));
        var draft = WbsDraft.Create(empty);
        Assert.Empty(draft.Amount);
        draft.Amount = "80";
        draft.Subject = "新規画面";
        foreach (var row in draft.Rows)
        {
            row.Worker=1; row.Factor="1"; row.Tracker="4";
        }
        var result = Wbs.Generate(WbsDraft.Input(empty),draft.Read());
        var batch = WbsOutput.Batch(result,8);
        Assert.Equal(12,batch.ProjectId);
        Assert.Equal(8,batch.StandardFieldId);
        Assert.All(batch.Issues,i => Assert.Equal("4",i.Skill));
        Assert.Equal("新規画面 / 01 調査",batch.Issues[0].Subject);
        Assert.Equal(4,batch.Issues.Sum(i => i.Predecessors.Length));
        empty.Invalidate();
        Assert.NotNull(WbsOutput.Hold(empty,"12"));
    }

    [Fact]
    public void ExistingProjectDoesNotInheritTheEmptyDemoProject()
    {
        var ws = new Workspace();
        var draft = WbsDraft.Create(ws);
        draft.ProjectId = "A";
        var built = Wbs.Generate(WbsDraft.Input(ws,draft.ProjectId),draft.Read());
        Assert.Equal(2,built.After.Projects.Count);
        Assert.Equal(8,built.After.Works.Count);
        Assert.True(built.Before.Feasible && built.After.Feasible);
    }

    [Fact]
    public void ReceiptContainsIdsOnlyEvenAfterPartialFailure()
    {
        var receipt = new WbsReceipt(false,true,12,new(){{1,13}},0,"private-error");
        WbsOutput.SaveReceipt(path,3,receipt);
        var content = File.ReadAllText(path);
        Assert.DoesNotContain("private-error",content);
        Assert.Contains("13",content);
        Assert.Throws<IOException>(() => WbsOutput.SaveReceipt(path,3,receipt));
    }
}
