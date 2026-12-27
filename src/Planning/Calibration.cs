namespace Planning;

public sealed record FactorAdvice(int WorkerId, string Skill, decimal? Current, decimal? Proposed,
    int Tickets, int Projects, decimal Standard, decimal Actual, string Reason);
public sealed record ShareAdvice(string Skill, decimal Percent);
public sealed record CalibrationResult(FactorAdvice[] Factors, ShareAdvice[] Shares, int CompleteProjects,
    int ConsideredProjects, int UsedTickets, int SkippedTickets, Dictionary<string,int> Exclusions);

// Learns from completed leaves only. Planned hours are already person-specific,
// so neither the estimator nor the standardization step below reads them.
public static class Calibration
{
    private sealed record Observation(Work Task, decimal Actual);

    public static CalibrationResult Analyze(Plan plan, string[] skills, DateOnly since, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var today = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        if (since > today) throw new ArgumentException("集計開始日は基準日以前にしてください。");
        if (skills.Length is < 1 or > 30 || skills.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("工程コードを確認してください。");
        string[] codes = skills.Distinct(StringComparer.Ordinal).ToArray();
        var workers = plan.Workers.ToDictionary(w => w.Id);
        var excluded = new Dictionary<string,int>();
        void Skip(string label) => excluded[label] = excluded.GetValueOrDefault(label) + 1;

        // Identical entries inside one ticket are counted once. A conflicting ID
        // disqualifies both tickets, independent of enumeration order.
        var seen = new Dictionary<int,(int Task, ActualEntry Entry)>();
        var invalid = new HashSet<int>();
        foreach (var task in plan.Works)
        {
            token.ThrowIfCancellationRequested();
            foreach (var e in task.Estimate.Entries ?? [])
            {
                if (seen.TryAdd(e.Id,(task.Id,e))) continue;
                var prior = seen[e.Id];
                if (prior != (task.Id,e)) { invalid.Add(prior.Task); invalid.Add(task.Id); }
            }
        }
        var valid = new Dictionary<int,Observation>();
        foreach (var w in plan.Works)
        {
            token.ThrowIfCancellationRequested();
            var estimate = w.Estimate;
            if (!estimate.Completed) { Skip("未完了"); continue; }
            if (w.Finished is not DateOnly day || day < since || day > today) { Skip("期間外・完了日不明"); continue; }
            if (!codes.Contains(w.Skill)) { Skip("対象外の工程"); continue; }
            if (w.WorkerId <= 0 || !workers.ContainsKey(w.WorkerId)) { Skip("名簿外・担当なし"); continue; }
            if (w.ReviewReason != null || invalid.Contains(w.Id)) { Skip("要確認・実績ID不整合"); continue; }
            var entries = (estimate.Entries ?? []).DistinctBy(e => e.Id).ToArray();
            if (entries.Any(e => e.Id <= 0 || e.Hours < 0 || e.Day > day || e.Day == default))
            { Skip("実績日・時間の不整合"); continue; }
            if (estimate.Support?.Count > 0 || entries.Any(e => e.Hours > 0 && (e.WorkerId != w.WorkerId || e.SupportId != null)))
            { Skip("他者実績・支援あり"); continue; }
            decimal actual = entries.Sum(e => e.Hours);
            if (actual <= 0) { Skip("実績なし"); continue; }
            valid.Add(w.Id, new(w,actual));
        }

        var advice = new List<FactorAdvice>();
        var factors = new Dictionary<(int,string),decimal>();
        foreach (var group in valid.Values.GroupBy(o => (o.Task.WorkerId,o.Task.Skill))
            .OrderBy(g => Array.IndexOf(codes,g.Key.Skill)).ThenBy(g => g.Key.WorkerId))
        {
            token.ThrowIfCancellationRequested();
            var (id,code) = group.Key;
            decimal? current = workers[id].Factors?.GetValueOrDefault(code);
            if (current is <= 0) current = null;
            var samples = group.Where(o => o.Task.Estimate.Standard is > 0).ToArray();
            int n = samples.Length;
            int projects = samples.Select(o => o.Task.ProjectId).Distinct().Count();
            decimal? proposed = null;
            string reason;
            if (n == 0) reason = "標準工数なし";
            else if (n < 3 || projects < 2) reason = "3件・2案件未満";
            else
            {
                var ratios = samples.Select(o => o.Actual / o.Task.Estimate.Standard!.Value).Order().ToArray();
                decimal median = ratios[(n-1)/2] / 2 + ratios[n/2] / 2;
                if (median is < 0.5m or > 2m) reason = "範囲外・要確認";
                else
                {
                    proposed = decimal.Round(median,2,MidpointRounding.AwayFromZero);
                    reason = !workers[id].Skills.Contains(code) ? "担当可否を確認" :
                        current == proposed ? "変更なし" : "補正候補";
                }
            }
            if ((proposed ?? current) is decimal factor) factors[group.Key] = factor;
            advice.Add(new(id,code,current,proposed,n,projects,samples.Sum(o => o.Task.Estimate.Standard!.Value),
                samples.Sum(o => o.Actual),reason));
        }

        // One vote per complete project. Keep partial projects for person-level
        // evidence but never let missing stages inflate a project's other shares.
        int complete = 0, considered = 0;
        var totals = new decimal[codes.Length];
        foreach (var project in plan.Works.GroupBy(w => w.ProjectId))
        {
            token.ThrowIfCancellationRequested();
            if (!project.Any(w => codes.Contains(w.Skill))) continue;
            considered++;
            var amounts = new decimal[codes.Length];
            bool usable = true;
            foreach (var w in project)
            {
                if (!valid.TryGetValue(w.Id,out var observation) || !factors.TryGetValue((w.WorkerId,w.Skill),out var f))
                { usable = false; break; }
                amounts[Array.IndexOf(codes,w.Skill)] += observation.Actual / f;
            }
            if (!usable || amounts.Any(a => a <= 0)) continue;
            decimal total = amounts.Sum();
            for (int i=0; i<codes.Length; i++) totals[i] += amounts[i] / total;
            complete++;
        }
        ShareAdvice[] shares = [];
        if (complete >= 3 && codes.Length >= 2)
        {
            var rates = Allocate(100,totals);
            if (rates.All(p => p > 0))
                shares = codes.Select((code,i) => new ShareAdvice(code,rates[i])).ToArray();
        }
        return new(advice.ToArray(),shares,complete,considered,valid.Count,plan.Works.Length-valid.Count,excluded);
    }

    // Largest remainder in hundredths of one percentage point. Also used to
    // split a repeated skill back across its original WBS rows.
    public static decimal[] Allocate(decimal total, decimal[] weights)
    {
        if (total is <= 0 or > 100 || decimal.Round(total,2) != total || weights.Length == 0 ||
            weights.Any(w => w is <= 0 or > 1000000)) throw new ArgumentException("工程の配分を確認してください。");
        decimal sum = weights.Sum();
        var exact = weights.Select(w => total * 100 * w / sum).ToArray();
        var units = exact.Select(decimal.Floor).ToArray();
        int left = (int)(total*100-units.Sum());
        foreach (var index in Enumerable.Range(0,weights.Length).OrderByDescending(i => exact[i]-units[i]).Take(left))
            units[index]++;
        return units.Select(n => n/100).ToArray();
    }
}
