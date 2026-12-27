using System.Globalization;

namespace Planning;

public sealed record Impact(string ProjectId, DateOnly? Before, DateOnly? After, DateOnly? Deadline);
public sealed record Transfer(int WorkId, int FromWorker, int ToWorker, DateOnly? OldStart, DateOnly? Start,
    DateOnly? OldDue, DateOnly? Due, decimal? OldHours, decimal? Hours, string Check);
public sealed record Comparison(Impact[] Impacts, Transfer[] Transfers, string[] Conditions)
{
    public string Summary => string.Join(Environment.NewLine,
        Impacts.Select(i => $"{i.ProjectId} 通常 {Date(i.Before)} → 変更案 {Date(i.After)}（納期 {Date(i.Deadline)}）")
            .Concat(Conditions));

    public string ImpactCsv() => Csv("案件,通常完了,変更後完了,納期,確認事項",
        Impacts.Select(i => new[] { i.ProjectId, Date(i.Before), Date(i.After), Date(i.Deadline), string.Join(" / ", Conditions) }));

    public string TransferCsv() => Csv("チケット,旧担当,新担当,旧開始,新開始,旧期日,新期日,旧予定時間,新予定時間,確認事項",
        Transfers.Select(t => new[] { t.WorkId.ToString(), t.FromWorker.ToString(), t.ToWorker.ToString(),
            Date(t.OldStart), Date(t.Start), Date(t.OldDue), Date(t.Due),
            t.OldHours?.ToString(CultureInfo.InvariantCulture) ?? "", t.Hours?.ToString(CultureInfo.InvariantCulture) ?? "",
            string.Join(" / ", Conditions.Append(t.Check).Where(c => c.Length > 0)) }));

    private static string Date(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
    private static string Csv(string header, IEnumerable<string[]> rows)
    {
        static string Safe(string value)
        {
            if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return string.Join("\r\n", rows.Select(row => string.Join(",", row.Select(Safe))).Prepend(header)) + "\r\n";
    }
}

public static partial class Planner
{
    public static Comparison Compare(Plan plan, Result normal, Result proposal)
    {
        if (normal.Basis != plan.Basis || proposal.Basis != plan.Basis || normal.Changes.Length != 0 ||
            !normal.Basis.AsOf.EqualsExact(proposal.Basis.AsOf) || !proposal.Feasible)
            throw new InvalidOperationException("同じ基準の通常案と成立する候補を指定してください。");

        var original = plan.Works.ToDictionary(w => w.Id);
        var conditions = new List<string>();
        if (proposal.Projects.Values.Any(p => p.State == State.Conditional)) conditions.Add("追加勤務の承認が必要");
        var impacts = proposal.Projects.Values.Select(p => new Impact(p.Id,
            normal.Projects.GetValueOrDefault(p.Id)?.Finish, p.Finish,
            plan.Projects.FirstOrDefault(s => s.Id == p.Id)?.Deadline ??
            proposal.Changes.OfType<Insert>().FirstOrDefault(c => c.Project.Id == p.Id)?.Project.Deadline))
            .OrderBy(i => i.ProjectId, StringComparer.Ordinal).ToArray();

        var dates = new Dictionary<int, (DateOnly? Start, DateOnly? Due)>();
        foreach (var (id, before) in original)
        {
            var after = proposal.Works[id];
            var compared = normal.Works[id];
            // A change in a forecast is not by itself a request to re-date unchanged tickets.
            dates[id] = (before.Estimate.IsStarted || after.Start == compared.Start ? before.Start : after.Start,
                after.Finish == compared.Finish ? before.Due : after.Finish);
        }
        var calendar = new Calendar(plan, []);
        var checks = new HashSet<int>();
        var fixedIds = plan.Bookings.Where(b => b.Kind == BookingKind.Fixed).Select(b => b.WorkId).ToHashSet();
        var dependencies = plan.Links.Where(l => !l.FinishOnly).ToLookup(l => l.Before);
        var pending = new Queue<Link>(dependencies.SelectMany(group => group));
        while (pending.TryDequeue(out var link))
        {
            if (!dates.TryGetValue(link.After, out var child) || !dates.TryGetValue(link.Before, out var parent)
                || child.Start is null || parent.Due is null || calendar.Next(parent.Due.Value, link.Delay) <= child.Start)
                continue;
            if (child.Start == original[link.After].Start && parent.Due == original[link.Before].Due) continue;
            var actual = proposal.Works[link.Before].Finish;
            if (actual.HasValue && calendar.Next(actual.Value, link.Delay) <= child.Start)
            {
                if (fixedIds.Contains(link.Before) || original[link.Before].Estimate.Completed)
                    throw new InvalidOperationException("先行日程を変更できません。後続だけの転記はできません。");
                dates[link.Before] = (parent.Start, actual);
            }
            else
            {
                // A changed predecessor can invalidate the registered date of a successor
                // even if its forecast never moved (e.g. Friday vs Saturday -> Monday).
                var next = proposal.Works[link.After];
                var task = original[link.After];
                if (parent.Due == original[link.Before].Due || fixedIds.Contains(link.After) ||
                    task.Estimate.IsStarted || task.Estimate.Completed || next.Start is null || next.Finish is null ||
                    calendar.Next(parent.Due.Value, link.Delay) > next.Start)
                    throw new InvalidOperationException("後続日程を変更できません。先行だけの転記はできません。");
                dates[link.After] = (next.Start, next.Finish);
                // Only the later due date can tighten downstream constraints.
                if (next.Finish > child.Due || child.Due is null)
                    foreach (var following in dependencies[link.After]) pending.Enqueue(following);
            }
            checks.Add(link.Before);
            checks.Add(link.After);
        }
        var transfers = new List<Transfer>();
        foreach (var (id, old) in original.OrderBy(pair => pair.Key))
        {
            var next = proposal.Works[id].Work;
            var (start, due) = dates[id];
            var changed = next.WorkerId != old.WorkerId;
            if (!changed && old.Start == start && old.Due == due) continue;
            string check = changed ? "予定時間・担当の転記要確認" : "";
            if (checks.Contains(id)) check += " 先行・後続を同時確認";
            transfers.Add(new(id, old.WorkerId, next.WorkerId, old.Start, start, old.Due, due,
                old.Estimate.Planned, changed && old.Estimate.IsStarted ? null : next.Estimate.Planned, check.Trim()));
        }
        return new(impacts, transfers.ToArray(), conditions.ToArray());
    }

    // Only the caller may supply additional attendance and an authorized in-flight transfer.
    // Automatic single-operation suggestions try moving a reservation or changing an unstarted task.
    public static Result[] Propose(Plan plan, string target, params Change[] allowed)
    {
        var baseline = Calculate(plan);
        var deadline = plan.Projects.Single(p => p.Id == target).Deadline;
        var before = baseline.Projects[target].Finish;
        if (before is null || deadline is null || before <= deadline) return [];
        var options = new List<Change>(allowed);
        foreach (var task in plan.Works.Where(w => w.ProjectId == target && !w.Estimate.IsStarted && !w.Estimate.Completed))
            foreach (var w in plan.Workers.Where(w => w.Id != task.WorkerId && w.Skills.Contains(task.Skill)))
                options.Add(new Reassign(task.Id, w.Id));

        var targetWorkers = plan.Works.Where(w => w.ProjectId == target).Select(w => w.WorkerId).ToHashSet();
        foreach (var task in plan.Works.Where(w => w.ProjectId != target && targetWorkers.Contains(w.WorkerId)
            && !w.Estimate.IsStarted && !w.Estimate.Completed))
        {
            var original = plan.Bookings.Where(b => b.WorkId == task.Id).ToArray();
            var limit = plan.Projects.Single(p => p.Id == task.ProjectId).Deadline;
            if (!original.Any(b => b.Kind == BookingKind.Explicit) || original.Any(b => b.Kind == BookingKind.Fixed)
                || limit is null) continue;
            var last = original.Max(b => b.Period.Day);
            for (int offset = 1; offset <= Math.Min(plan.Days, limit.Value.DayNumber - last.DayNumber); offset++)
            {
                var slots = original.Select(b => new Period(b.Period.Start.AddDays(offset), b.Period.End.AddDays(offset))).ToArray();
                options.Add(new Move(task.Id, slots));
            }
        }
        return options.Select(c => Calculate(plan, c)).Where(p => p.Feasible && p.Projects[target].Finish < before)
            .Where(p => plan.Projects.All(other => other.Id == target || other.Deadline is null ||
                p.Projects[other.Id].Finish <= other.Deadline || p.Projects[other.Id].Finish <= baseline.Projects[other.Id].Finish))
            .OrderBy(p => p.Projects[target].Finish > deadline)
            .ThenBy(p => p.ExtraHours > 0 || p.Changes.Any(c => c is Handover))
            .ThenBy(p => p.Works.Count(x => x.Value.Work.WorkerId != baseline.Works[x.Key].Work.WorkerId))
            .ThenBy(p => p.ExtraHours).ThenBy(p => p.Projects[target].Finish)
            .ToArray();
    }
}
