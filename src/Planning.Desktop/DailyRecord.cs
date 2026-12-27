using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Planning.Redmine;

namespace Planning.Desktop;

// An observation, not an editable plan. Keep numeric IDs and values only.
// In particular do not serialize a Workspace, RedmineData or credentials.
internal sealed record DayFields(int Worker, DateOnly? Start, DateOnly? Due, decimal? Hours);
internal sealed record DayDependency(int From, int Delay, bool FinishOnly);
internal sealed record DayTicket(int Id, DayFields Registered, int? Status, int? Priority, int? Progress,
    decimal? Standard, decimal Actual, decimal? Remaining, DateOnly? ForecastStart, DateOnly? Finish,
    bool Closed, State State, DayDependency[] Predecessors, DayFields? Target);
internal sealed record DayProject(string Id, DateOnly? Deadline, DateOnly? Finish, decimal Actual,
    decimal? Total, DayTicket[] Tickets)
{
    [JsonIgnore] internal decimal OtherActual => Actual - Tickets.Sum(t => t.Actual);
    [JsonIgnore] internal bool Closed => Tickets.Length > 0 && Tickets.All(t => t.Closed);
}
internal sealed record DayRecord(int Version, string Source, DateTimeOffset AsOf, int[] Workers, DayProject[] Projects);

internal static class DailyRecord
{
    private const int MaxBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, WriteIndented = true
    };

    internal static DayRecord Capture(Workspace ws)
    {
        if (ws.Stale || ws.Hold != null)
            throw new InvalidOperationException("再同期し、取得時の確認事項を解消してください。");
        return Observation(ws);
    }

    // The last successful workspace is marked stale before the next sync runs.
    // It may still supply the baseline, but cannot be used for current output.
    internal static DayRecord Observation(Workspace ws) =>
        Create(ws.CurrentInput, ws.Normal, ws.Remote, ws.Selected.Result);

    internal static DayRecord Create(Plan input, Result normal, ImportInfo? remote, Result? selected)
    {
        string source = remote == null ? "sample" : WriteBack.ServerId(new Uri(remote.Server));
        var intended = new Dictionary<int,DayFields>();
        if (normal.Feasible && selected is { Feasible: true, Changes.Length: > 0 } &&
            !selected.Works.Values.Any(t => t.State == State.Conditional))
        {
            try
            {
                foreach (var transfer in Planner.Compare(input, normal, selected).Transfers)
                {
                    if (normal.Works[transfer.WorkId].Work.Estimate.Completed) continue;
                    intended[transfer.WorkId] = new(transfer.ToWorker, transfer.Start, transfer.Due, transfer.Hours ?? transfer.OldHours);
                }
            }
            catch (InvalidOperationException) { intended.Clear(); } // no transferable candidate
        }
        var issues = remote?.Data.Issues.ToDictionary(i => i.Id);
        var links = input.Links.ToLookup(l => l.After);
        var groups = normal.Works.Values.ToLookup(w => w.Work.ProjectId);
        var projects = new List<DayProject>();
        foreach (var p in input.Projects)
        {
            var rows = groups[p.Id].OrderBy(w => w.Work.Id).Select(w =>
            {
                var task = w.Work;
                var issue = issues?.GetValueOrDefault(task.Id);
                var fields = issue == null ? new DayFields(task.WorkerId, task.Start, task.Due, task.Estimate.Planned) :
                    new DayFields(issue.WorkerId ?? 0, issue.Start, issue.Due, issue.Planned);
                var target = intended.GetValueOrDefault(task.Id);
                return new DayTicket(task.Id, fields, issue?.StatusId, issue?.PriorityId,
                    issue == null ? task.Estimate.Progress : issue.Progress, task.Estimate.Standard, w.Effort.Actual,
                    w.Effort.Remaining + w.Effort.Support, w.Start, w.Finish, task.Estimate.Completed, w.State,
                    links[task.Id].Select(l => new DayDependency(l.Before,l.Delay,l.FinishOnly))
                        .OrderBy(l => l.From).ThenBy(l => l.Delay).ThenBy(l => l.FinishOnly).ToArray(),
                    target == fields ? null : target);
            }).ToArray();
            var actual = remote == null ? rows.Sum(t => t.Actual) :
                remote.ActualByProject.GetValueOrDefault(int.Parse(p.Id, CultureInfo.InvariantCulture));
            decimal? total = rows.Length == 0 || rows.Any(t => t.Remaining == null) ? null : actual + rows.Sum(t => t.Remaining);
            projects.Add(new(p.Id,p.Deadline,normal.Projects[p.Id].Finish,actual,total,rows));
        }
        return new(1,source,remote?.Finished ?? input.Basis.AsOf,
            input.Workers.Select(w => w.Id).Order().ToArray(),projects.ToArray());
    }

    public static void Save(DayRecord record, string path)
    {
        Validate(record);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("日次記録が大きすぎます。");
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, false);
        }
        finally { File.Delete(temp); }
    }

    public static DayRecord Load(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > MaxBytes) throw new InvalidDataException("日次記録が大きすぎます。");
            var value = JsonSerializer.Deserialize<DayRecord>(file,Json) ?? throw new InvalidDataException("日次記録が空です。");
            Validate(value);
            return value;
        }
        catch (JsonException) { throw new InvalidDataException("Replanの日次記録（*.daily.json）を選んでください。"); }
    }

    private static void Validate(DayRecord snapshot)
    {
        if (snapshot.Version != 1 || snapshot.Source is not { Length: 64 } || !snapshot.Source.All(Uri.IsHexDigit) ||
            snapshot.AsOf == default || snapshot.Projects.Length == 0 || snapshot.Workers.Any(id => id <= 0) ||
            snapshot.Workers.Distinct().Count() != snapshot.Workers.Length)
            throw new InvalidDataException("日次記録の版・接続先・担当者を確認してください。");
        var ids = new HashSet<int>();
        var projects = new HashSet<int>();
        static bool Valid(DayFields f) => f is { Worker: >= 0, Hours: null or >= 0 };
        foreach (var p in snapshot.Projects)
        {
            if (p == null || !int.TryParse(p.Id, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                id <= 0 || p.Id != id.ToString(CultureInfo.InvariantCulture) || !projects.Add(id) || p.Actual < 0 ||
                p.Total < p.Actual || p.Tickets.Any(t => t == null || t.Id <= 0 || !ids.Add(t.Id) || !Valid(t.Registered) ||
                    t.Target != null && !Valid(t.Target) || !Enum.IsDefined(t.State) || t.Actual < 0 || t.Remaining < 0 ||
                    t.Progress is < 0 or > 100 || t.Predecessors.Any(l => l == null || l.From <= 0 || l.Delay < 0)))
                throw new InvalidDataException("日次記録の案件ID・チケット・工数を確認してください。");
            try
            {
                decimal? total = p.Tickets.Length == 0 || p.Tickets.Any(t => t.Remaining == null)
                    ? null : p.Actual + p.Tickets.Sum(t => t.Remaining);
                if (p.OtherActual < 0 || p.Total != total)
                    throw new InvalidDataException("日次記録の実績・残工数と総工数が一致しません。");
            }
            catch (OverflowException) { throw new InvalidDataException("日次記録の工数が大きすぎます。"); }
        }
    }
}
