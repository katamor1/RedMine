using System.Text.Json.Nodes;
using Planning.Desktop;
using Xunit;
using static Planning.Examples.Samples;

namespace Planning.Tests;

public class WorkspaceTests
{
    [Fact]
    public void StandardStartsWithNormalAndSixReproducibleAlternatives()
    {
        var workspace = new Workspace();
        Assert.False(workspace.Urgent);
        Assert.Same(workspace.Normal, workspace.Selected.Result);
        Assert.Equal(20m, workspace.Previous!.Works[101].Effort.Remaining);
        Assert.Equal(Day(9), workspace.Previous.Projects["A"].Finish);
        Assert.Equal(new[] { "通常勤務", "Bの作業を移動", "平日残業", "休日勤務", "休日勤務＋振替", "途中交代", "レビュー前倒し" },
            workspace.Scenarios.Select(s => s.Name));
        Assert.All(workspace.Scenarios, item => Assert.True(item.Preset));
        Assert.Equal(new DateOnly?[] { Day(10), Day(9), Day(9), Day(9), Day(10), Day(9), Day(8) },
            workspace.Scenarios.Select(s => s.Result.Projects["A"].Finish));
        workspace.Select("Bの作業を移動");
        Assert.Equal(201, Assert.Single(workspace.Compare().Transfers).WorkId);
        workspace.Select("平日残業");
        Assert.NotEmpty(workspace.Compare().Conditions);
        workspace.Select("途中交代");
        Assert.Equal(2, workspace.Selected.Result.Works[101].Work.WorkerId);
        Assert.Equal(1, workspace.Normal.Works[101].Work.WorkerId);
    }

    [Fact]
    public void ResetReplacesTheWholeExampleIncludingCustomScenariosAndPrevious()
    {
        var workspace = new Workspace();
        workspace.Add("別案", MoveB());
        workspace.Reset(true);
        Assert.True(workspace.Urgent);
        Assert.Null(workspace.Previous);
        Assert.Equal("通常勤務", workspace.Selected.Name);
        Assert.Equal(new[] { "通常勤務", "割り込み受入", "レビュー代行" }, workspace.Scenarios.Select(s => s.Name));
        Assert.Equal(new DateOnly?[] { Day(4), Day(9), Day(8) },
            workspace.Scenarios.Select(s => s.Result.Projects["X"].Finish));
        Assert.All(workspace.Scenarios, s => Assert.Equal(Day(5), s.Result.Projects["Y"].Finish));
        workspace.Reset(false);
        Assert.NotNull(workspace.Previous);
        Assert.DoesNotContain(workspace.Scenarios, s => !s.Preset);
    }

    [Fact]
    public void CustomScenarioIsSelectedAndCanBeRemovedWithoutChangingNormal()
    {
        var workspace = new Workspace();
        var normal = workspace.Normal;
        workspace.Add("  変更案  ", MoveB(), new RequestDate("A", Day(8)));
        Assert.Equal("変更案", workspace.Selected.Name);
        Assert.False(workspace.Selected.Preset);
        Assert.Equal(1, workspace.Selected.Result.Projects["A"].RequestedLateDays);
        Assert.Throws<ArgumentException>(() => workspace.Add("変更案", MoveB()));
        Assert.Throws<ArgumentException>(() => workspace.Add("通常勤務", MoveB()));
        Assert.ThrowsAny<ArgumentException>(() => workspace.Add(" ", MoveB()));
        Assert.Throws<InvalidOperationException>(() => workspace.Remove("通常勤務"));
        Assert.Throws<ArgumentException>(() => workspace.Select("不明"));
        Assert.Equal("変更案", workspace.Selected.Name);
        workspace.Remove("変更案");
        Assert.Same(normal, workspace.Selected.Result);
        Assert.DoesNotContain(workspace.Scenarios, s => !s.Preset);
    }

    [Fact]
    public void RevisionRecalculatesEveryScenarioAndRetainsOnlyTheLastNormalForComparison()
    {
        var workspace = new Workspace();
        workspace.Add("前倒し確認", new Advance(102, Day(8)));
        var normal = workspace.Normal;
        var old = workspace.Scenarios.ToArray();
        var edit = workspace.Plan;
        var estimate = edit.Works[0].Estimate;
        edit.Works[0] = edit.Works[0] with
        {
            Estimate = estimate with { Confirmation = estimate.Confirmation! with { Hours = 14 } }
        };
        Assert.Equal(24m, workspace.Plan.Works[0].Estimate.Confirmation!.Hours);
        workspace.Revise(edit);
        Assert.Same(normal, workspace.Previous);
        Assert.Equal(14m, workspace.Normal.Works[101].Effort.Remaining);
        Assert.Equal("前倒し確認", workspace.Selected.Name);
        Assert.Equal(Day(8), workspace.Selected.Result.Projects["A"].Finish);
        Assert.Equal(normal.Basis.Local + 1, workspace.Plan.Basis.Local);
        Assert.Equal(normal.Basis.Snapshot, workspace.Plan.Basis.Snapshot);
        Assert.All(workspace.Scenarios, s =>
        {
            Assert.Equal(workspace.Normal.Basis, s.Result.Basis);
            Assert.NotSame(old.Single(item => item.Name == s.Name).Result, s.Result);
        });
        Assert.Throws<InvalidOperationException>(() => workspace.Revise(edit));
        var confirmed = workspace.Normal;
        var leave = workspace.Plan;
        leave.Workers[2] = leave.Workers[2] with { Unavailable = FullDay(8) };
        workspace.Revise(leave);
        Assert.Same(confirmed, workspace.Previous);
        Assert.Equal(Day(9), workspace.Selected.Result.Projects["A"].Finish);
        Assert.Empty(workspace.Compare().Transfers);
    }

    [Fact]
    public void ProposalThatResolvesAConflictCannotBeComparedToAnInvalidBaseline()
    {
        var workspace = new Workspace();
        var plan = workspace.Plan;
        // Block the reservation, leaving enough capacity for the moved case
        // to reach the last available review on Feb 10.
        plan.Workers[0] = plan.Workers[0] with { Unavailable = [Slot(4, 9, 10)] };
        workspace.Revise(plan);
        workspace.Select("Bの作業を移動");
        Assert.False(workspace.Normal.Feasible);
        Assert.True(workspace.Selected.Result.Feasible);
        Assert.Throws<InvalidOperationException>(() => workspace.Compare());
    }

    [Fact]
    public void SavedPreviousSelectionIsReadOnlyAndUsesTheOriginalInputs()
    {
        var path = Path.GetTempFileName();
        try
        {
            var workspace = new Workspace();
            workspace.Add("移動案", MoveB());
            var edit = workspace.Plan;
            edit.Workers[0] = edit.Workers[0] with { Unavailable = FullDay(9) };
            workspace.Revise(edit);
            workspace.Save(path);
            var restored = Workspace.Load(path);
            var old = Assert.IsType<Scenario>(restored.PreviousSelection);
            Assert.Equal("移動案", old.Name);
            Assert.Equal(Day(9), old.Result.Projects["B"].Finish);
            Assert.NotEqual(restored.Normal.Basis, old.Result.Basis);
            Assert.False(restored.Selected.Result.Feasible);
            Assert.Throws<InvalidOperationException>(() => restored.Compare());
            Assert.Throws<InvalidOperationException>(() => new Report(restored.Plan, restored.Normal, old.Result, old.Name));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FixedBookingBlocksPreviouslyFeasibleOutputAndInvalidEditDoesNotPublish()
    {
        var workspace = new Workspace();
        workspace.Select("Bの作業を移動");
        Assert.Single(workspace.Compare().Transfers);
        var edit = workspace.Plan;
        edit.Bookings[^1] = edit.Bookings[^1] with { Kind = BookingKind.Fixed };
        workspace.Revise(edit);
        Assert.Equal(edit.Basis.Reservations + 1, workspace.Normal.Basis.Reservations);
        Assert.Throws<InvalidOperationException>(() => workspace.Compare());
        var current = workspace.Selected;
        Assert.Throws<InvalidDataException>(() => workspace.Revise(workspace.Plan with { Projects = [] }));
        Assert.Same(current, workspace.Selected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveAndLoadReconstructCurrentAndPreviousPlansAndSelectedCustomOperations(bool urgent)
    {
        var path = Path.GetTempFileName();
        try
        {
            var workspace = new Workspace(urgent);
            workspace.Save(path);
            Assert.Equal("通常勤務", Workspace.Load(path).Selected.Name);
            var edit = workspace.Plan;
            edit.Workers[0] = edit.Workers[0] with { Unavailable = FullDay(12) };
            workspace.Revise(edit);
            if (urgent) workspace.Add("緊急対応", Rush(), new Reassign(302, 4, 6));
            else
            {
                workspace.Add("追加勤務", new Extra(1, [Slot(3, 16, 18)], Approved: true));
                workspace.Add("交代", new Handover(101, 2, 18, 1, 2, 3, Authorized: true));
                workspace.Add("前倒し", new SetRemaining(101, 14), new Advance(102, Day(8)));
                workspace.Add("予約変更", MoveB(), new RequestDate("A", Day(8)), new Reprioritize("B", 3, 1));
            }
            workspace.Save(path);
            Assert.DoesNotContain("Allocations", File.ReadAllText(path));
            var restored = Workspace.Load(path);
            Assert.Equal(urgent, restored.Urgent);
            Assert.Equal(workspace.Normal.Basis, restored.Normal.Basis);
            Assert.Equal(workspace.Previous!.Basis, restored.Previous!.Basis);
            Assert.Equal(FullDay(12), restored.Plan.Workers[0].Unavailable);
            Assert.Equal(workspace.Selected.Name, restored.Selected.Name);
            Assert.Equal(workspace.Scenarios.Select(s => s.Name), restored.Scenarios.Select(s => s.Name));
            Assert.Equal(workspace.Compare().Summary, restored.Compare().Summary);
            Assert.Equal(workspace.Compare().TransferCsv(), restored.Compare().TransferCsv());
            Assert.Equal(workspace.Selected.Result.Allocations, restored.Selected.Result.Allocations);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadRejectsUnrecognizedSchemaNamesReferencesAndOperationTypes()
    {
        var path = Path.GetTempFileName();
        try
        {
            var workspace = new Workspace();
            workspace.Add("独自", MoveB());
            workspace.Save(path);
            var saved = File.ReadAllText(path);
            void Reject(Action<JsonNode> edit)
            {
                var document = JsonNode.Parse(saved)!;
                edit(document);
                File.WriteAllText(path, document.ToJsonString());
                Assert.Throws<InvalidDataException>(() => Workspace.Load(path));
            }
            Reject(d => d["Version"] = 99);
            Reject(d => d["Selected"] = "存在しない案");
            Reject(d => d["Custom"]![0]!["Name"] = "通常勤務");
            Reject(d => d["Custom"]![0]!["Changes"]![0]!["$type"] = "unknown");
            Reject(d => d["Plan"]!["Bookings"]![0]!["WorkId"] = 999);
            Reject(d => d["Plan"]!["Workers"]![0] = null);
            File.WriteAllText(path, "{");
            Assert.Throws<InvalidDataException>(() => Workspace.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LockedWindowsDestinationLeavesTheOriginalReadableAndNoTemporaryFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "計画.json");
        try
        {
            var workspace = new Workspace();
            workspace.Save(path);
            workspace.Select("途中交代");
            using (File.OpenRead(path))
            {
                // Windows may report a sharing violation or denied replacement.
                var error = Record.Exception(() => workspace.Save(path));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            }
            Assert.Equal("通常勤務", Workspace.Load(path).Selected.Name);
            Assert.Single(folder.GetFiles());
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }
}
