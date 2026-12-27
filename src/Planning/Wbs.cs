namespace Planning;

// Phase numbers start at 1. Only an explicitly named worker may carry a
// per-phase assessment in place of a registered skill and coefficient.
public sealed record WbsPhase(string Name, decimal Percent, string Skill, int? WorkerId,
    int[] Predecessors, int TrackerId = 1, decimal? Factor = null);
public sealed record WbsRequest(string ProjectId, string Subject, DateOnly Start,
    decimal StandardHours, WbsPhase[] Phases)
{
    public bool Urgent { get; init; }
    public bool Single { get; init; }
    public string? NewProjectName { get; init; }
}
public sealed record WbsLine(int Number, int WorkId, WbsPhase Phase, int WorkerId,
    decimal Factor, decimal Standard, decimal Planned, DateOnly Start, DateOnly Due);
public sealed record WbsResult(WbsRequest Request, WbsLine[] Lines, Result Before, Result After)
{
    public Plan? ScheduledPlan { get; init; }
}

public static class Wbs
{
    private sealed record Candidate(Worker Worker, decimal Factor, decimal Planned, DateTime AvailableEnd);

    public static WbsResult Generate(Plan plan, WbsRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(request);
        token.ThrowIfCancellationRequested();
        Validate(plan,request);
        var standard = Distribute(request.StandardHours,request.Phases);
        request = request with
        {
            Phases = request.Phases.Select(p => p with { Predecessors = [..p.Predecessors] }).ToArray()
        };
        var before = Planner.Calculate(plan);
        // The new project's first ticket will supply the missing mandatory work.
        if (before.Works.Values.Any(w => w.State != State.Scheduled) ||
            before.Projects.Values.Any(p => p.Id != request.ProjectId && p.State != State.Scheduled) ||
            before.Diagnostics.Any(d => d.Code == "FixedDeadline"))
            throw new InvalidOperationException("既存工程の未配置・競合・入力不足や固定納期を解消してください。");

        var calendar = new Calendar(plan,[]);
        var usedIds = plan.Works.Select(w => w.Id).ToHashSet();
        int nextId = usedIds.DefaultIfEmpty().Max();
        var lines = new WbsLine[request.Phases.Length];
        var staged = plan;
        var result = before;
        for (int i = 0; i < lines.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var phase = request.Phases[i];
            do { nextId = nextId == int.MaxValue ? 1 : nextId + 1; } while (!usedIds.Add(nextId));
            var links = phase.Predecessors.Select(n => new Link(lines[n-1].WorkId,nextId)).ToArray();
            var release = links.Select(l => calendar.Next(result.Works[l.Before].Finish!.Value,0))
                .Append(request.Start).Max();
            // Always look up qualifications in the original roster. A manual
            // assessment for one task does not qualify this worker for any other.
            var candidates = Candidates(plan,calendar,result,phase,standard[i],release,token);
            (int Violations, int Days, DateTime End, decimal Hours, int Worker)? best = null;
            Plan? chosenPlan = null;
            Result? chosen = null;
            int tried = 0;
            foreach (var c in candidates)
            {
                token.ThrowIfCancellationRequested();
                // Bound normal search cost but try the next eligible person
                // if the first few all fail a reservation or dependency check.
                if (chosen != null && tried >= (plan.Works.Length >= 100 ? 2 : 3)) break;
                tried++;
                var worker = c.Worker.Id;
                var estimate = new Estimate(c.Planned,standard[i],Initial:c.Planned,PlannedFor:worker);
                var work = new Work(nextId,request.ProjectId,worker,estimate,phase.Skill,
                    Start:request.Start,Earliest:request.Start,Urgent:request.Urgent);
                var trial = staged with
                {
                    Works = [..staged.Works,work], Links = [..staged.Links,..links],
                    Workers = phase.Factor == null ? staged.Workers : staged.Workers.Select(w =>
                        w.Id != worker || w.Skills.Contains(phase.Skill) ? w :
                        w with { Skills = [..w.Skills,phase.Skill] }).ToArray()
                };
                var outcome = Planner.Calculate(trial);
                if (!Complete(outcome)) continue;
                int violations = 0, days = 0;
                foreach (var other in plan.Projects)
                {
                    if (other.Id == request.ProjectId) continue;
                    var prior = before.Projects[other.Id].Finish!.Value;
                    var finish = outcome.Projects[other.Id].Finish!.Value;
                    var limit = other.Deadline is { } due && due > prior ? due : prior;
                    if (finish <= limit) continue;
                    violations++;
                    days += finish.DayNumber - limit.DayNumber;
                }
                var end = outcome.Allocations.Where(a => a.WorkId == nextId).Max(a => a.Period.End);
                var score = (violations,days,end,c.Planned,worker);
                if (best.HasValue && score.CompareTo(best.Value) >= 0) continue;
                best = score;
                chosenPlan = trial;
                chosen = outcome;
                lines[i] = new(i+1,nextId,phase,worker,c.Factor,standard[i],c.Planned,
                    outcome.Works[nextId].Start!.Value,outcome.Works[nextId].Finish!.Value);
            }
            if (chosen == null) throw new InvalidOperationException($"工程 {i+1}「{phase.Name}」" +
                (tried == 0 ? "の担当者・技能・能力係数と勤務枠を確認してください。" :
                    "を配置できません。先行関係、固定予約、納期、計算期間と稼働枠を確認してください。"));
            staged = chosenPlan!;
            result = chosen;
        }

        // New parallel work can change earlier phases. Replay the actual dates
        // intended for registration because start/due dates affect queue order.
        for (int pass = 0; pass <= lines.Length; pass++)
        {
            token.ThrowIfCancellationRequested();
            var works = staged.Works.ToArray();
            bool changed = false;
            for (int i = 0; i < lines.Length; i++)
            {
                var task = result.Works[lines[i].WorkId];
                var line = lines[i] = lines[i] with { Start = task.Start!.Value, Due = task.Finish!.Value };
                if (task.Work.Start == line.Start && task.Work.Due == line.Due) continue;
                changed = true;
                works[plan.Works.Length+i] = task.Work with { Start = line.Start, Due = line.Due };
            }
            if (!changed) return new(request,lines,before,result) { ScheduledPlan = staged };
            staged = staged with { Works = works };
            result = Planner.Calculate(staged);
            if (!Complete(result)) break;
        }
        throw new InvalidOperationException("登録予定日で再計算した結果が安定しません。工程順と担当者を確認してください。");
    }

    private static bool Complete(Result result) => result.Feasible &&
        result.Works.Values.All(w => w.State == State.Scheduled && w.Finish != null &&
            (w.Work.Estimate.Completed || w.Start != null));

    private static IEnumerable<Candidate> Candidates(Plan plan, Calendar calendar, Result current,
        WbsPhase phase, decimal standard, DateOnly start, CancellationToken token)
    {
        var list = new List<Candidate>();
        var assigned = current.Allocations.ToLookup(a => a.WorkerId);
        foreach (var person in plan.Workers)
        {
            token.ThrowIfCancellationRequested();
            if (person.Id <= 0 || !person.Complete || phase.WorkerId != null && person.Id != phase.WorkerId) continue;
            if (phase.Factor == null && !person.Skills.Contains(phase.Skill)) continue;
            var factor = phase.Factor ?? person.Factors?.GetValueOrDefault(phase.Skill);
            if (factor is not > 0 || factor > plan.Days * 24m / standard) continue;
            decimal planned = decimal.Ceiling(standard * factor.Value * 4) / 4m;
            if (planned <= 0) continue;
            var end = DateTime.MaxValue;
            if (phase.WorkerId == null)
            {
                // Estimate completion from residual normal slots. The full
                // planner below decides whether a different queue order works.
                var used = assigned[person.Id].SelectMany(a => calendar.Times(a.Period)).ToHashSet();
                int needed = calendar.Slots(planned);
                foreach (var (at,capacity) in calendar.Open[person.Id])
                {
                    if (capacity.Shift != Shift.Regular || DateOnly.FromDateTime(at) < start || used.Contains(at)) continue;
                    if (--needed == 0) { end = at.AddMinutes(calendar.Minutes); break; }
                }
            }
            list.Add(new(person,factor.Value,planned,end));
        }
        return list.OrderBy(c => c.AvailableEnd).ThenBy(c => c.Planned).ThenBy(c => c.Worker.Id);
    }

    public static decimal[] Distribute(decimal standardHours, WbsPhase[] phases)
    {
        ValidatePhases(standardHours,phases);
        // raw is in hundredths of an hour. Largest remainder preserves the
        // input total exactly, including fractional percentages and ties.
        var raw = phases.Select(p => standardHours * p.Percent).ToArray();
        var units = raw.Select(decimal.Floor).ToArray();
        int left = (int)(standardHours * 100 - units.Sum());
        foreach (int i in Enumerable.Range(0,units.Length).OrderByDescending(i => raw[i] - units[i]).Take(left))
            units[i]++;
        if (units.Any(n => n <= 0) || units.Sum() != standardHours * 100)
            throw new ArgumentException("配分後の標準工数が各工程で0.01人時以上になるようにしてください。");
        return units.Select(n => n / 100).ToArray();
    }

    private static bool Text(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value == value.Trim() && !value.Any(char.IsControl);

    private static void Validate(Plan plan, WbsRequest request)
    {
        if (request.Single && request.Phases.Length != 1)
            throw new ArgumentException("単票で追加する場合は工程を1件にしてください。");
        if (request.NewProjectName != null && (!Text(request.NewProjectName) || request.NewProjectName.Length > 255 ||
            plan.Works.Any(w => w.ProjectId == request.ProjectId)))
            throw new ArgumentException("新規案件の名前と作成先を確認してください。");
        if (!Text(request.ProjectId) || !plan.Projects.Any(p => p.Id == request.ProjectId))
            throw new ArgumentException("対象プロジェクトを選択してください。");
        if (!Text(request.Subject) || request.Subject.Length > 255)
            throw new ArgumentException("親チケットの件名は改行を含まない255文字以内で指定してください。");
        int offset = request.Start.DayNumber - DateOnly.FromDateTime(plan.Basis.AsOf.DateTime).DayNumber;
        if (offset < 0 || offset >= plan.Days)
            throw new ArgumentException("着手可能日は基準日以降、計算期間内に指定してください。");
    }

    private static void ValidatePhases(decimal standardHours, WbsPhase[] phases)
    {
        if (standardHours <= 0 || standardHours > decimal.MaxValue / 100 ||
            decimal.Round(standardHours,2) != standardHours)
            throw new ArgumentException("標準見積は小数点以下2桁以内の正の人時で指定してください。");
        if (phases is not { Length: >= 1 and <= 30 })
            throw new ArgumentException("工程は1～30件で指定してください。");
        for (int i = 0; i < phases.Length; i++)
        {
            var p = phases[i];
            if (p == null || !Text(p.Name) || p.Name.Length > 255 || !Text(p.Skill) || p.TrackerId <= 0 ||
                p.Percent is <= 0 or > 100 || p.WorkerId <= 0 || p.Factor <= 0 || p.Factor != null && p.WorkerId == null)
                throw new ArgumentException($"工程 {i+1} の名称・配分率・工程コード・トラッカー・担当者・係数を確認してください。係数の入力には担当指定が必要です。");
            if (p.Predecessors == null || p.Predecessors.Any(n => n < 1 || n > i) ||
                p.Predecessors.Distinct().Count() != p.Predecessors.Length)
                throw new ArgumentException($"工程 {i+1} の先行工程には、この行より前の工程番号を重複なく指定してください。");
        }
        if (phases.Sum(p => p.Percent) != 100m)
            throw new ArgumentException("工程の配分率の合計は100%にしてください。");
    }
}
