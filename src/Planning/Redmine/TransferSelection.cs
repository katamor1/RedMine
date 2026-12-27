using System.Globalization;

namespace Planning.Redmine;

public static class TransferSelection
{
    internal static bool MatchesAfter(RedmineData original, RedmineData current, Dictionary<int, TicketState> verified)
    {
        var latest = current.Issues.ToDictionary(i => i.Id);
        if (verified.Any(p => !latest.TryGetValue(p.Key, out var issue) || TicketState.From(issue) != p.Value)) return false;
        var expected = original.Issues.Select(i => verified.TryGetValue(i.Id, out var v) ? i with
        {
            WorkerId = v.WorkerId, WorkerName = latest[i.Id].WorkerName, UpdatedOn = v.UpdatedOn,
            Start = v.Start, Due = v.Due, Planned = v.Planned
        } : i).ToArray();
        return IsCurrent(original with { Issues = expected }, current);
    }

    // Time entries, dependencies and deadlines may change separately from a
    // ticket timestamp. Compare the same scope again before enabling any PUT.
    public static bool IsCurrent(RedmineData original, RedmineData current)
    {
        var latest = current.Issues.ToDictionary(i => i.Id);
        return latest.Count == original.Issues.Length &&
            original.Issues.All(i => latest.TryGetValue(i.Id, out var next) &&
                i with { Fields = next.Fields } == next &&
                (i.Fields ?? new Dictionary<int,string>()).OrderBy(f => f.Key)
                    .SequenceEqual((next.Fields ?? new Dictionary<int,string>()).OrderBy(f => f.Key))) &&
            original.Statuses.ToHashSet().SetEquals(current.Statuses) &&
            original.Projects.ToHashSet().SetEquals(current.Projects) &&
            original.Versions.ToHashSet().SetEquals(current.Versions) &&
            original.Entries.ToHashSet().SetEquals(current.Entries) &&
            original.Relations.ToHashSet().SetEquals(current.Relations);
    }

    public static TicketChange[] Preview(Plan plan, Result normal, Result selected, RedmineData data)
    {
        if (!normal.Feasible || !selected.Feasible || selected.Changes.Length == 0 ||
            selected.Works.Values.Any(w => w.State == State.Conditional)) return [];
        var comparison = Planner.Compare(plan, normal, selected);
        if (comparison.Conditions.Length > 0) return [];
        var items = new List<TicketChange>();
        var source = data.Issues.ToDictionary(i => i.Id);
        var closed = data.Statuses.Where(s => s.Closed).Select(s => s.Id).ToHashSet();
        var parents = data.Issues.Select(i => i.ParentId).OfType<int>().ToHashSet();
        foreach (var t in comparison.Transfers)
        {
            if (!normal.Works.TryGetValue(t.WorkId, out var original) || original.Work.Estimate.Completed ||
                !source.TryGetValue(t.WorkId, out var issue) || closed.Contains(issue.StatusId) || parents.Contains(issue.Id)) continue;
            var old = TicketState.From(issue);
            if (original.Work.ProjectId != old.ProjectId.ToString(CultureInfo.InvariantCulture) ||
                t.FromWorker != old.WorkerId || t.OldStart != old.Start || t.OldDue != old.Due || t.OldHours != old.Planned)
                throw new InvalidOperationException($"#{issue.Id} の登録値が取得時と一致しません。再同期してください。");
            var started = original.Work.Estimate.IsStarted;
            var next = old with { Due = t.Due };
            if (!started)
                next = next with { WorkerId = t.ToWorker, Start = t.Start,
                    Planned = t.ToWorker != t.FromWorker && t.Hours.HasValue ? t.Hours : old.Planned };
            if (old != next) items.Add(new(old, next));
        }
        return items.ToArray();
    }

    public static TicketChange[] Validate(Plan plan, Result normal, Result selected, RedmineData data, TicketChange[] selectedChanges)
    {
        var candidates = Preview(plan, normal, selected, data).ToDictionary(c => c.Before.Id);
        var selection = new Dictionary<int,TicketChange>();
        foreach (var c in selectedChanges)
        {
            if (c is not { Before: { } a, After: { } b } || !selection.TryAdd(a.Id, c) ||
                !candidates.TryGetValue(a.Id, out var item) || a != item.Before || a == b ||
                b with { WorkerId = a.WorkerId, Start = a.Start, Due = a.Due, Planned = a.Planned } != a ||
                b.WorkerId != a.WorkerId && b.WorkerId != item.After.WorkerId ||
                b.Planned != a.Planned && b.Planned != item.After.Planned ||
                b.Start != a.Start && b.Start != item.After.Start || b.Due != a.Due && b.Due != item.After.Due)
                throw new InvalidOperationException("選択が現在の反映候補と一致しません。対象を確認してください。");
            if (!RedmineWriter.Valid(a) || !RedmineWriter.Valid(b))
                throw new InvalidOperationException($"#{a.Id} の開始日・期日と登録値を確認してください。");
            if (item.After.Planned != a.Planned && (a.Planned != b.Planned) != (a.WorkerId != b.WorkerId))
                throw new InvalidOperationException($"#{a.Id} の担当者と補正後の予定時間は同時に選んでください。");
        }
        if (selection.Count == 0) throw new InvalidOperationException("反映する項目を選んでください。");
        return Order(plan, data, selection);
    }

    // Check partial date selections as well as the complete proposal. When a
    // deadline moves later we need room in its successor first. For an earlier
    // finish, release the predecessor constraint first. Undo visits reverse order.
    internal static TicketChange[] Order(Plan plan, RedmineData data, Dictionary<int,TicketChange> selection)
    {
        var states = data.Issues.ToDictionary(i => i.Id);
        var prerequisites = selection.Keys.ToDictionary(k => k, _ => new HashSet<int>());
        var calendar = new Calendar(plan, []);
        var links = plan.Links.Where(l => !l.FinishOnly).ToArray();
        bool Changing(int id) => selection.TryGetValue(id, out var entry) &&
            (entry.Before.Start != entry.After.Start || entry.Before.Due != entry.After.Due);
        DateOnly? End(int id) => selection.TryGetValue(id, out var e)
            ? e.After.Due ?? e.After.Start : states[id].Due ?? states[id].Start;
        foreach (var link in links)
        {
            int first = link.Before, second = link.After;
            if (!Changing(first) && !Changing(second)) continue;
            if (!states.ContainsKey(first) || !states.ContainsKey(second))
                throw new InvalidOperationException("関連先を取得できません。同期対象を確認してください。");
            var end = End(first);
            var start = selection.TryGetValue(second, out var c) ? c.After.Start : states[second].Start;
            if (end == null || start == null || calendar.Next(end.Value, link.Delay) > start)
                throw new InvalidOperationException($"#{first} → #{second} の先行・後続関係を満たすように日程を選んでください。");
            if (!Changing(first)) continue;
            var earliest = links.Where(l => l.After == second && states.ContainsKey(l.Before))
                .Select(l => End(l.Before) is { } date ? calendar.Next(date, l.Delay) : (DateOnly?)null).Max();
            if (earliest != start)
                throw new InvalidOperationException($"#{first} の変更で後続 #{second} が自動移動する可能性があります。日程を再確認してください。");
            if (!Changing(second)) continue;
            if (end > (states[first].Due ?? states[first].Start)) prerequisites[first].Add(second);
            else prerequisites[second].Add(first);
        }
        var result = new List<TicketChange>();
        while (prerequisites.Count > 0)
        {
            int next = prerequisites.FirstOrDefault(p => p.Value.Count == 0).Key;
            if (next == 0) throw new InvalidOperationException("日程の更新順を決められません。先行関係を確認してください。");
            result.Add(selection[next]);
            prerequisites.Remove(next);
            foreach (var remaining in prerequisites.Values) remaining.Remove(next);
        }
        return result.ToArray();
    }
}
