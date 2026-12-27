using System.Globalization;

namespace Planning.Desktop;

internal static class RiskStudy
{
    public static string Csv(RiskResult result, DisplayNames names) => Export(result,names,"通常勤務");

    internal static string Export(RiskResult result, DisplayNames names, string scenario)
    {
        static string D(DateOnly? d) => d?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) ?? "";
        static string N(decimal? v) => v?.ToString("0.####",CultureInfo.InvariantCulture) ?? "";
        var r = result;
        var lines = new List<string>
        {
            "区分,案件ID,案件名,計画,基準日,履歴開始日,基準完了,P50,P80,P90,合意納期,納期超過率%,希望日,希望日超過率%,信頼度,比較件数,除外件数,配置不能,勤務承認待ち,過去案件ID,試算完了,他案件後退数,工程ID,工程コード,担当者ID,残人時,本人件数,倍率P50,倍率P80,備考"
        };
        void Add(string type, string[] details)
        {
            string[] columns = [type,r.ProjectId,names.Project(r.ProjectId),scenario,D(r.AsOf),D(r.Since),
                D(r.Baseline),D(r.P50),D(r.P80),D(r.P90),D(r.Deadline),N(r.LatePercent),D(r.Requested),
                N(r.RequestLatePercent),r.Confidence,N(r.Samples),N(r.Excluded),N(r.Unresolved),
                r.Conditional ? "あり" : "なし",..details];
            lines.Add(string.Join(",",columns.Select(Report.Cell)));
        }
        Add("集計",["","","","","","","","","","",r.Hold ?? "過去案件の再現による推定"]);
        foreach (var c in r.Cases)
            Add("再現",[c.ProjectId,D(c.Finish),c.Finish == null ? "" : N(c.OtherDelayed),"","","","","","","",
                c.Problem ?? (c.Conditional ? "勤務承認待ち" : "")]);
        foreach (var f in r.Factors)
            Add("工程",["","","",N(f.WorkId),f.Skill,N(f.WorkerId),N(f.Remaining),N(f.Personal),
                N(f.MedianRatio),N(f.UpperRatio),f.Started ? "着手済み" : "未着手"]);
        return string.Join("\r\n",lines)+"\r\n";
    }

    public static string Reply(RiskResult result, DisplayNames names,string scenario)
    {
        var r = result;
        string title = $"{names.Project(r.ProjectId)}（{scenario}）　計画上の完了見込み {r.Baseline:yyyy/MM/dd}。";
        if (r.Hold != null) return title + " 遅延リスクは算出保留です。" + r.Hold;
        string late = r.LatePercent is decimal p ? $"合意納期 {r.Deadline:M/d} を超えたのは{r.LateCases}/{r.Samples}件（{p:0.#}%）。" : "合意納期は未設定です。";
        string wish = r.RequestLatePercent is decimal q ? $"希望日 {r.Requested:M/d} の超過率は{q:0.#}%。" : "";
        return title + $" 過去{r.Samples}案件の再現で{late}{wish} " +
            $"中央値は{r.P50:yyyy/MM/dd}、8割が完了する日は{r.P80:yyyy/MM/dd}、9割は{r.P90:yyyy/MM/dd}。信頼度は{r.Confidence}。" +
            (r.Conditional ? " 追加勤務の承認が必要です。" : "") + " 実績に基づく試算であり、納期の保証はありません。";
    }
}
