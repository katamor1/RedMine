namespace Planning;

public enum ProgressMeaning { Work, Milestone, Unknown, Missing }

// Entries are attributed to this phase before calculation. SupportId links a
// separate ticket or its provisional equivalent to the same supporting task.
public sealed record ActualEntry(int Id, int WorkerId, DateOnly Day, decimal Hours, int? SupportId = null);
public sealed record SupportTask(int Id, int WorkerId, decimal Hours, bool Completed = false);

// Through is inclusive. For a partial day, At is the local confirmation
// timestamp and AfterById holds the reviewed post-confirmation hours per entry.
public sealed record Confirmation(decimal Hours, int WorkerId, DateOnly Through, int Revision = 0,
    DateTimeOffset? At = null, IReadOnlyList<ActualEntry>? Snapshot = null,
    IReadOnlyDictionary<int, decimal>? AfterById = null);

public sealed record Estimate(decimal? Planned, decimal? Standard = null, int Progress = 0,
    bool Started = false, bool Completed = false, IReadOnlyList<ActualEntry>? Entries = null,
    Confirmation? Confirmation = null, IReadOnlyList<SupportTask>? Support = null,
    decimal? Initial = null, int? PlannedFor = null, int Revision = 0,
    ProgressMeaning Meaning = ProgressMeaning.Work, decimal? ProgressAlertHours = null)
{
    public bool IsStarted => Started || Progress > 0 || Entries?.Any(e => e.Hours > 0) == true;

    // Increment Revision on reopening, scope changes and in-progress transfers.
    // Keep prior evidence, but never use it as a new personal confirmation.
    public Estimate Reassign(int workerId, decimal? planned, bool confirmed) => this with
    {
        Planned = planned,
        PlannedFor = confirmed ? workerId : 0,
        Started = IsStarted,
        Progress = 0,
        Revision = IsStarted ? Revision + 1 : Revision,
        Confirmation = null
    };
}

public sealed record EffortResult(decimal? Remaining, decimal Actual, decimal Support,
    string Source, string? Warning = null)
{
    public decimal? Total => Actual + Remaining + Support;
    public decimal? Difference(decimal? baseline, bool sameScope = true) =>
        sameScope ? Total - baseline : null;
}

public static class Effort
{
    // Only the candidate changes with a coefficient. Planned already reflects
    // the current worker. A quote must concern the entire unstarted task.
    public static decimal? Candidate(Estimate estimate, decimal? factor, decimal? quoted = null)
    {
        if (estimate.Completed || estimate.IsStarted) return null;
        if (quoted.HasValue) return quoted > 0 ? quoted : null;
        return estimate.Standard > 0 && factor > 0 ? estimate.Standard * factor : null;
    }

    public static decimal? TransferReference(decimal remaining, decimal? fromFactor,
        decimal? toFactor, bool sameScope) =>
        sameScope && remaining > 0 && fromFactor > 0 && toFactor > 0
            ? remaining / fromFactor * toFactor : null;

    public static EffortResult Resolve(Estimate estimate, int workerId)
    {
        var entries = UniqueEntries(estimate.Entries ?? [], out var ambiguous);
        var actual = entries.Sum(e => e.Hours);
        decimal support = 0;
        EffortResult Review(string reason) => new(null, actual, support, reason);

        if (estimate.Completed) return new(0, actual, 0, "完了");
        if (workerId <= 0) return Review("担当未定");
        if (estimate.PlannedFor is int owner && (owner != workerId || estimate.Planned is not > 0))
            return Review("新担当向けの予定時間が未確認");
        if (ambiguous) return Review("実績の帰属または時間が不明");

        var supportError = RemainingSupport(estimate.Support ?? [], entries, out support);
        if (supportError != null) return Review(supportError);

        var provisional = estimate.Meaning == ProgressMeaning.Work
            && estimate.Progress is > 0 and < 100 && estimate.Planned > 0
            ? estimate.Planned * (100 - estimate.Progress) / 100m : null;
        if (estimate.Confirmation is { } confirmation)
        {
            if (confirmation.WorkerId != workerId || confirmation.Revision != estimate.Revision)
                return Review("現担当・現範囲での残り時間を再確認");

            var used = Consumed(confirmation, entries);
            if (used is null) return Review("確認前後の実績の内訳を確認");
            var remaining = confirmation.Hours - used.Value;
            if (remaining <= 0) return Review("確認した残り時間を消化済みで未完了");

            string? warning = null;
            if (estimate.Progress == 100)
                warning = "未完了で進捗100%と残り時間が不一致";
            else if (estimate.ProgressAlertHours is decimal threshold && provisional is decimal progress
                     && Math.Abs(progress - remaining) >= threshold)
                warning = "本人確認値と進捗による推定の差を再確認";
            return new(remaining, actual, support, "本人確認", warning);
        }

        if (estimate.Revision > 0) return Review("再開・交代・範囲変更後の本人確認が必要");
        if (estimate.Planned is not > 0) return Review("予定時間が未設定");
        if (estimate.Meaning == ProgressMeaning.Missing) return Review("進捗率が未設定");
        if (!estimate.IsStarted && estimate.Progress == 0)
            return new(estimate.Planned, actual, support, "補正済み予定");
        if (provisional is not null)
            return new(provisional, actual, support, "進捗からの暫定推定");
        return Review("残作業を本人に確認");
    }

    // Recompute from the latest complete set of entries on every call. The
    // snapshot detects date corrections across the boundary, not cumulative deltas.
    private static decimal? Consumed(Confirmation confirmation, ActualEntry[] entries)
    {
        decimal used = 0;
        foreach (var entry in entries)
        {
            if (entry.WorkerId != confirmation.WorkerId || entry.SupportId != null) continue;
            if (confirmation.AfterById?.TryGetValue(entry.Id, out var reviewed) == true)
            {
                if (reviewed < 0 || reviewed > entry.Hours) return null;
                used += reviewed;
                continue;
            }

            var previous = confirmation.Snapshot?.FirstOrDefault(e => e.Id == entry.Id);
            var through = confirmation.Through;
            if (previous != null && (previous.Day <= through) != (entry.Day <= through))
                return null;
            if (entry.Day == through && confirmation.At != null && previous != entry)
                return null;
            if (entry.Day > through) used += entry.Hours;
        }
        return used;
    }

    private static string? RemainingSupport(IReadOnlyList<SupportTask> tasks,
        ActualEntry[] entries, out decimal remaining)
    {
        remaining = 0;
        var consumed = entries.Where(e => e.SupportId.HasValue)
            .ToLookup(e => (e.SupportId!.Value, e.WorkerId));
        var assigned = new HashSet<(int, int)>();
        foreach (var task in tasks.Distinct())
        {
            var key = (task.Id, task.WorkerId);
            if (!assigned.Add(key) || task.WorkerId <= 0) return "補助作業の担当・内訳を確認";
            if (task.Completed) continue;
            var hours = task.Hours - consumed[key].Sum(e => e.Hours);
            if (hours <= 0) return "補助作業の予定時間を消化済みで未完了";
            remaining += hours;
        }
        return consumed.Any(g => !assigned.Contains(g.Key)) ? "補助作業の実績の帰属を確認" : null;
    }

    // A parent's estimated hours are a roll-up. Direct time on it still counts,
    // and calls for a decision about any independent work on the parent.
    public static (decimal? Planned, decimal Actual, bool CheckParentWork) AggregateParent(
        Estimate parent, params Estimate[] leaves)
    {
        var entries = UniqueEntries(leaves.Append(parent).SelectMany(x => x.Entries ?? []), out var ambiguous);
        var planned = leaves.Aggregate(0m as decimal?, (total, leaf) => total + leaf.Planned);
        return (planned, entries.Sum(x => x.Hours), ambiguous || parent.Entries?.Count > 0);
    }

    // A conflicting duplicate is not resolved by the order of the input array.
    private static ActualEntry[] UniqueEntries(IEnumerable<ActualEntry> entries, out bool ambiguous)
    {
        var groups = entries.Distinct().GroupBy(e => e.Id).ToArray();
        var unique = groups.Where(g => g.Count() == 1 && g.First().Hours >= 0)
            .Select(g => g.First()).ToArray();
        ambiguous = groups.Length != unique.Length;
        return unique;
    }
}
