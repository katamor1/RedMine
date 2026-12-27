using System.Globalization;

namespace Planning.Redmine;

public static class RedmineMapper
{
    public static ImportResult Map(RedmineData data, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(options);
        if (options.UrgentPriorityId is <= 0)
            throw new ArgumentException("緊急の優先度IDは正の整数で指定してください。");
        var warnings = new List<Diagnostic>();
        var versions = data.Versions.Distinct().ToLookup(v => v.ProjectId);
        var projects = data.Projects.OrderBy(p => p.Id)
            .Select(p => new Project(Id(p.Id), Deadline(p.Id))).ToArray();
        var totals = data.Projects.ToDictionary(p => p.Id, _ => 0m);
        var statuses = data.Statuses.ToDictionary(s => s.Id);
        var issues = data.Issues.OrderBy(i => i.Id).ToDictionary(i => i.Id);
        var members = options.Workers.ToDictionary(w => w.Id);
        var cancelled = issues.Values.Where(i => options.CancelledStatuses?.Contains(i.StatusId) == true)
            .Select(i => i.Id).ToHashSet();

        // A project-only or parent entry contributes to its project's total, never to a child's progress.
        var entries = new Dictionary<int, RemoteEntry>();
        foreach (var entry in data.Entries.OrderBy(e => e.Id))
        {
            if (!totals.ContainsKey(entry.ProjectId) || entry.Hours < 0)
                throw new InvalidDataException("作業時間の案件または時間数を確認してください。");
            if (!entries.TryAdd(entry.Id, entry))
            {
                if (entries[entry.Id] != entry)
                    throw new InvalidDataException("同じ作業時間IDの内容が一致しません。再同期してください。");
                continue;
            }
            totals[entry.ProjectId] += entry.Hours;
            if (entry.IssueId is int id && (!issues.TryGetValue(id, out var issue) || issue.ProjectId != entry.ProjectId))
                warnings.Add(new("EntryIssue", $"作業時間 #{entry.Id} の対象チケットと案件を確認してください。", id));
        }
        var byIssue = entries.Values.ToLookup(e => (e.ProjectId, e.IssueId));
        var children = issues.Values.Where(i => i.ParentId.HasValue).ToLookup(i => i.ParentId!.Value);
        var works = new Dictionary<int, Work>();
        foreach (var issue in issues.Values)
        {
            if (!totals.ContainsKey(issue.ProjectId))
                throw new InvalidDataException("チケットの所属案件を取得できませんでした。");
            if (cancelled.Contains(issue.Id)) continue;
            var actuals = byIssue[(issue.ProjectId, issue.Id)];
            if (children.Contains(issue.Id))
            {
                if (actuals.Any())
                    warnings.Add(new("ParentWork", "親チケットに直接記録された実績があります。独立した残作業の有無を確認してください。", issue.Id));
                continue;
            }

            var evidence = actuals.Select(e => new ActualEntry(e.Id, e.UserId, e.Day, e.Hours)).ToArray();
            var work = ToWork(issue, statuses.GetValueOrDefault(issue.StatusId),
                members.GetValueOrDefault(issue.WorkerId ?? 0), evidence, options, warnings);
            works.Add(work.Id, work);
        }
        var leaves = LeafIds(issues, children, cancelled, warnings);
        var links = Dependencies(data.Relations, leaves, cancelled, works, warnings);

        // Current assignments establish the skills needed for this baseline only.
        // Never create a worker or working hours from an assignee or a time entry.
        var skills = works.Values.Where(w => !w.Estimate.Completed && w.Skill.Length > 0)
            .ToLookup(w => w.WorkerId, w => w.Skill);
        var workers = members.Values.OrderBy(w => w.Id).Select(w => w with
        {
            Skills = skills[w.Id].Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Complete = w.Complete && w.Hours.Length > 0
        }).ToArray();
        var plan = new Plan(new(1, 1, 1, 1, options.AsOf), projects, workers,
            [.. works.Values], links, [], options.Holidays?.ToArray(), options.Days);
        return new(plan, [.. warnings], totals);

        DateOnly? Deadline(int projectId)
        {
            if (options.Deadlines?.TryGetValue(projectId, out var day) == true) return day;
            // The reader returns only explicitly selected versions, keyed by the requesting project.
            var selected = versions[projectId].ToArray();
            if (selected.Length == 0) return null;
            if (selected.Length == 1 && selected[0].Due is DateOnly due) return due;
            warnings.Add(new("VersionDeadline", $"案件 {Id(projectId)} の対象バージョンと期日を確認してください。"));
            return null;
        }
    }

    private static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);

    private static Work ToWork(RemoteIssue issue, RemoteStatus? status, Worker? member,
        ActualEntry[] entries, ImportOptions options, List<Diagnostic> warnings)
    {
        string? review = null;
        void Hold(string code, string reason)
        {
            review ??= reason;
            warnings.Add(new(code, reason, issue.Id));
        }

        var closed = status?.Closed == true;
        DateOnly? finished = null;
        if (closed)
        {
            if (issue.ClosedOn is DateTimeOffset stamp && stamp <= options.AsOf)
                finished = DateOnly.FromDateTime(stamp.ToOffset(options.AsOf.Offset).DateTime);
            else
                Hold("MissingFinish", "完了日時を確認してください。期日や更新日時では代用できません。");
        }
        else
        {
            if (status is null) Hold("UnknownStatus", "ステータスの終了区分を確認してください。");
            if (issue.Start is null) Hold("MissingStart", "チケットの開始日を設定してください。");
            else if (issue.Start > issue.Due) Hold("InvalidStart", "開始日と期日の順序を確認してください。");
            if (member is null || !member.Complete || member.Hours.Length == 0)
                Hold("WorkerUnknown", "担当者が個人であることと勤務枠を確認してください。");
        }

        string? Field(int id) => issue.Fields?.GetValueOrDefault(id)?.Trim();
        var skill = options.SkillFieldId is int field ? Field(field) : Id(issue.TrackerId);
        if (string.IsNullOrEmpty(skill) || skill.StartsWith('[') || skill.StartsWith('{') || skill.Any(char.IsControl))
        {
            skill = "";
            if (!closed) Hold("MissingSkill", "指定した工程の項目に単一の値を設定してください。");
        }
        decimal? standard = null;
        if (options.StandardFieldId is int standardId && Field(standardId) is { Length: > 0 } value)
        {
            if (decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var hours) && hours > 0)
                standard = hours;
            else if (!closed)
                warnings.Add(new("InvalidStandard", "標準工数は正の時間数で入力してください。", issue.Id));
        }

        // A missing ratio is different from an explicit 0%. Leave PlannedFor unset:
        // PlanSession detects an owner change and invalidates unconfirmed estimates on re-sync.
        var validProgress = issue.Progress is >= 0 and <= 100;
        var estimate = new Estimate(issue.Planned, standard, validProgress ? issue.Progress!.Value : 0,
            Started: options.StartedStatuses?.Contains(issue.StatusId) == true,
            Completed: closed, Entries: entries, Initial: issue.Planned,
            Meaning: validProgress ? ProgressMeaning.Work : ProgressMeaning.Missing);
        return new(issue.Id, Id(issue.ProjectId), issue.WorkerId ?? 0, estimate,
            skill, issue.Start, issue.Due, Finished: finished,
            Urgent: options.UrgentPriorityId is int urgent && issue.PriorityId == urgent, ReviewReason: review);
    }

    // Resolve nested roll-ups from the bottom up. Parent IDs themselves never consume capacity.
    private static Dictionary<int, int[]> LeafIds(Dictionary<int, RemoteIssue> issues,
        ILookup<int, RemoteIssue> children, HashSet<int> cancelled, List<Diagnostic> warnings)
    {
        var leaves = new Dictionary<int, int[]>();
        var pending = children.ToDictionary(group => group.Key, group => group.Count());
        var queue = new Queue<RemoteIssue>(issues.Values.Where(i => !children.Contains(i.Id)));
        while (queue.TryDequeue(out var issue))
        {
            leaves[issue.Id] = cancelled.Contains(issue.Id) ? [] : children.Contains(issue.Id)
                ? children[issue.Id].SelectMany(c => leaves[c.Id]).ToArray() : [issue.Id];
            if (issue.ParentId is not int parent) continue;
            if (!issues.TryGetValue(parent, out var owner))
                warnings.Add(new("MissingParent", "親チケットを取得できません。集計範囲を確認してください。", issue.Id, parent));
            else if (--pending[parent] == 0)
                queue.Enqueue(owner);
        }
        foreach (var issue in issues.Values.Where(i => !leaves.ContainsKey(i.Id)))
            warnings.Add(new("ParentCycle", "親子関係が循環しています。集計範囲を確認してください。", issue.Id, issue.ParentId));
        return leaves;
    }

    private static Link[] Dependencies(RemoteRelation[] relations, Dictionary<int, int[]> leaves,
        HashSet<int> cancelled, Dictionary<int, Work> works, List<Diagnostic> warnings)
    {
        var links = new HashSet<Link>();
        var inherited = new List<(int Parent, int[] Sources, int Delay)>();
        foreach (var relation in relations.Distinct().OrderBy(r => r.Id))
        {
            Link? edge = relation.Type switch
            {
                "precedes" => new(relation.From, relation.To, relation.Delay),
                "follows" => new(relation.To, relation.From, relation.Delay),
                "blocks" => new(relation.From, relation.To, FinishOnly: true),
                "blocked" or "blocked_by" => new(relation.To, relation.From, FinishOnly: true),
                _ => null // e.g. "relates" does not impose a scheduling constraint.
            };
            if (edge is null || cancelled.Contains(edge.After)) continue;
            if (!leaves.TryGetValue(edge.After, out var targets) || targets.Length == 0)
            {
                warnings.Add(new("MissingSuccessor", "後続チケットの対象範囲を確認してください。", edge.Before, edge.After));
                continue;
            }
            if (!leaves.TryGetValue(edge.Before, out var sources) || sources.Length == 0)
            {
                // Keep the unresolved ID in the graph. Planner propagates the hold to all successors.
                sources = [edge.Before];
                warnings.Add(new("MissingDependency", cancelled.Contains(edge.Before)
                    ? "先行チケットが取消済みです。後続の開始条件を確認してください。"
                    : "先行チケットを取得できません。対象案件と権限を確認してください。", edge.After, edge.Before));
            }
            if (edge.Delay is < 0 or > 3660 || edge.FinishOnly && relation.Delay != 0)
            {
                foreach (var target in targets)
                    Hold(target, edge.Before, "InvalidDelay", "関連チケットの遅延日数を確認してください。");
                continue;
            }
            if (!edge.FinishOnly && targets.Length > 1)
            {
                inherited.Add((edge.After, sources, edge.Delay));
                continue;
            }
            foreach (var target in targets)
                foreach (var source in sources)
                    links.Add(edge with { Before = source, After = target });
        }
        // Apply a parent start constraint only to the first tasks in that subtree.
        // Process nested parents first so their internal sequences are already known.
        foreach (var group in inherited.GroupBy(x => x.Parent).OrderBy(g => leaves[g.Key].Length))
        {
            var targets = leaves[group.Key].ToHashSet();
            var later = links.Where(l => !l.FinishOnly && targets.Contains(l.Before)).Select(l => l.After).ToHashSet();
            foreach (var target in targets.Except(later))
                foreach (var (_, sources, delay) in group)
                    foreach (var source in sources)
                        links.Add(new(source, target, delay));
        }
        // The planner applies finish-only constraints after slot placement. A later start
        // depending on that adjusted finish would otherwise be released prematurely.
        var finishOnly = links.Where(l => l.FinishOnly).Select(l => l.After).ToHashSet();
        foreach (var link in links.Where(l => !l.FinishOnly && finishOnly.Contains(l.Before)))
            Hold(link.After, link.Before, "FinishDependency", "先行作業に終了条件があります。後続の着手可能日を確認してください。");
        return links.OrderBy(l => l.Before).ThenBy(l => l.After).ThenBy(l => l.FinishOnly).ThenBy(l => l.Delay).ToArray();

        void Hold(int id, int before, string code, string reason)
        {
            var task = works[id];
            works[id] = task with { ReviewReason = task.ReviewReason ?? reason };
            warnings.Add(new(code, reason, id, before));
        }
    }
}
