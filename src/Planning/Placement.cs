namespace Planning;

public static partial class Planner
{
    private sealed partial class Run
    {
        public Result Calculate()
        {
            Protect();
            foreach (var job in jobs.Values.Where(j => !j.Blocked && j.Remaining > 0))
            {
                var limit = projects[job.Work.ProjectId].Deadline ?? job.Work.Due;
                if (limit.HasValue)
                    job.Slack = (FreeBefore(job, limit.Value, initial: true).Count() - job.Remaining) * cal.Unit;
            }
            var queue = ordered.Where(j => !j.Blocked && j.Remaining > 0)
                .OrderByDescending(j => j.Work.Urgent)
                .ThenByDescending(j => j.Work.Estimate.IsStarted)
                .ThenByDescending(Priority)
                .ThenBy(j => j.Slack)
                .ThenBy(j => j.Work.Due ?? DateOnly.MaxValue)
                .ThenBy(j => j.Id).ToList();

            // A later reserve on this day can absorb flexible emergencies. Count only
            // free slots after calendars and protected reservations have been applied.
            var reserve = staff.Values.Where(w => w.Reserve is { Length: > 0 })
                .SelectMany(w => cal.Open[w.Id].Where(s => s.Value.Shift == Shift.Reserve)
                    .Select(s => (w.Id, Time: s.Key)))
                .ToLookup(s => (s.Id, DateOnly.FromDateTime(s.Time)), s => s.Time);
            foreach (var t in cal.Timeline)
            {
                if (queue.Count == 0) break;
                var day = DateOnly.FromDateTime(t);
                // Revalidate protected slots before any lower-priority work gets them.
                foreach (var j in queue)
                {
                    if (!holds.TryGetValue((j.Owner, t), out var b) || b.WorkId != j.Id) continue;
                    if (!Ready(j, day) || j.Blocked)
                    {
                        if (b.Kind == BookingKind.Tentative)
                        {
                            holds.Remove((j.Owner, t));
                            j.Held--;
                            if (!notes.Any(n => n.WorkId == j.Id && n.Code == "Replanned"))
                                notes.Add(new("Replanned", "先行条件により仮置きを再配置", j.Id));
                        }
                        else if (!j.Blocked)
                            Flag(j, b.Kind == BookingKind.Fixed ? State.Conflict : State.Review,
                                "ReservationBlocked", "先行条件と予約が競合しています。", j.Incoming.FirstOrDefault()?.Before);
                    }
                }
                foreach (var j in queue)
                {
                    if (j.Blocked || t < j.Next || !Ready(j, day)) continue;
                    var phase = j.Phases.Peek();
                    var length = phase.Continuous ? phase.Left : 1;
                    if (phase.Activity == Activity.Main && j.Held >= phase.Left &&
                        (!holds.TryGetValue((j.Owner, t), out var hold) || hold.WorkId != j.Id)) continue;
                    if (!CanUse(j, phase, t, length)) continue;
                    if (j.Work.Urgent && phase.Activity == Activity.Main && !phase.Continuous &&
                        cal.Open[j.Owner][t].Shift != Shift.Reserve && !holds.ContainsKey((j.Owner, t)) &&
                        reserve.Contains((j.Owner, day)))
                    {
                        int available = reserve[(j.Owner, day)].Count(slot => slot > t &&
                            !holds.ContainsKey((j.Owner, slot)) && !used.ContainsKey((j.Owner, slot)));
                        // Two incidents assigned to one person cannot both rely on the same reserve.
                        int demand = queue.Where(q => q.Work.Urgent && q.Owner == j.Owner && !q.Blocked &&
                                q.Phases.Count > 0 && Ready(q, day))
                            .Sum(q => q.Phases.Peek().Left);
                        if (available >= demand) continue;
                    }
                    Commit(j, phase, t, length);
                }
                queue.RemoveAll(j => j.Blocked || j.Phases.Count == 0);
            }
            foreach (var job in ordered)
            {
                if (job.Blocked) continue;
                var unresolved = job.Incoming.FirstOrDefault(l => jobs[l.Before].Blocked);
                if (unresolved != null)
                    Flag(job, State.Review, "DependencyUnknown", "先行工程が未確定です。", unresolved.Before);
                else if (job.Last is null)
                    Flag(job, State.Unplaced, "NoCapacity", "期間内に必要な作業枠がありません。");
                else
                {
                    foreach (var link in job.Incoming)
                    {
                        var before = jobs[link.Before];
                        if (link.FinishOnly && before.Last > job.Last) job.Last = before.Last;
                        if (before.State == State.Conditional) job.State = State.Conditional;
                    }
                }
            }
            return Summarize();
        }

        private int Priority(Job job)
        {
            int original = projects[job.Work.ProjectId].Priority;
            return job.Work.Estimate.IsStarted ? original :
                priorities.GetValueOrDefault((job.Work.ProjectId, job.Owner), original);
        }

        private void LoadSupport(Job j)
        {
            var estimate = j.Work.Estimate;
            foreach (var group in (estimate.Support ?? []).Distinct().Where(s => !s.Completed).GroupBy(s => s.Id))
            {
                var people = group.Select(x => x.WorkerId).Order().ToArray();
                var hours = group.Select(s => s.Hours - (estimate.Entries ?? []).Distinct()
                    .Where(e => e.SupportId == s.Id && e.WorkerId == s.WorkerId).Sum(e => e.Hours)).Distinct().ToArray();
                if (hours.Length != 1 || people.Any(p => !staff.TryGetValue(p, out var w) || !w.Complete))
                {
                    Flag(j, State.Review, "SupportUnknown", "支援者または共通の作業時間を確認してください。");
                    return;
                }
                j.Phases.Enqueue(new(people, Activity.Support, cal.Slots(hours[0]), people.Length > 1));
            }
        }

        private void Protect()
        {
            foreach (var b in bookings.Distinct().OrderByDescending(b => b.Kind).ThenBy(b => b.Period.Start).ThenBy(b => b.WorkId))
            {
                if (!jobs.TryGetValue(b.WorkId, out var j)) throw new ArgumentException("予約の対象が未登録です。");
                if (j.Work.Estimate.Completed || !staff.ContainsKey(j.Owner)) continue;
                foreach (var t in cal.Times(b.Period))
                {
                    if (!j.Blocked && b.Kind == BookingKind.Tentative && j.Held >= j.Remaining) break;
                    if (!cal.Open[j.Owner].ContainsKey(t))
                    {
                        if (b.Kind != BookingKind.Tentative && !j.Blocked)
                            Flag(j, b.Kind == BookingKind.Fixed ? State.Conflict : State.Review,
                                "Unavailable", "予約と不在・勤務外の時間が重なっています。");
                        continue;
                    }
                    if (holds.TryGetValue((j.Owner, t), out var prior))
                    {
                        if (prior.WorkId == j.Id || b.Kind == BookingKind.Tentative) continue;
                        if (!j.Blocked)
                        {
                            Flag(j, State.Conflict, "DoubleBooked", $"予約が重複しています {t:MM/dd HH:mm}", prior.WorkId);
                            Flag(jobs[prior.WorkId], State.Conflict, "DoubleBooked", $"予約が重複しています {t:MM/dd HH:mm}", j.Id);
                        }
                        continue;
                    }
                    holds[(j.Owner, t)] = b;
                    j.Held++;
                }
            }
        }

        private bool Ready(Job j, DateOnly day)
        {
            if (day < j.Work.Earliest || day < j.Work.Start) return false;
            foreach (var link in j.Incoming)
            {
                if (link.FinishOnly) continue;
                var prior = jobs[link.Before];
                if (prior.Last is null || cal.Next(prior.Last.Value, link.Delay) > day) return false;
            }
            return true;
        }

        private bool CanUse(Job job, Phase phase, DateTime start, int count)
        {
            foreach (int worker in phase.People)
            {
                int extra = extraUsed.GetValueOrDefault(worker);
                for (int i = 0; i < count; i++)
                {
                    var t = start.AddMinutes(i * cal.Minutes);
                    if (!cal.Open[worker].TryGetValue(t, out var cap) || used.ContainsKey((worker, t))) return false;
                    if (cap.Shift == Shift.Reserve && !job.Work.Urgent) return false;
                    if (cap.Extra && ++extra > cal.ExtraCaps[worker]) return false;
                    if (holds.TryGetValue((worker, t), out var b) && b.WorkId != job.Id) return false;
                }
            }
            return true;
        }

        private void Commit(Job job, Phase phase, DateTime start, int count)
        {
            job.First ??= DateOnly.FromDateTime(start);
            job.Next = start.AddMinutes(count * cal.Minutes);
            foreach (var worker in phase.People)
            {
                for (int i = 0; i < count; i++)
                {
                    var t = start.AddMinutes(i * cal.Minutes);
                    var cap = cal.Open[worker][t];
                    if (cap.Conditional) job.State = State.Conditional;
                    if (cap.Extra) extraUsed[worker] = extraUsed.GetValueOrDefault(worker) + 1;
                    used.Add((worker, t), job.Id);
                    if (phase.Activity != Activity.Main) supportSlots.Add((worker, t));
                    if (holds.ContainsKey((worker, t))) job.Held--;
                    assigned.Add(new(job.Id, worker, new(t, t.AddMinutes(cal.Minutes)), phase.Activity, cap.Shift));
                }
            }
            phase.Left -= count;
            if (phase.Left == 0) job.Phases.Dequeue();
            if (job.Phases.Count == 0)
                job.Last = DateOnly.FromDateTime(start.AddMinutes(count * cal.Minutes).AddTicks(-1));
        }
    }
}
