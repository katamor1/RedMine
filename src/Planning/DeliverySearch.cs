namespace Planning;

public static partial class Recommendations
{
    // Search for an earlier finish even if all commitments are already met.
    // The interruption, if any, is common to the baseline and every candidate.
    public static RecommendationSet ForDelivery(Plan plan, string projectId, Insert? interruption = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return Search(plan, interruption, projectId, cancellationToken);
    }

    private static bool ImprovesDelivery(string target, Dictionary<string, Project> projects,
        Result baseline, Result candidate)
    {
        if (!(candidate.Projects[target].Finish < baseline.Projects[target].Finish)) return false;
        foreach (var prior in baseline.Projects.Values)
        {
            if (prior.Id == target) continue;
            var after = candidate.Projects[prior.Id].Finish;
            // A weekend overrun can measure zero working days. Compare actual dates.
            if (after > prior.Finish && (projects[prior.Id].Deadline is not DateOnly due || after > due))
                return false;
        }
        return true;
    }

    private static IEnumerable<Change> DeliveryChoices(Plan plan, IEnumerable<Reprioritize> priorities,
        IEnumerable<Reassign> substitutes, IEnumerable<Extra> offers, IEnumerable<Move> moves)
    {
        // Give weekend and public holiday slots a turn even with many earlier weekday offers.
        bool Holiday(Extra e) => e.Hours.Any(t => t.Day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            plan.Holidays?.Contains(t.Day) == true);
        var shifts = offers.ToLookup(Holiday);
        return Interleave<Change>(priorities, substitutes, shifts[false], shifts[true], moves);
    }

    private static IEnumerable<(Trial, Trial)> DeliveryPairs(Trial[] trials)
    {
        // At most 32 single trials. Interleave kinds so a long list of substitutes
        // cannot use the entire pair budget before a second shift is considered.
        var pairs = new List<(Trial, Trial)>();
        for (int i = 0; i < trials.Length; i++)
        for (int j = i + 1; j < trials.Length; j++)
        {
            var a = trials[i].Change;
            var b = trials[j].Change;
            if (a is Reassign x && b is Reassign y && x.WorkId == y.WorkId ||
                a is Move m && b is Move n && m.WorkId == n.WorkId ||
                a is Extra left && b is Extra right && left.WorkerId == right.WorkerId &&
                Overlap(left.Hours.Concat(right.Hours))) continue;
            pairs.Add((trials[i], trials[j]));
        }
        var groups = pairs.GroupBy(p =>
            (Assignments: Count<Reassign>(p), Shifts: Count<Extra>(p)));
        return Interleave(groups.Select(g => g.AsEnumerable()).ToArray());

        static int Count<T>((Trial a, Trial b) pair) where T : Change =>
            (pair.a.Change is T ? 1 : 0) + (pair.b.Change is T ? 1 : 0);
    }
}
