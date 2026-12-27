namespace Planning;

public static partial class Planner
{
    private sealed partial class Run
    {
        private IEnumerable<DateTime> FreeBefore(Job job, DateOnly limit, bool initial)
        {
            var owner = job.Owner;
            if (!cal.Open.TryGetValue(owner, out var slots)) yield break;
            int availableExtra = cal.ExtraCaps[owner];
            if (!initial) availableExtra -= assigned.Count(a => a.WorkerId == owner && a.WorkId != job.Id
                && a.Shift is Shift.Overtime or Shift.Holiday);
            foreach (var (t, cap) in slots)
            {
                var day = DateOnly.FromDateTime(t);
                if (day > limit) yield break;
                if (day < job.Work.Earliest || cap.Shift == Shift.Reserve && !job.Work.Urgent) continue;
                if (holds.TryGetValue((owner, t), out var hold) && hold.WorkId != job.Id) continue;
                if (!initial && used.TryGetValue((owner, t), out var other) &&
                    (other != job.Id || supportSlots.Contains((owner,t)))) continue;
                if (cap.Extra && availableExtra-- <= 0) continue;
                yield return t;
            }
        }

        // The predicted late finish is deliberately not a lower bound for this pass.
        // A predecessor has to fit before the *required* start of its successor.
        private Dictionary<int, Margin> Backward(bool requested)
        {
            var margins = new Dictionary<int, Margin>();
            var latest = new Dictionary<int, DateOnly>();
            foreach (var j in ordered.AsEnumerable().Reverse())
            {
                if (j.Blocked || j.Work.Estimate.Completed) continue;
                var project = projects[j.Work.ProjectId];
                var limit = requested ? project.Requested : project.Deadline;
                if (latest.TryGetValue(j.Id, out var constraint) && (!limit.HasValue || constraint < limit))
                    limit = constraint;
                if (!limit.HasValue) continue;
                var free = FreeBefore(j, limit.Value, false).ToArray();
                margins[j.Id] = new(limit.Value, free.Length * cal.Unit, j.Remaining * cal.Unit);
                if (free.Length < j.Remaining || j.Remaining == 0) continue;
                int first = free.Length - j.Remaining;
                if (j.Work.Continuous)
                {
                    while (first >= 0 && free[first].AddMinutes((j.Remaining-1) * cal.Minutes) != free[first+j.Remaining-1])
                        first--;
                    if (first < 0)
                    {
                        notes.Add(new("NoContinuousSlot", "期限内の連続枠が不足しています。", j.Id));
                        continue;
                    }
                }
                DateOnly start = DateOnly.FromDateTime(free[first]);
                var fixedStart = bookings.Where(b => b.WorkId == j.Id && b.Kind == BookingKind.Fixed)
                    .Select(b => (DateOnly?)b.Period.Day).Min();
                if (fixedStart.HasValue && fixedStart < start) start = fixedStart.Value;
                foreach (var link in j.Incoming)
                {
                    var required = link.FinishOnly ? limit.Value : cal.Previous(start, link.Delay);
                    if (!latest.TryGetValue(link.Before, out var prev) || required < prev)
                        latest[link.Before] = required;
                }
            }
            return margins;
        }

        private Result Summarize()
        {
            var agreed = Backward(false);
            var requests = Backward(true);
            var works = jobs.Values.ToDictionary(j => j.Id, j =>
                new WorkResult(j.Work, j.Effort, j.State, j.First, j.Blocked ? null : j.Last,
                    agreed.GetValueOrDefault(j.Id), requests.GetValueOrDefault(j.Id)));
            var output = new Dictionary<string, ProjectResult>();
            foreach (var project in projects.Values.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                var mandatory = works.Values.Where(w => w.Work.ProjectId == project.Id && w.Work.Required).ToArray();
                var state = mandatory.Length == 0 || project.ApprovalUnknown ? State.Review : mandatory.Max(w => w.State);
                var date = state is State.Scheduled or State.Conditional ? mandatory.Max(w => w.Finish) : null;
                var wait = date.HasValue && project.Approval > date;
                if (wait) date = project.Approval;
                if (project.FixedDeadline && date > project.Deadline)
                    notes.Add(new("FixedDeadline", $"案件 {project.Id} の固定納期を超過します。"));
                output[project.Id] = new(project.Id, date, state,
                    cal.Late(date, project.Deadline), cal.Late(date, project.Requested), wait);
            }
            return new(plan.Basis, works, output, MergeAssignments(), notes.ToArray(), changes);
        }

        private Allocation[] MergeAssignments()
        {
            var result = new List<Allocation>();
            foreach (var slot in assigned.OrderBy(a => a.WorkerId).ThenBy(a => a.Period.Start))
            {
                if (result.Count > 0 && result[^1] is var last && last.WorkId == slot.WorkId &&
                    last.WorkerId == slot.WorkerId && last.Activity == slot.Activity && last.Shift == slot.Shift &&
                    last.Period.Day == slot.Period.Day && last.Period.End == slot.Period.Start)
                    result[^1] = last with { Period = new(last.Period.Start, slot.Period.End) };
                else
                    result.Add(slot);
            }
            return result.ToArray();
        }
    }
}
