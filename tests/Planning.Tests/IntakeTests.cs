using Planning.Desktop;
using Planning.Examples;
using Xunit;

namespace Planning.Tests;

public class IntakeTests
{
    private static Workspace Sample()
    {
        var ws=new Workspace();
        ws.Revise(Samples.WbsExample());
        return ws;
    }

    [Fact]
    public void MultiPhaseAddsProjectOnlyOnCommitAndSurvivesNextTicket()
    {
        var ws=Sample();
        var before=ws.Normal;
        var draft=WbsDraft.IntakeForm(ws,false,null,Samples.Day(3));
        var preview=Wbs.Generate(draft.TargetPlan(ws),draft.Read());
        Assert.Same(before,ws.Normal);
        Assert.Equal(2,ws.Plan.Projects.Length);
        Assert.Equal(73m,preview.Lines.Sum(l=>l.Planned));
        Assert.Equal(0,WbsOutput.Batch(preview).ProjectId);
        Assert.Equal(Samples.Day(22),preview.After.Projects[draft.ProjectId].Finish);
        ws.Revise(WbsDraft.LocalAddition(ws,preview));
        Assert.Throws<InvalidOperationException>(() => WbsDraft.LocalAddition(ws,preview));
        Assert.Throws<ArgumentException>(() => draft.TargetPlan(ws));
        var follow=WbsDraft.IntakeForm(ws,true,draft.ProjectName,Samples.Day(3));
        var ticket=Wbs.Generate(follow.TargetPlan(ws),follow.Read());
        ws.Revise(WbsDraft.LocalAddition(ws,ticket));
        Assert.Equal(3,ws.Plan.Projects.Length);
        Assert.Equal(6,ws.Plan.Works.Count(w=>w.ProjectId==draft.ProjectName));
        Assert.Single(ws.Plan.Works,w=>w.Urgent);
        Assert.Equal(5,ws.Plan.Links.Length);
    }

    [Fact]
    public void UrgentSingleRetainsSubjectAndRequiresExplicitPriority()
    {
        var ws=Sample();
        var draft=WbsDraft.IntakeForm(ws,true,null,Samples.Day(3));
        draft.ProjectName="決済対応";
        draft.Rows[0].Worker=1;
        draft.Rows[0].Factor="1";
        draft.Amount="6";
        var result=Wbs.Generate(draft.TargetPlan(ws),draft.Read());
        var task=result.After.Works[result.Lines[0].WorkId];
        Assert.True(task.Work.Urgent);
        Assert.Equal(6m,task.Work.Estimate.Planned);
        Assert.Equal(Samples.Day(3),task.Finish);
        Assert.True(result.After.Works[101].Finish > result.Before.Works[101].Finish);
        Assert.Throws<InvalidOperationException>(() => WbsOutput.Batch(result));
        var batch=WbsOutput.Batch(result,urgentPriorityId:8);
        Assert.Equal(8,batch.UrgentPriorityId);
        Assert.True(batch.Single);
        Assert.Equal(batch.Subject,Assert.Single(batch.Issues).Subject);
        var csv=WbsOutput.Csv(result,ws.Names);
        Assert.Equal(2,csv.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("単票",csv);
    }

    [Fact]
    public void ExistingProjectKeepsAgreedDateAndOrdinaryTasksAreNotUrgent()
    {
        var ws=Sample();
        var draft=WbsDraft.IntakeForm(ws,false,"A",Samples.Day(3));
        draft.Deadline="2027-12-31";
        var plan=draft.TargetPlan(ws);
        var preview=Wbs.Generate(plan,draft.Read());
        Assert.Equal(Samples.Day(9),plan.Projects.Single(p=>p.Id=="A").Deadline);
        Assert.All(preview.Lines,l=>Assert.False(preview.After.Works[l.WorkId].Work.Urgent));
        Assert.Equal(2,preview.ScheduledPlan!.Projects.Length);
        Assert.Throws<ArgumentException>(()=>Wbs.Generate(plan,draft.Read() with { Single=true }));
    }

    [Fact]
    public void AddsOnlyToMatchingServerAndResetsAttendanceConfirmation()
    {
        var original=RedmineFixture.Settings;
        Assert.Same(original,original.WithCreatedProject("https://another.invalid",42,null));
        Assert.Same(original,original.WithCreatedProject(original.Address,12,null));
        var extended=original.WithCreatedProject(original.Address,42,Samples.Day(18));
        var parsed=extended.Parse(RedmineFixture.At);
        Assert.False(extended.Confirmed);
        Assert.Equal([12,42],parsed.Scope.ProjectIds);
        Assert.Equal(Samples.Day(18),parsed.Options.Deadlines![42]);
        Assert.Equal(Samples.Day(5),parsed.Options.Deadlines[12]);
    }
}
