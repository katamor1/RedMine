using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Planning.Redmine;

namespace Planning.Desktop;

// Names are scoped to the selected data set. Numeric IDs can coincide with sample IDs.
public sealed class DisplayNames
{
    private readonly Dictionary<string, string>? projects;
    private readonly Dictionary<int, string>? issues, workers;
    private Dictionary<int,string> localTitles = [];
    internal void SetLocalTitles(Plan plan) => localTitles = plan.Works.Where(w => !string.IsNullOrWhiteSpace(w.LocalTitle))
        .ToDictionary(w => w.Id,w => Clean(w.LocalTitle!));
    internal readonly Dictionary<string, decimal> OtherActual = [];

    internal DisplayNames(RedmineData? data = null, ImportResult? import = null)
    {
        if (data == null) return;
        projects = data.Projects.ToDictionary(p => p.Id.ToString(CultureInfo.InvariantCulture), p => Clean(p.Name));
        issues = data.Issues.ToDictionary(i => i.Id, i => Clean(i.Subject));
        workers = data.Issues.Where(i => i.WorkerId.HasValue && !string.IsNullOrWhiteSpace(i.WorkerName))
            .GroupBy(i => i.WorkerId!.Value).ToDictionary(g => g.Key, g => Clean(g.First().WorkerName!));
        if (import == null) return;
        foreach (var (id, actual) in import.ActualByProject)
        {
            var key = id.ToString(CultureInfo.InvariantCulture);
            var assigned = import.Plan.Works.Where(w => w.ProjectId == key)
                .Sum(w => w.Estimate.Entries?.Sum(e => e.Hours) ?? 0);
            OtherActual[key] = actual - assigned;
        }
    }
    private static string Clean(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
    public string Project(string id) => projects == null ? Labels.Project(id) : projects.GetValueOrDefault(id, id);
    public string Worker(int id) => workers == null ? Labels.Worker(id) :
        id <= 0 ? "未割当" : workers.GetValueOrDefault(id, $"ユーザー #{id}");
    public string Work(int id) => issues == null ? localTitles.GetValueOrDefault(id,Labels.Work(id)) :
        issues.GetValueOrDefault(id, $"チケット #{id}");
}

internal sealed record ImportInfo(string Server, DateTimeOffset Started, DateTimeOffset Finished,
    RedmineData Data, Diagnostic[] Warnings, IReadOnlyDictionary<int, decimal> ActualByProject, ReadScope? Scope = null,
    int? StandardFieldId = null, int? SkillFieldId = null, int? UrgentPriorityId = null);

public sealed partial class Workspace
{
    internal ImportInfo? Remote { get; }
    // Independent of view.Previous, which advances when editing local assumptions.
    internal DayRecord? LastSync { get; }
    internal DayRecord? DailyBaseline => Remote != null ? LastSync :
        view.Prior != null && Previous != null ? DailyRecord.Create(view.Prior,Previous,null,null) : null;
    private readonly Worker[]? originalWorkers;
    internal Worker[] OriginalWorkers => originalWorkers ?? (Urgent ? Planning.Examples.Samples.Urgent() : Planning.Examples.Samples.Standard()).Workers;
    internal Plan CurrentInput => view.Input;
    internal DisplayNames Names { get; } = new();
    internal bool Stale { get; private set; }
    internal void Invalidate() => Stale = true;
    internal string? Hold => Stale ? "取得結果は参照専用です。再同期してください。" :
        Remote?.Warnings.Length > 0 ? "取得データに確認事項があります。設定・診断をご覧ください。" : null;
    internal Report CreateReport()
    {
        Compare();
        return new Report(view.Input, Normal, Selected.Result, Selected.Name, Names);
    }
    private void RequireCurrent()
    {
        if (Stale) throw new InvalidOperationException(Hold);
    }

    internal Workspace(ImportInfo info, ImportResult import, Workspace? previous, int snapshot)
    {
        Remote = info;
        originalWorkers = import.Plan.Workers;
        Names = new DisplayNames(info.Data, import);
        view = Imported(import.Plan, previous, snapshot, false);
        LastSync = previous?.Remote?.Warnings.Length == 0 ? DailyRecord.Observation(previous) : previous?.LastSync;
    }

    private static View Imported(Plan plan, Workspace? previous, int snapshot, bool local)
    {
        var prior = previous?.view.Input;
        if (!local && prior != null)
        {
            // Keep a personal confirmation only when the work and assignee still match.
            var old = prior.Works.ToDictionary(w => w.Id);
            var next = plan.Works.Select(w =>
            {
                if (!old.TryGetValue(w.Id, out var past)) return w;
                var same = w.ProjectId == past.ProjectId && w.Skill == past.Skill &&
                    w.WorkerId == past.WorkerId && !past.Estimate.Completed && !w.Estimate.Completed;
                return w with
                {
                    Estimate = w.Estimate with
                    {
                        Confirmation = same ? past.Estimate.Confirmation : null,
                        Revision = same ? past.Estimate.Revision : w.Estimate.Revision
                    }
                };
            }).ToArray();
            plan = WorkforceFile.Carry(previous!, plan with { Works = next });
        }
        var session = PlanSession.StartAfter(snapshot - 1, local ? null : prior);
        var normal = session.Sync(() => plan, plan.Basis.AsOf);
        var scenarios = new List<Scenario> { new(DefaultName, normal, true) };
        if (local)
            foreach (var draft in previous!.Custom()) Calculate(session, scenarios, draft, false);
        var selected = local ? Find(scenarios, previous!.Selected.Name) : scenarios[0];
        return new(false, session.History[0].Input, prior, previous?.Normal, session, scenarios, selected,
            previous?.Selected.Result == previous?.Normal ? null : previous?.Selected);
    }
}

// Holds no API key or HTTP client. Only a matching server, user and scope may
// inherit history. The key fingerprint is kept in this process only.
internal sealed class RemoteSync
{
    private string? identity;
    private int sequence, busy;
    internal Workspace? Current { get; private set; }
    internal string? Failure { get; private set; }
    internal DateTimeOffset? Started { get; private set; }
    internal DateTimeOffset? Finished { get; private set; }
    internal static DateTimeOffset Now() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));

    internal async Task<bool> RefreshAsync(ConnectionSettings settings, string apiKey, CancellationToken token,
        HttpMessageHandler? handler = null, DateTimeOffset? clock = null)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0)
            throw new InvalidOperationException("同期中です。");
        Current?.Invalidate();
        Failure = null;
        Started = clock ?? Now();
        Finished = null;
        try
        {
            var (root, scope, _) = settings.Parse(Started.Value);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
            var key = root.AbsoluteUri.TrimEnd('/') + "|" + fingerprint + "|" + string.Join(",", scope.ProjectIds);
            var previous = identity == key ? Current : null;
            if (previous == null) Current = null;
            using var reader = new RedmineReader(root, apiKey, handler);
            var data = await reader.ReadAsync(scope, token).ConfigureAwait(false);
            var end = clock ?? Now();
            var next = await Task.Run(() =>
            {
                var options = settings.Parse(end).Options;
                var import = RedmineMapper.Map(data, options);
                var warnings = import.Warnings.ToList();
                foreach (var p in import.Plan.Projects.Where(p => !import.Plan.Works.Any(w => w.ProjectId == p.Id)))
                    warnings.Add(new Diagnostic("NoTasks", $"案件 {p.Id} に集計可能なチケットがありません。取得権限と取消設定を確認してください。"));
                foreach (var id in (options.StartedStatuses ?? []).Concat(options.CancelledStatuses ?? []).Except(data.Statuses.Select(s => s.Id)))
                    warnings.Add(new Diagnostic("MissingStatus", $"指定したステータスID {id} を取得できません。設定を確認してください。"));
                foreach (var status in data.Statuses.Where(s => s.Closed && options.StartedStatuses!.Contains(s.Id)))
                    warnings.Add(new Diagnostic("ClosedStatus", $"終了ステータスID {status.Id} が作業中に指定されています。"));
                if (!settings.Confirmed)
                    warnings.Add(new Diagnostic("Attendance", "対象案件、個人IDと勤務枠を確認し、連携画面でチェックして再同期してください。"));
                var info = new ImportInfo(root.GetLeftPart(UriPartial.Path), Started.Value, end, data,
                    warnings.ToArray(), import.ActualByProject, scope, options.StandardFieldId, options.SkillFieldId,
                    options.UrgentPriorityId);
                return new Workspace(info, import, previous, checked(sequence + 1));
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Current = next;
            identity = key;
            sequence++;
            return true;
        }
        catch (OperationCanceledException) { Failure = "同期を中止しました。"; }
        catch (InvalidDataException ex) { Failure = ex.Message; }
        catch (ArgumentException) { Failure = "接続情報、ID、取得したデータの形式を確認してください。"; }
        catch (Exception) { Failure = "同期または再計算に失敗しました。設定とRedmineのデータをご確認ください。"; }
        finally
        {
            Finished = clock ?? Now();
            Volatile.Write(ref busy, 0);
        }
        return false;
    }
}
