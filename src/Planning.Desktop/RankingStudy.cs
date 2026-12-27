using System.Globalization;

namespace Planning.Desktop;

internal static class RankingStudy
{
    // Keep the immediately usable decision first even if an unapproved shift is faster.
    public static RiskRow[] DisplayRows(RiskComparison comparison) =>
        comparison.Rows.OrderBy(x => ReferenceEquals(x,comparison.Best) ? 0 : x.IsBaseline ? 1 :
            ReferenceEquals(x,comparison.Pending) ? 2 : 3).ToArray();

    public static string Title(RiskRow row,DisplayNames names) =>
        row.IsBaseline ? row.Result.Changes.Any(c => c is Insert) ? "割り込み受入・対策なし" : "現行計画" :
        Recommendations.Title(row.Result,names.Worker,names.Project);
    public static string Label(RiskComparison comparison,RiskRow row) =>
        comparison.Hold != null || row.Hold != null ? "保留" :
        ReferenceEquals(row,comparison.Best) ? row.IsBaseline ? "維持" : "推奨" :
        ReferenceEquals(row,comparison.Pending) ? "承認候補" : row.Pending ? "承認待ち" : row.IsBaseline ? "基準" : "比較";
    private static string Value(decimal? value) => value?.ToString("0.##",CultureInfo.InvariantCulture) ?? "";
    public static string Percent(decimal? value) => value == null ? "—" : Value(value)+"%";
    public static string Reason(RiskComparison comparison,RiskRow row)
    {
        if ((comparison.Hold ?? row.Hold) is { } hold) return hold;
        var a = comparison.Baseline.Risk;
        var b = row.Risk;
        if (row.IsBaseline) return ReferenceEquals(row,comparison.Best)
            ? "承認不要で超過件数や計画上の遅れを改善する案がないため、現行の配置を維持します。"
            : "対策を追加する前の比較基準です。";
        var parts = new List<string>();
        if (a.LateCases.HasValue)
            parts.Add($"納期超過 {a.LateCases} → {b.LateCases}件（{b.Samples}件中）");
        if (a.RequestLateCases.HasValue)
            parts.Add($"希望日超過 {a.RequestLateCases} → {b.RequestLateCases}件");
        if (b.Baseline != a.Baseline)
            parts.Add($"完了 {a.Baseline:M/d} → {b.Baseline:M/d}");
        if (row.OtherDelayed > 0) parts.Add($"他案件の完了が{row.OtherDelayed}件後退");
        if (row.Preparation > 0) parts.Add($"代行準備 {Value(row.Preparation)}h込み");
        if (row.Pending) parts.Add("追加勤務の承認が必要");
        if (b.Factors.Any(f => f.Personal < b.Samples))
            parts.Add("同じ工程の他担当者の実績を一部または全部に使用");
        return string.Join("。",parts)+"。";
    }
    public static string Csv(RiskComparison comparison,DisplayNames names)
    {
        static string D(DateOnly? date) => date?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) ?? "";
        var lines = new List<string>
        {
            "案件ID,案件名,判定,対策,基準日,履歴開始日,履歴件数,計画完了,合意納期,納期超過率%,希望日,希望日超過率%,P80,P90,信頼度,他案件後退,他案件超過例,他案件悪化例,他案件後退例,代行件数,準備人時,残業人時,休日人時,承認待ち,最大負荷率%,負荷標準偏差pt,変更チケット数,代行1件あたり準備人時,評価案数,探索上限,根拠"
        };
        foreach (var row in DisplayRows(comparison))
        {
            var r = row.Risk;
            string[] fields = [r.ProjectId,names.Project(r.ProjectId),Label(comparison,row),Title(row,names),
                D(r.AsOf),D(r.Since),Value(r.Samples),D(r.Baseline),D(r.Deadline),Value(r.LatePercent),
                D(r.Requested),Value(r.RequestLatePercent),D(r.P80),D(r.P90),r.Confidence,
                Value(row.OtherDelayed),Value(row.OtherLateCases),Value(row.WorsenedCases),Value(row.OtherSlips),Value(row.Reassignments),
                Value(row.Preparation),Value(row.Overtime),Value(row.Holiday),row.Pending ? "あり" : "なし",
                Value(row.PeakLoad),Value(row.Imbalance),Value(row.ChangedTickets),Value(comparison.Preparation),
                Value(comparison.Evaluated),comparison.Truncated ? "到達" : "なし",Reason(comparison,row)];
            lines.Add(string.Join(",",fields.Select(Report.Cell)));
        }
        return string.Join("\r\n",lines)+"\r\n";
    }
}
