namespace Planning;

public static partial class Planner
{
    // Each invocation owns its work state; simulations never write through to the input.
    public static Result Calculate(Plan input, params Change[] changes)
    {
        ArgumentNullException.ThrowIfNull(input);
        try
        {
            return new Run(input, changes).Calculate();
        }
        catch (RejectedChange e)
        {
            var baseline = Calculate(input);
            return baseline with
            {
                Changes = changes.ToArray(),
                Diagnostics = [..baseline.Diagnostics, new("InvalidChange", e.Message)]
            };
        }
    }

    private sealed class RejectedChange(string reason) : InvalidOperationException(reason);

    private sealed class Job(Work work, EffortResult effort, int remaining)
    {
        public Work Work = work;
        public int Id => Work.Id;
        public int Owner => Work.WorkerId;
        public EffortResult Effort = effort;
        public int Remaining = remaining;
        public int Held;
        public DateTime Next;
        public State State = State.Scheduled;
        public bool Blocked => State is State.Review or State.Conflict or State.Unplaced;
        public DateOnly? First, Last;
        public decimal Slack = decimal.MaxValue;
        public readonly List<Link> Incoming = [];
        public readonly List<Link> Outgoing = [];
        public readonly Queue<Phase> Phases = new();
    }

    private sealed class Phase(int[] people, Activity activity, int slots, bool continuous)
    {
        public readonly int[] People = people;
        public readonly Activity Activity = activity;
        public readonly bool Continuous = continuous;
        public int Left = slots;
    }

    private sealed partial class Run
    {
        private readonly Plan plan;
        private readonly Change[] changes;
        private readonly Dictionary<string, Project> projects;
        private readonly Dictionary<(string Project, int Worker), int> priorities = [];
        private readonly Dictionary<int, Worker> staff;
        private readonly Dictionary<int, Job> jobs = [];
        private readonly Calendar cal;
        private readonly List<Booking> bookings;
        private readonly List<Diagnostic> notes = [];
        private readonly List<Allocation> assigned = [];
        private readonly Dictionary<(int, DateTime), Booking> holds = [];
        private readonly Dictionary<(int, DateTime), int> used = [];
        private readonly HashSet<(int, DateTime)> supportSlots = [];
        private readonly Dictionary<int, int> extraUsed = [];
        private readonly List<Job> ordered = [];

        public Run(Plan plan, Change[] changes)
        {
            this.plan = plan;
            this.changes = changes.ToArray();
            projects = plan.Projects.ToDictionary(p => p.Id);
            staff = plan.Workers.ToDictionary(w => w.Id);
            bookings = [..plan.Bookings];
            var works = plan.Works.ToDictionary(w => w.Id);
            var edited = new HashSet<int>();
            var overrides = new Dictionary<int, decimal>();
            var transfers = new Dictionary<int, Handover>();
            foreach (var op in changes)
            {
                switch (op)
                {
                    case Insert ins:
                        Require(ins.Task.ProjectId == ins.Project.Id && projects.TryAdd(ins.Project.Id, ins.Project)
                            && works.TryAdd(ins.Task.Id, ins.Task), "割り込み案件または作業IDが重複しています。");
                        break;
                    case RequestDate req:
                        Require(projects.ContainsKey(req.ProjectId), "希望日の対象案件がありません。");
                        projects[req.ProjectId] = projects[req.ProjectId] with { Requested = req.Target };
                        break;
                    case Reprioritize p:
                        Require(staff.ContainsKey(p.WorkerId) && projects.ContainsKey(p.ProjectId), "優先度変更の対象がありません。");
                        priorities[(p.ProjectId, p.WorkerId)] = p.Priority;
                        bookings.RemoveAll(b => b.Kind == BookingKind.Tentative && works[b.WorkId].WorkerId == p.WorkerId
                            && !works[b.WorkId].Estimate.IsStarted);
                        break;
                    case Extra e:
                        Require(staff.TryGetValue(e.WorkerId, out var person) && person.ExtraLimit > 0
                            && e.Hours.Length > 0, "追加勤務の上限または時間帯を確認してください。");
                        Require(!e.FromOffer || person!.Offers?.Any(o => o.WorkerId == e.WorkerId &&
                            o.Approved == e.Approved && o.DayOff == e.DayOff && o.Hours.SequenceEqual(e.Hours)) == true,
                            "追加勤務の候補または承認状態が変わりました。割り込み・再計画から再検索してください。");
                        break;
                    case SetRemaining s:
                    Require(works.ContainsKey(s.WorkId) && s.Hours > 0 && !works[s.WorkId].Estimate.Completed
                            && overrides.TryAdd(s.WorkId, s.Hours), "残作業の変更が不正です。");
                        break;
                    case Move m:
                        var moved = Edit(m.WorkId, true);
                        Require(m.To.Length > 0 && m.To.All(t => t.Start >= plan.Basis.AsOf.DateTime &&
                            t.End > t.Start && (moved.Earliest is null || t.Day >= moved.Earliest)), "移動先が無効です。");
                        works[m.WorkId] = moved with { Start = m.To.Min(t => t.Day) };
                        bookings.AddRange(m.To.Select(t => new Booking(m.WorkId, t, BookingKind.Explicit)));
                        break;
                    case Advance a:
                        var early = Edit(a.WorkId, false);
                        Require(early.Earliest is null || a.Start >= early.Earliest, "外部の着手制限に抵触します。");
                        works[a.WorkId] = early with { Start = a.Start };
                        break;
                    case Reassign a:
                        var work = Edit(a.WorkId, false);
                        var worker = Eligible(work, a.ToWorker);
                        decimal? factor = worker.Factors?.TryGetValue(work.Skill, out var f) == true ? f : null;
                        var quote = Effort.Candidate(work.Estimate, factor, a.Quoted);
                        Require(quote is > 0, "新担当向けの工数を確認してください。");
                        Require(a.Preparation is >= 0 and <= 24 && a.Preparation*4 % 1 == 0,
                            "代行時の準備時間は0～24人時で15分単位にしてください。");
                        works[a.WorkId] = work with { WorkerId = worker.Id, Estimate =
                            work.Estimate with { Planned = quote + a.Preparation, PlannedFor = worker.Id, Confirmation = null } };
                        break;
                    case Handover h:
                        var current = Edit(h.WorkId, false, true);
                        Require(h.Authorized && current.Estimate.IsStarted && h.Remaining > 0 &&
                            h.Preparation >= 0 && h.Meeting > 0 && h.Training >= 0, "途中交代の許可と引き継ぎ時間を確認してください。");
                        Eligible(current, h.ToWorker);
                        Require(staff.ContainsKey(current.WorkerId), "旧担当者が未登録です。");
                        transfers.Add(current.Id, h);
                        break;
                    default:
                        throw new RejectedChange("未対応の変更です。");
                }
            }

            cal = new Calendar(plan, changes.OfType<Extra>());
            foreach (var w in works.Values.OrderBy(x => x.Id))
            {
                if (!projects.ContainsKey(w.ProjectId)) throw new ArgumentException("案件が未登録です。");
                var effort = Effort.Resolve(w.Estimate, w.WorkerId);
                if (overrides.TryGetValue(w.Id, out var revised))
                {
                    Require(!transfers.ContainsKey(w.Id) && w.Estimate.PlannedFor.GetValueOrDefault(w.WorkerId) == w.WorkerId,
                        "担当変更と残工数の指定が競合しています。");
                    effort = effort with { Remaining = revised, Source = "仮案の残工数", Warning = null };
                }
                var job = jobs[w.Id] = new Job(w, effort, cal.Slots(effort.Remaining ?? 0m));
                if (w.ReviewReason is { } reason) Flag(job, State.Review, "InputUnknown", reason);
                if (w.Estimate.Completed)
                {
                    job.Last = w.Finished;
                    if (job.Last is null) Flag(job, State.Review, "MissingFinish", "完了日を確認してください。");
                    continue;
                }
                if (transfers.TryGetValue(w.Id, out var h))
                {
                    Require(effort.Support == 0, "既存の引き継ぎとの対応を確認してください。");
                    job.Work = w with { WorkerId = h.ToWorker };
                    job.Effort = effort with { Remaining = h.Remaining, Source = "新担当確認", Warning = null,
                        Support = h.Preparation + 2 * h.Meeting + h.Training };
                    job.Remaining = cal.Slots(h.Remaining);
                    Add([w.WorkerId], Activity.Preparation, h.Preparation);
                    Add([w.WorkerId, h.ToWorker], Activity.Meeting, h.Meeting, true);
                    Add([h.ToWorker], Activity.Training, h.Training);
                }
                if (job.Effort.Remaining is null or <= 0)
                    Flag(job, State.Review, "RemainingUnknown", job.Effort.Source);
                if (job.Effort.Warning is { } message) notes.Add(new("EffortWarning", message, job.Id));
                if (!staff.TryGetValue(job.Owner, out var member) || !member.Complete || !member.Skills.Contains(w.Skill))
                    Flag(job, State.Review, "WorkerUnknown", "担当資格または稼働枠を確認してください。");
                if (!job.Blocked && job.Effort.Support > 0 && !transfers.ContainsKey(w.Id))
                    LoadSupport(job);
                Add([job.Owner], Activity.Main, job.Effort.Remaining ?? 0, w.Continuous);
                void Add(int[] people, Activity activity, decimal hours, bool continuous = false)
                {
                    if (hours > 0) job.Phases.Enqueue(new(people, activity, cal.Slots(hours), continuous));
                }
            }
            foreach (var move in changes.OfType<Move>())
            {
                var j = jobs[move.WorkId];
                var slots = move.To.SelectMany(cal.Times).ToArray();
                Require(slots.Length == j.Remaining && slots.Distinct().Count() == slots.Length &&
                    move.To.Sum(s => s.Hours) == slots.Length * cal.Unit,
                    "移動先は重複のない必要時間分の予約を指定してください。");
            }
            BuildGraph();

            Work Edit(int id, bool allowExplicit, bool allowStarted = false)
            {
                Require(edited.Add(id) && works.ContainsKey(id), "変更対象が重複または未登録です。");
                var task = works[id];
                Require(!task.Estimate.Completed && (allowStarted || !task.Estimate.IsStarted), "着手済みの担当と開始日は固定です。");
                Require(!bookings.Any(b => b.WorkId == id && (b.Kind == BookingKind.Fixed ||
                    (!allowExplicit && b.Kind == BookingKind.Explicit))), "固定または明示予約を変更できません。");
                bookings.RemoveAll(b => b.WorkId == id);
                return task;
            }

            Worker Eligible(Work task, int worker)
            {
                Require(staff.TryGetValue(worker, out var target) && target.Complete && target.Skills.Contains(task.Skill)
                    && task.WorkerId != worker, "新担当者の資格・勤務枠を確認してください。");
                return target!;
            }
        }

        private static void Require(bool condition, string reason)
        {
            if (!condition) throw new RejectedChange(reason);
        }

        private void Flag(Job job, State state, string code, string message, int? other = null)
        {
            if (state > job.State) job.State = state;
            notes.Add(new(code, message, job.Id, other));
        }

        private void BuildGraph()
        {
            foreach (var link in plan.Links.Distinct().OrderBy(x => x.Before).ThenBy(x => x.After))
            {
                if (link.Delay < 0) throw new ArgumentException("遅延日数は非負で指定してください。");
                if (!jobs.TryGetValue(link.After, out var next)) continue;
                if (!jobs.TryGetValue(link.Before, out var prior))
                {
                    Flag(next, State.Review, "MissingDependency", "先行作業を取得できません。", link.Before);
                    continue;
                }
                prior.Outgoing.Add(link);
                next.Incoming.Add(link);
            }
            var count = jobs.Values.ToDictionary(j => j.Id, j => j.Incoming.Count);
            var queue = new Queue<Job>(jobs.Values.Where(j => count[j.Id] == 0));
            while (queue.TryDequeue(out var job))
            {
                ordered.Add(job);
                foreach (var edge in job.Outgoing)
                    if (--count[edge.After] == 0) queue.Enqueue(jobs[edge.After]);
            }
            foreach (var j in jobs.Values.Where(j => count[j.Id] != 0))
                Flag(j, State.Review, "Cycle", "循環または循環に依存する作業です。", j.Incoming.First().Before);
            foreach (var j in ordered)
                foreach (var edge in j.Incoming.Where(x => jobs[x.Before].Blocked))
                    Flag(j, State.Review, "DependencyUnknown", "先行作業の見込みを確認してください。", edge.Before);
        }
    }
}
