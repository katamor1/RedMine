namespace Planning;

public sealed record RecommendationSet(Result Before, Result Baseline, Recommendation[] Candidates,
    int Evaluated, bool Truncated);

public sealed record Recommendation(string Title, Result Result, int LateCount, int LateDays,
    int Reassignments, decimal ExtraHours, bool Conditional)
{
    public bool MeetsAllDeadlines => Result.Feasible && LateCount == 0 && Result.Projects.Count > 0 &&
        Result.Projects.Values.All(p => p.LateDays.HasValue);
    public int ChangedTickets { get; init; }
    public int NewlyLate { get; init; }
}

public static partial class Recommendations
{
    private sealed record Trial(Change Change, Result Result);

    public static Recommendation Describe(Plan plan, Result result)
    {
        var deadlines = plan.Projects.ToDictionary(p => p.Id, p => p.Deadline);
        foreach (var insert in result.Changes.OfType<Insert>())
            deadlines.TryAdd(insert.Project.Id, insert.Project.Deadline);
        // A Saturday finish after a Friday deadline is late even at zero working days.
        var projects = result.Projects.Values;
        return new(Title(result), result, projects.Count(p => p.Finish > deadlines[p.Id]),
            projects.Sum(p => p.LateDays ?? 0), result.Changes.Count(c => c is Reassign or Handover),
            result.ExtraHours, result.Works.Values.Any(w => w.State == State.Conditional));
    }

    public static RecommendationSet Evaluate(Plan plan, Insert? interruption = null,
        CancellationToken cancellationToken = default) =>
        Search(plan, interruption, null, cancellationToken);

    internal static RecommendationSet ForRisk(Plan plan, string target, Insert? interruption,
        decimal preparation, CancellationToken token) => Search(plan,interruption,target,token,preparation);

    private static RecommendationSet Search(Plan plan, Insert? interruption, string? delivery,
        CancellationToken cancellationToken, decimal? preparation = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = Planner.Calculate(plan);
        cancellationToken.ThrowIfCancellationRequested();
        var baseline = interruption == null ? before : Planner.Calculate(plan, interruption);
        cancellationToken.ThrowIfCancellationRequested();
        if (baseline.Diagnostics.Any(d => d.Code == "InvalidChange"))
            return new(before, baseline, [], 0, false);

        var projects = plan.Projects.ToDictionary(p => p.Id);
        if (interruption != null) projects.Add(interruption.Project.Id, interruption.Project);
        bool Late(ProjectResult p) => p.Finish > projects[p.Id].Deadline;
        HashSet<string> targets;
        if (delivery != null)
        {
            if (!baseline.Projects.TryGetValue(delivery, out var target))
                throw new ArgumentException("納期回答の対象案件がありません。");
            if (target.Finish is not { } finish || preparation == null &&
                (finish <= DateOnly.FromDateTime(plan.Basis.AsOf.DateTime) ||
                target.ApprovalWait || projects[delivery].Approval == finish))
                return new(before, baseline, [], 0, false);
            targets = [delivery];
        }
        else targets = baseline.Projects.Values.Where(p => Late(p) || p.State == State.Unplaced)
            .Select(p => p.Id).ToHashSet();
        if (targets.Count == 0) return new(before, baseline, [], 0, false);

        // Bound full-plan recalculations, keeping a share for combinations even in a large team.
        int limit = plan.Works.Length >= 100 ? 16 : 48;
        int singlesLimit = limit * 2 / 3;
        int evaluated = 0;
        bool truncated = false;
        var accepted = new List<Recommendation>();
        var singles = new List<Trial>();
        var moved = new HashSet<int>();
        var tasks = baseline.Works.Values.Select(w => w.Work).Where(w => !w.Estimate.Completed)
            .OrderBy(w => w.Id).ToArray();
        var predecessors = plan.Links.Where(l => baseline.Works.TryGetValue(l.After, out var next) &&
                targets.Contains(next.Work.ProjectId))
            .Select(l => l.Before).ToHashSet();
        if (delivery != null)
        {
            var prior = plan.Links.ToLookup(l => l.After, l => l.Before);
            var pending = new Queue<int>(predecessors);
            while (pending.TryDequeue(out var work))
                foreach (var predecessor in prior[work])
                    if (predecessors.Add(predecessor)) pending.Enqueue(predecessor);
        }
        bool Affected(Work w) => targets.Contains(w.ProjectId) || predecessors.Contains(w.Id);
        var people = tasks.Where(Affected).Select(w => w.WorkerId).ToHashSet();
        people.UnionWith(tasks.Where(Affected).SelectMany(w => w.Estimate.Support ?? [])
            .Where(s => !s.Completed).Select(s => s.WorkerId));
        var bookings = plan.Bookings.ToLookup(b => b.WorkId);
        var editable = tasks.Where(w => people.Contains(w.WorkerId) && !w.Estimate.IsStarted &&
            w.Id != interruption?.Task.Id && bookings[w.Id].All(b => b.Kind == BookingKind.Tentative))
            .OrderByDescending(Affected).ThenByDescending(w => projects[w.ProjectId].Priority).ThenBy(w => w.Id).ToArray();
        int highest = projects.Values.Max(p => p.Priority);
        var priorities = editable.Where(Affected).Select(w => (w.ProjectId, w.WorkerId)).Distinct()
            .Where(key => tasks.Any(t => t.WorkerId == key.WorkerId && t.ProjectId != key.ProjectId && !t.Estimate.IsStarted)
                || bookings.Any(g => g.Any(b => b.Kind == BookingKind.Tentative) &&
                    baseline.Works[g.Key].Work.WorkerId == key.WorkerId))
            .Select(key => new Reprioritize(key.ProjectId, highest == int.MaxValue ? highest : highest + 1, key.WorkerId));
        var substitutes = editable.SelectMany(w => plan.Workers.Where(person => person.Id != w.WorkerId &&
                person.Complete && person.Skills.Contains(w.Skill) &&
                person.Factors?.TryGetValue(w.Skill, out var factor) == true && Effort.Candidate(w.Estimate, factor) > 0)
            .OrderBy(person => person.Factors![w.Skill]).ThenBy(person => person.Id)
            .Select((person, i) => (Change: new Reassign(w.Id, person.Id) { Preparation = preparation ?? 0 }, Index: i)))
            .OrderBy(x => x.Index).Select(x => x.Change);
        var eligibleForExtra = people;
        if (delivery != null)
        {
            // A substitute's own registered shifts can be useful in a two-action plan.
            substitutes = substitutes.ToArray();
            eligibleForExtra = people.Union(substitutes.Select(c => c.ToWorker)).ToHashSet();
        }
        var offers = plan.Workers.Where(w => eligibleForExtra.Contains(w.Id) && w.ExtraLimit > 0 && w.Complete)
            .SelectMany(w => (w.Offers ?? []).Where(e => e?.WorkerId == w.Id && e.Hours is { Length: > 0 } &&
                e.Hours.All(t => t.End > t.Start) && !Overlap(e.Hours)))
            .OrderBy(e => e.Hours.Min(t => t.Start)).ThenBy(e => e.WorkerId).ThenByDescending(e => e.Approved)
            .ThenBy(e => e.DayOff).ThenBy(OfferKey, StringComparer.Ordinal).DistinctBy(OfferKey);
        var moves = Moves(plan, tasks.Where(w => people.Contains(w.WorkerId)), projects, bookings, moved);
        var choices = delivery == null
            ? Interleave<Change>(priorities, substitutes, offers, moves)
            : DeliveryChoices(plan, priorities, substitutes, offers, moves);
        foreach (var change in choices)
        {
            if (evaluated == singlesLimit) { truncated = true; break; }
            var single = EvaluateChanges([change]);
            if (delivery != null && single.Diagnostics.Any(d => d.Code == "InvalidChange")) continue;
            if (delivery != null || change is Reassign or Extra) singles.Add(new(change, single));
        }

        // A single may fail a fixed deadline or fall short by itself and still help in a pair.
        var ranked = singles.Where(s => delivery != null || !s.Result.Feasible || s.Result.Projects.Values.Any(Late))
            .OrderBy(s => s.Result.Projects.Values.Any(p => p.Finish == null))
            .ThenBy(s => delivery == null ? null : s.Result.Projects[delivery].Finish)
            .ThenBy(s => s.Result.Projects.Values.Count(Late))
            .ThenBy(s => s.Result.Projects.Values.Sum(p => p.LateDays)).ToArray();
        var pairs = delivery == null ? Interleave(Pairs<Reassign>(ranked), Pairs<Extra>(ranked)) : DeliveryPairs(ranked);
        foreach (var (first, second) in pairs)
        {
            if (evaluated == limit) { truncated = true; break; }
            EvaluateChanges([first.Change, second.Change], first.Result, second.Result);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ordered = accepted.OrderBy(r => delivery == null ? null : r.Result.Projects[delivery].Finish)
            .ThenBy(r => r.MeetsAllDeadlines ? r.ExtraHours == 0 ? 0 : 1 : 2);
        foreach (var tier in projects.Values.GroupBy(p => p.Priority).OrderByDescending(g => g.Key))
        {
            ordered = ordered.ThenBy(r => tier.Count(p => Late(r.Result.Projects[p.Id])))
                .ThenBy(r => tier.Sum(p => r.Result.Projects[p.Id].LateDays ?? 0));
        }
        var candidates = ordered.ThenBy(r => r.NewlyLate).ThenBy(r => r.Conditional).ThenBy(r => r.ExtraHours)
            .ThenBy(r => r.Reassignments).ThenBy(r => r.ChangedTickets)
            .ThenBy(r => r.Result.Works.Values.Sum(w => w.Effort.Support)).ToArray();
        return new(before, baseline, candidates, evaluated, truncated);

        Result EvaluateChanges(Change[] operations, params Result[] components)
        {
            cancellationToken.ThrowIfCancellationRequested();
            evaluated++;
            var result = Planner.Calculate(plan, [.. baseline.Changes, .. operations]);
            if (!result.Feasible || result.Works.Values.Any(w => w.State is State.Conflict or State.Unplaced ||
                    w.State == State.Review && baseline.Works[w.Work.Id].State != State.Review) ||
                !Improves(baseline) || components.Any(c => c.Feasible && !Improves(c)))
                return result;
            // An offer is permission to use particular hours. Do not recommend unused shifts.
            if (operations.OfType<Extra>().Any(e => !result.Allocations.Any(a => a.WorkerId == e.WorkerId &&
                a.Shift is Shift.Holiday or Shift.Overtime &&
                e.Hours.Any(t => t.Start < a.Period.End && t.End > a.Period.Start)))) return result;
            int changed;
            try { changed = Planner.Compare(plan, before, result).Transfers.Length; }
            catch (InvalidOperationException) { return result; } // A linked fixed date cannot be edited.
            accepted.Add(Describe(plan, result) with
            {
                ChangedTickets = changed,
                NewlyLate = before.Projects.Values.Count(p => p.Finish.HasValue && !Late(p) && Late(result.Projects[p.Id]))
            });
            if (operations[0] is Move move) moved.Add(move.WorkId);
            return result;

            bool Improves(Result reference)
            {
                // A shorter task can finish on the same day while materially
                // reducing late outcomes. Compare paired histories in RiskRanking.
                if (preparation.HasValue) return true;
                if (delivery != null)
                {
                    // A second action must add a benefit over both constituent trials.
                    if (!ReferenceEquals(reference, baseline))
                        return reference.Projects.Values.Any(p => result.Projects[p.Id].Finish < p.Finish);
                    return ImprovesDelivery(delivery, projects, baseline, result);
                }
                var prior = reference.Projects.Values;
                if (prior.Any(p => p.Finish.HasValue && !Late(p) && Late(result.Projects[p.Id]))) return false;
                return prior.Any(p => p.State == State.Unplaced || Late(p) && result.Projects[p.Id].Finish < p.Finish)
                    && (prior.Count(Late) > result.Projects.Values.Count(Late) ||
                        !prior.Any(p => Late(p) && result.Projects[p.Id].Finish > p.Finish));
            }
        }
    }

    private static IEnumerable<(Trial, Trial)> Pairs<T>(Trial[] ranked) where T : Change
    {
        var choices = ranked.Where(s => s.Change is T).ToArray();
        for (int i = 0; i < choices.Length; i++)
        for (int j = i + 1; j < choices.Length; j++)
        {
            var a = choices[i];
            var b = choices[j];
            if (a.Change is Reassign x && b.Change is Reassign y && x.WorkId != y.WorkId ||
                a.Change is Extra left && b.Change is Extra right && left.WorkerId == right.WorkerId &&
                !Overlap(left.Hours.Concat(right.Hours)))
                yield return (a, b);
        }
    }

    private static IEnumerable<Move> Moves(Plan plan, IEnumerable<Work> tasks,
        Dictionary<string, Project> projects, ILookup<int, Booking> bookings, HashSet<int> moved)
    {
        foreach (var w in tasks.Where(w => !w.Estimate.IsStarted))
        {
            var held = bookings[w.Id].OrderBy(b => b.Period.Start).ToArray();
            if (!held.Any(b => b.Kind == BookingKind.Explicit) || held.Any(b => b.Kind == BookingKind.Fixed)
                || projects[w.ProjectId].Deadline is not DateOnly deadline) continue;
            int days = Math.Min(plan.Days, deadline.DayNumber - held.Max(b => b.Period.Day).DayNumber);
            for (int offset = 1; offset <= days && !moved.Contains(w.Id); offset++)
            {
                var to = held.Select(b => new Period(b.Period.Start.AddDays(offset), b.Period.End.AddDays(offset))).ToArray();
                if (to[0].Start < plan.Basis.AsOf.DateTime || to[0].Day < w.Earliest ||
                    to.Any(t => t.Day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                        plan.Holidays?.Contains(t.Day) == true)) continue;
                yield return new(w.Id, to);
            }
        }
    }

    // Round-robin so that one busy worker's alternatives cannot consume the entire budget.
    private static IEnumerable<T> Interleave<T>(params IEnumerable<T>[] groups)
    {
        var cursors = groups.Select(group => group.GetEnumerator()).ToArray();
        try
        {
            bool more = true;
            while (more)
            {
                more = false;
                foreach (var cursor in cursors)
                    if (cursor.MoveNext())
                    {
                        more = true;
                        yield return cursor.Current;
                    }
            }
        }
        finally
        {
            foreach (var cursor in cursors) cursor.Dispose();
        }
    }

    private static bool Overlap(IEnumerable<Period> hours)
    {
        var slots = hours.OrderBy(p => p.Start).ToArray();
        return slots.Zip(slots.Skip(1)).Any(pair => pair.First.End > pair.Second.Start);
    }

    private static string OfferKey(Extra e) =>
        $"{e.WorkerId}/{e.Approved}/{e.DayOff:yyyyMMdd}/" +
        string.Join(",", e.Hours.OrderBy(t => t.Start).Select(t => $"{t.Start.Ticks}-{t.End.Ticks}"));

    internal static string Title(Result result, Func<int, string>? worker = null, Func<string, string>? project = null)
    {
        string Person(int id) => worker?.Invoke(id) ?? $"担当 #{id}";
        var operations = result.Changes.Where(c => c is not Insert).ToArray();
        if (operations.Length == 0) return result.Changes.Length == 0 ? "通常勤務" : "割り込み受入後・対策なし";
        return string.Join(" ＋ ", operations.Select(c => c switch
        {
            Reassign r => $"#{r.WorkId} を{Person(r.ToWorker)}が代行",
            Reprioritize p => $"{Person(p.WorkerId)} の{project?.Invoke(p.ProjectId) ?? $"案件 {p.ProjectId}"}を優先",
            Move m => $"#{m.WorkId} の予約を {m.To[0].Day:M/d} へ移動",
            Extra e => $"{Person(e.WorkerId)} の追加勤務 " +
                string.Join("・", e.Hours.Select(t => $"{t.Start:M/d HH:mm}～{t.End:HH:mm}")) +
                (e.DayOff is DateOnly d ? $"（{d:M/d} 振替休）" : "") + (e.Approved ? " 承認済み" : " 未承認"),
            _ => "変更案"
        }));
    }
}
