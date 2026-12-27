namespace Planning;

public sealed record RiskRow(Result Result, RiskResult Risk, bool IsBaseline, decimal Overtime, decimal Holiday,
    int Reassignments, decimal Preparation, decimal PeakLoad, decimal Imbalance, int OtherDelayed,
    int OtherLateCases, string? Hold)
{
    public bool Pending => Risk.Conditional || Result.Changes.OfType<Extra>().Any(e => !e.Approved);
    public decimal Added => Overtime + Holiday;
    public int ChangedTickets { get; init; }
    public int WorsenedCases { get; init; }
    public int OtherSlips { get; init; }
}

public sealed record RiskComparison(RiskRow Baseline, RiskRow[] Rows, RiskRow? Best, RiskRow? Pending,
    string? Hold, int Evaluated, bool Truncated, decimal Preparation);

public static class RiskRanking
{
    public static RiskComparison Calculate(Plan plan, string projectId, DateOnly since,
        Insert? interruption = null, DateOnly? requested = null, string[]? history = null,
        decimal preparation = 0, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (preparation is < 0 or > 24 || preparation*4 % 1 != 0)
            throw new ArgumentException("準備時間は0～24人時で15分単位にしてください。");
        var projects = plan.Projects.Concat(interruption == null ? [] : new[] { interruption.Project }).ToArray();
        if (!projects.Any(p => p.Id == projectId) || projects.Select(p => p.Id).Distinct().Count() != projects.Length)
            throw new ArgumentException("対象案件と割り込みの案件IDを確認してください。");
        var deadlines = projects.ToDictionary(p => p.Id,p => p.Deadline);
        Change[] common = interruption == null ? [] : [interruption];
        var basic = Planner.Calculate(plan,common);
        var risk = DeliveryRisk.Calculate(plan,projectId,since,common,requested,history,token);
        var prior = risk.Cases.ToDictionary(c => c.ProjectId);
        var active = basic.Works.Values.Where(w => !w.Work.Estimate.Completed && w.Work.ProjectId != projectId)
            .Select(w => w.Work.ProjectId).Distinct().ToArray();
        bool Protected(string id, DateOnly before, DateOnly after) =>
            after > before && (deadlines[id] is not DateOnly limit || after > limit);
        var standard = new Calendar(plan,[]);
        var baseline = Describe(basic,risk,true,0);
        string? blocked = risk.Hold ?? (risk.Deadline == null && risk.Requested == null ?
            "合意納期または希望日を指定してください。" : null);
        if (blocked != null) return new(baseline,[baseline],null,null,blocked,0,false,preparation);

        var set = Recommendations.ForRisk(plan,projectId,interruption,preparation,token);
        var rows = new List<RiskRow> { baseline };
        foreach (var c in set.Candidates)
        {
            token.ThrowIfCancellationRequested();
            var candidate = DeliveryRisk.Calculate(plan,projectId,since,c.Result.Changes,requested,history,token);
            rows.Add(Describe(c.Result,candidate,false,c.ChangedTickets));
        }
        token.ThrowIfCancellationRequested();
        // Do not spend a shift or change people for a tie on all delivery outcomes.
        // Compare raw event counts over identical history, never rounded percentages.
        var ranked = rows.OrderBy(r => r.Hold != null)
            .ThenBy(r => Outcome(r.Risk))
            .ThenBy(r => r.IsBaseline ? 0 : 1)
            .ThenBy(r => r.OtherLateCases).ThenBy(r => r.OtherDelayed).ThenBy(r => r.OtherSlips)
            .ThenBy(r => r.Risk.Confidence switch { "高" => 0, "中" => 1, _ => 2 })
            .ThenBy(r => r.Preparation + r.Added).ThenBy(r => r.Holiday)
            .ThenBy(r => r.Reassignments).ThenBy(r => r.PeakLoad).ThenBy(r => r.Imbalance)
            .ThenBy(r => r.ChangedTickets).ThenBy(r => r.Risk.P80).ThenBy(r => r.Risk.P90)
            .ThenBy(r => r.Result.Changes.Length).ToArray();
        var best = ranked.FirstOrDefault(r => !r.Pending && r.Hold == null);
        var pending = ranked.FirstOrDefault(r => r.Pending && r.Hold == null &&
            Outcome(r.Risk).CompareTo(Outcome(best?.Risk ?? risk)) < 0);
        return new(baseline,ranked,best,pending,best == null ? baseline.Hold : null,
            set.Evaluated,set.Truncated,preparation);

        RiskRow Describe(Result result,RiskResult forecast,bool isBase,int changed)
        {
            int late = 0, damaged = 0, slips = 0;
            bool mismatch = forecast.Samples != risk.Samples;
            foreach (var sample in forecast.Cases)
            {
                if (!prior.TryGetValue(sample.ProjectId,out var reference)) { mismatch=true; continue; }
                if (sample.Finish == null) continue;
                if (sample.OtherFinishes.Any(p => p.Value > deadlines[p.Key])) late++;
                if (sample.OtherFinishes.Any(p => reference.OtherFinishes.TryGetValue(p.Key,out var d) &&
                    Protected(p.Key,d,p.Value))) damaged++;
                if (sample.OtherFinishes.Any(p => reference.OtherFinishes.TryGetValue(p.Key,out var d) && p.Value > d)) slips++;
            }
            bool later = active.Any(id => Protected(id,basic.Projects[id].Finish!.Value,result.Projects[id].Finish!.Value));
            string? hold = forecast.Hold;
            if (hold == null && mismatch) hold = "比較対象の履歴が不一致";
            if (hold == null && !result.Feasible) hold = "固定納期などの制約に抵触";
            if (hold == null && (later || damaged > 0)) hold = "他案件の納期超過が発生・悪化、または納期未設定の案件が後退";
            if (hold == null && !isBase && forecast.Baseline > risk.Baseline &&
                (risk.Deadline ?? risk.Requested) < forecast.Baseline) hold = "対象の計画日が期限を超えて後退";
            var extra = result.Changes.OfType<Extra>().ToArray();
            var (peak,spread) = Load(plan,result,extra.Length==0 ? standard : new Calendar(plan,extra));
            return new(result,forecast,isBase,
                result.Allocations.Where(a => a.Shift == Shift.Overtime).Sum(a => a.Period.Hours),
                result.Allocations.Where(a => a.Shift == Shift.Holiday).Sum(a => a.Period.Hours),
                result.Changes.OfType<Reassign>().Count(),result.Changes.OfType<Reassign>().Sum(a => a.Preparation),
                peak,spread,active.Count(id => result.Projects[id].Finish > basic.Projects[id].Finish),late,hold)
                { ChangedTickets=changed,WorsenedCases=damaged,OtherSlips=slips };
        }
    }

    private static (int Late,int Requested,int Delay,int RequestDelay) Outcome(RiskResult r)
    {
        int LateDays(DateOnly? date) => date.HasValue ? Math.Max(0,r.Baseline.DayNumber-date.Value.DayNumber) : 0;
        return (r.LateCases ?? 0,r.RequestLateCases ?? 0,LateDays(r.Deadline),LateDays(r.Requested));
    }

    // Use the same two-week window across alternatives. Idle staff with real
    // capacity count, but a person with no shifts cannot reduce the average.
    private static (decimal Peak,decimal Spread) Load(Plan plan,Result result,Calendar calendar)
    {
        var until = calendar.Now.Date.AddDays(Math.Min(14,plan.Days));
        var spent = result.Allocations.Where(a => a.Period.Start < until)
            .GroupBy(a => a.WorkerId).ToDictionary(g => g.Key,g => g.Sum(a => a.Period.Hours));
        var rates = new List<decimal>();
        foreach (var person in plan.Workers.Where(w => w.Complete))
        {
            int regular=0,extra=0;
            foreach (var (at,capacity) in calendar.Open[person.Id])
            {
                if (at >= until) break;
                if (capacity.Extra) extra++; else regular++;
            }
            decimal hours = calendar.Unit * (regular + Math.Min(extra,calendar.ExtraCaps[person.Id]));
            if (hours > 0) rates.Add(100m*spent.GetValueOrDefault(person.Id)/hours);
        }
        if (rates.Count == 0) return (0,0);
        decimal mean = rates.Average();
        decimal spread = (decimal)Math.Sqrt((double)rates.Average(r => (r-mean)*(r-mean)));
        return (decimal.Round(rates.Max(),2),decimal.Round(spread,2));
    }
}
