namespace Planning;

public sealed record RiskFactor(int WorkId, int WorkerId, string Skill, decimal Remaining,
    int Personal, decimal? MedianRatio, decimal? UpperRatio, bool Started);
public sealed record RiskCase(string ProjectId, DateOnly? Finish, int Personal, bool Conditional,
    int OtherDelayed, string? Problem)
{
    internal IReadOnlyDictionary<string,DateOnly> OtherFinishes { get; init; } = new Dictionary<string,DateOnly>();
}
public sealed record RiskResult(string ProjectId, DateOnly Since, DateOnly AsOf, DateOnly Baseline,
    DateOnly? Deadline, DateOnly? Requested, DateOnly? P50, DateOnly? P80, DateOnly? P90,
    decimal? LatePercent, decimal? RequestLatePercent, string Confidence, string? Hold,
    RiskCase[] Cases, RiskFactor[] Factors, int Excluded, bool Conditional)
{
    public int Samples => Cases.Length;
    public int Unresolved => Cases.Count(c => c.Finish == null);
    public int? BufferDays => P80?.DayNumber - Baseline.DayNumber;
    public int? LateCases => Hold == null && Deadline != null ? Cases.Count(c => c.Finish > Deadline) : null;
    public int? RequestLateCases => Hold == null && Requested != null ? Cases.Count(c => c.Finish > Requested) : null;
}

// A replay uses one complete project as a unit. Keeping its stages together
// avoids inventing independent combinations of errors that were never observed.
public static class DeliveryRisk
{
    public const int MinimumProjects = 5;
    private sealed record Observation(int Worker, string Skill, decimal Actual, decimal Planned);
    private sealed record Ratios(string Project, decimal[] Values, bool[] Personal);

    public static RiskResult Calculate(Plan plan, string projectId, DateOnly since, Change[]? changes = null,
        DateOnly? requested = null, string[]? history = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var today = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        if (since > today) throw new ArgumentException("集計開始日は基準日以前にしてください。");
        changes ??= [];
        var target = plan.Projects.Concat(changes.OfType<Insert>().Select(x => x.Project))
            .FirstOrDefault(p => p.Id == projectId) ?? throw new ArgumentException("対象案件を選択してください。");
        var scope = history?.ToHashSet(StringComparer.Ordinal);
        if (scope != null && (scope.Contains(projectId) || scope.Except(plan.Projects.Select(p => p.Id)).Any()))
            throw new ArgumentException("過去案件には対象以外の取得済み案件IDを指定してください。");
        requested ??= changes.OfType<RequestDate>().LastOrDefault(r => r.ProjectId == projectId)?.Target ?? target.Requested;
        var original = Planner.Calculate(plan,changes);
        if (!Complete(original) || original.Projects[projectId].Finish is not DateOnly baseline)
            throw new InvalidOperationException("予約競合、未配置、入力不足を解消してから試算してください。");
        var tasks = original.Works.Values.Where(w => w.Work.ProjectId == projectId &&
            w.Work.Required && !w.Work.Estimate.Completed).OrderBy(w => w.Work.Id).ToArray();
        if (tasks.Length == 0) throw new ArgumentException("未完了の必須工程がある案件を選択してください。");
        if (tasks.Any(t => string.IsNullOrWhiteSpace(t.Work.Skill) || t.Effort.Remaining is not > 0))
            throw new InvalidOperationException("対象工程の工程コードと残工数を確認してください。");
        var ids = tasks.Select(t => t.Work.Id).ToHashSet();
        var codes = tasks.Select(t => t.Work.Skill).ToHashSet(StringComparer.Ordinal);
        var invalid = ConflictingEntries(plan.Works,token);
        var observations = new List<Ratios>();
        int excluded = 0;
        foreach (var group in plan.Works.Where(w => w.ProjectId != projectId && (scope == null || scope.Contains(w.ProjectId)))
            .GroupBy(w => w.ProjectId).OrderBy(g => g.Key,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (group.Any(w => !w.Estimate.Completed || w.Finished == null || w.Finished > today))
            { excluded++; continue; }

            var evidence = new List<Observation>();
            bool eligible = true;
            foreach (var work in group.Where(w => codes.Contains(w.Skill)))
            {
                if (work.Finished < since || invalid.Contains(work.Id) || Read(work) is not { } observed)
                { eligible = false; break; }
                evidence.Add(observed);
            }
            if (!eligible || !codes.SetEquals(evidence.Select(e => e.Skill))) { excluded++; continue; }
            var bySkill = evidence.ToLookup(e => e.Skill);
            var values = new decimal[tasks.Length];
            var personal = new bool[tasks.Length];
            for (int i=0; i<tasks.Length; i++)
            {
                var work = tasks[i].Work;
                var stage = bySkill[work.Skill];
                personal[i] = stage.Any(o => o.Worker == work.WorkerId);
                var matching = stage.Where(o => !personal[i] || o.Worker == work.WorkerId).ToArray();
                values[i] = matching.Sum(o => o.Actual) / matching.Sum(o => o.Planned);
            }
            observations.Add(new(group.Key,values,personal));
        }

        // Keep all other tasks and changes in the full resource schedule. Vary
        // only remaining effort on target tasks. Never add a second override.
        var common = changes.Where(c => c is not SetRemaining s || !ids.Contains(s.WorkId)).ToArray();
        var preparation = changes.OfType<Reassign>().ToDictionary(a => a.WorkId,a => a.Preparation);
        var activeOthers = original.Works.Values.Where(w => !w.Work.Estimate.Completed && w.Work.ProjectId != projectId)
            .Select(w => w.Work.ProjectId).Distinct().ToArray();
        var cases = new List<RiskCase>();
        bool unsupported = changes.Any(c => c is Handover h && ids.Contains(h.WorkId));
        foreach (var row in observations)
        {
            token.ThrowIfCancellationRequested();
            var personal = row.Personal.Count(p => p);
            if (unsupported)
            {
                cases.Add(new(row.Project,null,personal,false,0,"途中交代の引き継ぎ工数は変動対象外です。"));
                continue;
            }
            var hours = new SetRemaining[tasks.Length];
            for (int i=0; i<tasks.Length; i++)
            {
                decimal remaining = tasks[i].Effort.Remaining!.Value;
                // Avoid manufacturing a slot at a repeating decimal boundary.
                decimal fixedHours = Math.Min(remaining,preparation.GetValueOrDefault(tasks[i].Work.Id));
                decimal value = fixedHours + decimal.Round((remaining-fixedHours) * row.Values[i],12);
                hours[i] = new(tasks[i].Work.Id,value);
            }
            if (hours.Any(h => h.Hours <= 0 || h.Hours > plan.Days * 24m))
            {
                cases.Add(new(row.Project,null,personal,false,0,"残工数が計算期間外です。"));
                continue;
            }
            var replay = Planner.Calculate(plan,[..common,..hours]);
            if (!Complete(replay))
            {
                cases.Add(new(row.Project,null,personal,false,0,
                    replay.Diagnostics.FirstOrDefault(d => d.Code=="InvalidChange")?.Message ??
                    "計算期間・予約・先行条件のため配置できません。"));
                continue;
            }
            var otherDelayed = replay.Projects.Values.Count(p => p.Id != projectId &&
                p.Finish > original.Projects[p.Id].Finish);
            cases.Add(new(row.Project,replay.Projects[projectId].Finish,personal,
                Conditional(replay),otherDelayed,null)
                { OtherFinishes = activeOthers.ToDictionary(id => id,id => replay.Projects[id].Finish!.Value) });
        }

        token.ThrowIfCancellationRequested();
        int n = observations.Count;
        int failed = cases.Count(c => c.Finish == null);
        string? hold = unsupported ? "途中交代を含まない案で再試算してください。" :
            n < MinimumProjects ? $"比較可能な完了案件は{n}件です。全対象工程の実績がある案件が{MinimumProjects}件以上必要です。" :
            failed > 0 ? $"{failed}件を配置できません。計算期間・勤務枠・固定予約を確認してください。" : null;
        int Rank(int percent) => (n*percent+99)/100-1;
        var dates = cases.Select(c => c.Finish).Order().ToArray();
        DateOnly? Percentile(int p) => hold == null ? dates[Rank(p)] : null;
        decimal? Late(DateOnly? due) => hold == null && due.HasValue ?
            decimal.Round(100m*dates.Count(d => d > due)/n,1,MidpointRounding.AwayFromZero) : null;
        var factors = tasks.Select((t,i) =>
        {
            var values = observations.Select(o => o.Values[i]).Order().ToArray();
            return new RiskFactor(t.Work.Id,t.Work.WorkerId,t.Work.Skill,t.Effort.Remaining!.Value,
                observations.Count(o => o.Personal[i]),n < MinimumProjects ? null : values[Rank(50)],
                n < MinimumProjects ? null : values[Rank(80)],t.Work.Estimate.IsStarted);
        }).ToArray();
        bool conditional = Conditional(original) || cases.Any(c => c.Conditional);
        int minPersonal = factors.Min(f => f.Personal);
        bool noSpread = observations.Select(o => o.Values).Skip(1).All(a => a.SequenceEqual(observations[0].Values));
        string confidence = hold != null ? "保留" : n < 10 || minPersonal*2 < n || noSpread ? "低" :
            n >= 20 && minPersonal*5 >= n*4 && !conditional && !factors.Any(f => f.Started) ? "高" : "中";
        return new(projectId,since,today,baseline,target.Deadline,requested,Percentile(50),Percentile(80),
            Percentile(90),Late(target.Deadline),Late(requested),confidence,hold,cases.ToArray(),factors,excluded,conditional);
    }

    // A calculable date past a fixed deadline is a late observation, not a
    // reason to silently drop the slowest outcomes from the distribution.
    private static bool Complete(Result r) => r.Projects.Values.All(p => p.Finish.HasValue &&
        p.State is State.Scheduled or State.Conditional) && !r.Diagnostics.Any(d => d.Code == "InvalidChange");
    private static bool Conditional(Result r) => r.Projects.Values.Any(p => p.State == State.Conditional);

    private static Observation? Read(Work work)
    {
        var estimate = work.Estimate;
        if (work.WorkerId <= 0 || work.ReviewReason != null || estimate.Planned is not > 0 ||
            estimate.Support?.Count > 0 || estimate.PlannedFor is int person && person != work.WorkerId) return null;
        var entries = (estimate.Entries ?? []).DistinctBy(e => e.Id).ToArray();
        if (entries.Any(e => e.Id <= 0 || e.Hours < 0 || e.Day == default || e.Day > work.Finished ||
            e.Hours > 0 && (e.WorkerId != work.WorkerId || e.SupportId != null))) return null;
        var actual = entries.Sum(e => e.Hours);
        return actual > 0 ? new(work.WorkerId,work.Skill,actual,estimate.Planned.Value) : null;
    }

    private static HashSet<int> ConflictingEntries(Work[] works,CancellationToken token)
    {
        var invalid = new HashSet<int>();
        var seen = new Dictionary<int,(int Task, ActualEntry Entry)>();
        foreach (var w in works)
        {
            token.ThrowIfCancellationRequested();
            foreach (var e in w.Estimate.Entries ?? [])
            {
                if (seen.TryAdd(e.Id,(w.Id,e))) continue;
                var prior = seen[e.Id];
                if (prior != (w.Id,e)) { invalid.Add(prior.Task); invalid.Add(w.Id); }
            }
        }
        return invalid;
    }
}
