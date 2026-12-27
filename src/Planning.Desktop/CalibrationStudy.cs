using System.Globalization;

namespace Planning.Desktop;

internal static class CalibrationStudy
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static CalibrationResult Calculate(Workspace ws,WbsDraft draft,DateOnly since) =>
        CalculateFrom(ws,draft,since,"");

    internal static CalibrationResult CalculateFrom(Workspace ws,WbsDraft draft,DateOnly since,string projects)
    {
        if (ws.Stale) throw new InvalidOperationException("取得結果が古くなりました。再同期してください。");
        var phases = draft.Phases();
        Wbs.Distribute(10000,phases);
        var plan = ws.CurrentInput;
        var ids = projects.Split([',','、','，',' ','　'],StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (ids.Count > 0)
        {
            if (ids.Except(plan.Projects.Select(p => p.Id)).Any())
                throw new ArgumentException("集計する案件IDは取得済みの案件から選んでください。");
            plan = plan with { Works = plan.Works.Where(w => ids.Contains(w.ProjectId)).ToArray() };
        }
        return Calibration.Analyze(plan, phases.Select(p => p.Skill).ToArray(),since);
    }

    internal static decimal[] Rates(WbsDraft draft,CalibrationResult result)
    {
        var stages = draft.Phases();
        Wbs.Distribute(10000,stages);
        var target = result.Shares.ToDictionary(s => s.Skill,s => s.Percent);
        if (!stages.Select(s => s.Skill).ToHashSet().SetEquals(target.Keys) || target.Values.Sum() != 100m)
            throw new InvalidOperationException("工程構成が変わりました。実績を集計し直してください。");
        var values = new decimal[stages.Length];
        foreach (var group in Enumerable.Range(0,stages.Length).GroupBy(i => stages[i].Skill))
        {
            var parts = Calibration.Allocate(target[group.Key],group.Select(i => stages[i].Percent).ToArray());
            if (parts.Any(p => p == 0)) throw new ArgumentException("同一コードの配分が小さすぎます。工程を見直してください。");
            int n = 0;
            foreach (var i in group) values[i] = parts[n++];
        }
        return values;
    }

    public static void Apply(Workspace ws,WbsDraft draft,CalibrationResult result,FactorAdvice[] selected,bool shares)
    {
        if (WbsOutput.Hold(ws,draft.ProjectId) is { } hold) throw new InvalidOperationException(hold);
        if (selected.Length == 0 && !shares) throw new ArgumentException("適用する係数または工程配分を選択してください。");
        var phases = draft.Phases();
        var rates = shares ? Rates(draft,result) : null;
        var plan = ws.Plan;
        var choices = result.Factors.ToHashSet();
        var applied = new HashSet<(int,string)>();
        foreach (var a in selected)
        {
            int index = Array.FindIndex(plan.Workers,w => w.Id == a.WorkerId);
            if (index < 0 || !choices.Contains(a) || !applied.Add((a.WorkerId,a.Skill)) ||
                !phases.Any(p => p.Skill == a.Skill) || a.Proposed is not (>= 0.5m and <= 2m))
                throw new InvalidOperationException("対象の係数と工程を確認し、再集計してください。");
            var person = plan.Workers[index];
            var factors = person.Factors?.ToDictionary() ?? [];
            if (factors.GetValueOrDefault(a.Skill) != (a.Current ?? 0))
                throw new InvalidOperationException("能力設定が変わりました。実績を集計し直してください。");
            factors[a.Skill] = a.Proposed.Value;
            plan.Workers[index] = person with
            {
                Factors = factors, Skills = person.Skills.Append(a.Skill).Distinct().ToArray()
            };
        }
        // Commit only after all selections and rate splits have been validated.
        // Revise replays the existing scenarios without replacing estimated hours.
        if (selected.Length > 0) ws.Revise(plan);
        if (rates != null)
            for (int i=0; i<rates.Length; i++) draft.Rows[i].Percent = rates[i].ToString("0.##",Culture);
    }

    public static string Csv(CalibrationResult result,DisplayNames names)
    {
        static string N(decimal? number) => number?.ToString("0.####",Culture) ?? "";
        var rows = new List<string> { "区分,担当者ID,担当者,工程コード,件数,案件数,標準人時,本人実績人時,現在係数,推定係数,推定配分率%,判定" };
        void Add(params string[] fields) => rows.Add(string.Join(",",fields.Select(Report.Cell)));
        foreach (var f in result.Factors)
            Add("係数",N(f.WorkerId),names.Worker(f.WorkerId),f.Skill,N(f.Tickets),N(f.Projects),
                N(f.Standard),N(f.Actual),N(f.Current),N(f.Proposed),"",f.Reason);
        foreach (var s in result.Shares)
            Add("配分","","",s.Skill,"",N(result.CompleteProjects),"","","","",N(s.Percent),"");
        Add("集計","","","",N(result.UsedTickets),N(result.CompleteProjects),"","","","","","実績有効件数・配分対象案件数");
        foreach (var (reason,count) in result.Exclusions.OrderBy(e => e.Key,StringComparer.Ordinal))
            Add("除外","","","",N(count),"","","","","","",reason);
        return string.Join("\r\n",rows) + "\r\n";
    }
}
