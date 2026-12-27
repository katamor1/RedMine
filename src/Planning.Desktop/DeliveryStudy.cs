using System.Globalization;

namespace Planning.Desktop;

internal enum DeliveryMode { Baseline, Schedule, Substitute, Overtime, Holiday, Combined }

internal sealed record DeliveryImpact(string ProjectId, DateOnly? Deadline, DateOnly? Original, DateOnly Baseline,
    DateOnly Finish, bool ApprovalWait)
{
    public bool Late => Finish > Deadline;
    public bool LostSlack => Original < Deadline && Finish == Deadline;
    public bool Changed => Original != Finish || Baseline != Finish;
    public string Status => Deadline == null ? "納期未定" : Late ? $"超過 {Finish.DayNumber - Deadline.Value.DayNumber}日" :
        LostSlack ? "余裕消失" : Deadline == Finish ? "納期当日" : $"余裕 {Deadline.Value.DayNumber - Finish.DayNumber}日";
}

internal sealed record DeliveryOption(DeliveryMode Mode, string Label, Result Result, DateOnly Finish,
    bool Conditional, decimal Overtime, decimal Holiday, int Reassignments, DeliveryImpact[] Others,
    bool? DeadlineMet, bool? RequestMet)
{
    public int OtherLate => Others.Count(o => o.Late);
    public int OtherDelayed => Others.Count(o => o.Original < o.Finish);
    public int Unknown => Others.Count(o => o.Deadline == null);
    public bool NeedsExtra => Overtime + Holiday > 0;
    public string Approval => Conditional ? "承認待ち" : NeedsExtra ? "承認済み" : "追加なし";
    public string RequestStatus => RequestMet switch { true => "希望日内", false => "希望日超過", _ => "希望日未定" };
    public string PromiseStatus => DeadlineMet switch { true => "納期内", false => "納期超過", _ => "納期未定" };
}

// A read-only comparison on one plan. Requested is a question about the forecast,
// never a replacement for an agreed deadline or a scheduling constraint.
internal sealed class DeliveryStudy
{
    private readonly Plan plan;
    private readonly Result before;
    private readonly DisplayNames names;
    private readonly Insert? interruption;
    public Project Target { get; }
    public DateOnly? Requested { get; }
    public DeliveryOption[] Rows { get; }
    public int Evaluated { get; }
    public bool Truncated { get; }
    public DateOnly? Original => before.Projects.GetValueOrDefault(Target.Id)?.Finish;
    public DateOnly Baseline => Rows[0].Finish;
    public DateOnly Earliest => Rows.Min(r => r.Finish);
    public DateOnly WithoutPending => Rows.Where(r => !r.Conditional).Min(r => r.Finish);
    public string Scope => $"{Evaluated}案を検査" + (Truncated ? "（探索上限に到達）" : "") + "。最短日は検査した範囲での見込みです。";

    public static DeliveryStudy Calculate(Plan plan, string projectId, Insert? interruption = null,
        DateOnly? requested = null, DisplayNames? names = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = plan.Projects.FirstOrDefault(p => p.Id == projectId) ??
            (interruption?.Project.Id == projectId ? interruption.Project : throw new ArgumentException("対象案件を選んでください。"));
        if (target != interruption?.Project && !plan.Works.Any(w => w.ProjectId == projectId && w.Required && !w.Estimate.Completed))
            throw new InvalidOperationException("対象案件に未完了の必須工程がありません。");
        var set = Recommendations.ForDelivery(plan,projectId,interruption,cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(plan,target,interruption,requested ?? target.Requested,names ?? new(),set);
    }

    private DeliveryStudy(Plan input, Project target, Insert? insert, DateOnly? requested, DisplayNames display, RecommendationSet set)
    {
        plan = input;
        Target = target;
        Requested = requested;
        names = display;
        interruption = insert;
        before = set.Before;
        Evaluated = set.Evaluated;
        Truncated = set.Truncated;
        static bool Complete(Result result) => result.Feasible && result.Projects.Values.All(p => p.Finish.HasValue);
        if (!Complete(before) || !Complete(set.Baseline))
            throw new InvalidOperationException("通常勤務または割り込み受入後に未解決の条件があります。「設定・診断」と「割り込み・再計画」で確認してください。");
        _ = Planner.Compare(plan,before,set.Baseline);
        var projects = insert == null ? plan.Projects : [..plan.Projects,insert.Project];
        DeliveryOption Row(Result r, bool baseline)
        {
            DateOnly finish = r.Projects[target.Id].Finish!.Value;
            var affected = projects.Where(p => p.Id != target.Id).Select(p => new DeliveryImpact(p.Id,p.Deadline,
                before.Projects.GetValueOrDefault(p.Id)?.Finish,set.Baseline.Projects[p.Id].Finish!.Value,
                r.Projects[p.Id].Finish!.Value,r.Projects[p.Id].ApprovalWait))
                .OrderByDescending(p => p.Late).ThenByDescending(p => p.Changed).ThenBy(p => p.ProjectId,StringComparer.Ordinal).ToArray();
            var overtime = r.Allocations.Where(a => a.Shift == Shift.Overtime).Sum(a => a.Period.Hours);
            var holiday = r.Allocations.Where(a => a.Shift == Shift.Holiday).Sum(a => a.Period.Hours);
            int subs = r.Changes.Count(c => c is Reassign);
            bool schedule = r.Changes.Any(c => c is Move or Reprioritize);
            var modes = new List<DeliveryMode>();
            if (schedule) modes.Add(DeliveryMode.Schedule);
            if (subs > 0) modes.Add(DeliveryMode.Substitute);
            if (overtime > 0) modes.Add(DeliveryMode.Overtime);
            if (holiday > 0) modes.Add(DeliveryMode.Holiday);
            var mode = baseline ? DeliveryMode.Baseline : modes.Count == 1 ? modes[0] : DeliveryMode.Combined;
            string label = mode switch
            {
                DeliveryMode.Baseline => insert == null ? "通常勤務" : "受入・対策なし",
                DeliveryMode.Schedule => "日程・優先順",
                DeliveryMode.Substitute => "未着手の代行",
                DeliveryMode.Overtime => "平日残業",
                DeliveryMode.Holiday => "休日出勤",
                _ => "組み合わせ"
            };
            bool pending = r.Changes.OfType<Extra>().Any(e => !e.Approved) || r.Works.Values.Any(w => w.State == State.Conditional);
            return new(mode,label,r,finish,pending,overtime,holiday,subs,affected,
                target.Deadline.HasValue ? finish <= target.Deadline : null, requested.HasValue ? finish <= requested : null);
        }
        var options = set.Candidates.Select(c => Row(c.Result,false))
            .GroupBy(r => (r.Mode,r.Conditional)).OrderBy(g => g.Key.Mode).ThenBy(g => g.Key.Conditional);
        var rows = new List<DeliveryOption> { Row(set.Baseline,true) };
        foreach (var group in options)
        {
            var ranked = group.OrderBy(r => r.Finish).ThenBy(r => r.OtherLate).ThenBy(r => r.OtherDelayed)
                .ThenBy(r => r.Others.Count(p => p.LostSlack)).ThenBy(r => r.Overtime + r.Holiday)
                .ThenBy(r => r.Reassignments).ThenBy(r => r.Result.Changes.Length);
            var first = ranked.First();
            rows.Add(first);
            // Keep the fastest recovery for the entire portfolio as well, if the
            // fastest answer for this project would leave another project overdue.
            if (first.OtherLate > 0 && ranked.FirstOrDefault(r => r.OtherLate == 0) is { } recovery)
                rows.Add(recovery);
        }
        Rows = rows.ToArray();
    }

    private static string Day(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "未定";
    private string Name(string id) => names.Project(id);
    public string ImpactText(DeliveryImpact p)
    {
        var start = p.Original.HasValue ? Day(p.Original) : "新規";
        var dates = interruption == null ? $"{start} → {Day(p.Finish)}" : $"{start} → {Day(p.Baseline)} → {Day(p.Finish)}";
        var due = p.Deadline.HasValue ? $"納期 {Day(p.Deadline)}、" : "";
        return $"「{Name(p.ProjectId)}」 {dates}（{due}{p.Status}{(p.ApprovalWait ? "、外部承認が前提" : "")}）";
    }

    public string Reply(DeliveryOption row)
    {
        if (!Rows.Any(r => ReferenceEquals(r,row))) throw new InvalidOperationException("同じ試算の案を選択してください。");
        var details = new Report(plan,before,row.Result,row.Label,names);
        var lines = new List<string>
        {
            $"「{Name(Target.Id)}」の納期回答案　{plan.Basis.AsOf:yyyy-MM-dd HH:mm}時点（社内用）",
            interruption == null ? $"通常勤務での完了見込みは{Day(Baseline)}です。" :
                $"割り込み前は{(Original.HasValue ? Day(Original) : "対象外")}、受入後の対策なしでは{Day(Baseline)}の見込みです。",
        };
        if (row.Mode != DeliveryMode.Baseline)
            lines.Add($"{row.Label}での完了見込みは{Day(row.Finish)}です。基準より{Baseline.DayNumber - row.Finish.DayNumber}暦日早まります。");
        lines.Add($"合意納期 {Day(Target.Deadline)}（{row.PromiseStatus}）" +
            (Requested.HasValue ? $"　希望日 {Day(Requested)}（{row.RequestStatus}）" : ""));
        if (row.Result.Projects[Target.Id].ApprovalWait) lines.Add($"{Day(row.Finish)}の外部承認が前提です。");
        if (row.NeedsExtra && !row.Conditional) lines.Add("追加勤務は承認済みの枠を使用します。");
        lines.AddRange(details.Adjustments());
        if (row.Conditional && !lines.Any(t => t.Contains("追加勤務の承認が必要"))) lines.Add("追加勤務の承認が必要です。");
        var other = row.Others.Where(o => o.Changed || o.Late || o.Deadline == null || o.ApprovalWait).ToArray();
        if (other.Length == 0) lines.Add(row.Others.Length == 0 ? "比較対象はこの案件のみです。" : "他案件の完了日に変化はなく、すべて納期内です。");
        else
        {
            lines.Add(interruption == null ? "他案件の影響（通常 → 選択案）" : "他案件の影響（割り込み前 → 対策なし → 選択案）");
            lines.AddRange(other.Select(ImpactText));
        }
        lines.Add(Scope);
        return string.Join(Environment.NewLine,lines);
    }

    public string Csv()
    {
        static string Num(decimal value) => value.ToString("0.####",CultureInfo.InvariantCulture);
        static string Iso(DateOnly? day) => day.HasValue ? Day(day) : "";
        var lines = new List<string>
        {
            "基準日時,取得番号,入力版,対象案件ID,対象案件名,希望日,希望判定,案番号,対策,追加勤務承認,残業人時,休日人時,代行件数,区分,案件ID,案件名,合意納期,通常完了,対策なし完了,選択案完了,基準比暦日,納期判定,外部承認待ち,検査数,探索上限到達,条件と調整"
        };
        int n = 0;
        foreach (var row in Rows)
        {
            n++;
            var details = new Report(plan,before,row.Result,row.Label,names);
            var note = string.Join(" / ",details.Adjustments());
            var main = new DeliveryImpact(Target.Id,Target.Deadline,Original,Baseline,row.Finish,row.Result.Projects[Target.Id].ApprovalWait);
            foreach (var p in row.Others.Prepend(main))
            {
                string[] fields = [plan.Basis.AsOf.ToString("O"),Num(plan.Basis.Snapshot),Num(plan.Basis.Local),
                    Target.Id,Name(Target.Id),Iso(Requested),row.RequestStatus,Num(n),row.Label,row.Approval,
                    Num(row.Overtime),Num(row.Holiday),Num(row.Reassignments),p.ProjectId == Target.Id ? "対象" : "他案件",
                    p.ProjectId,Name(p.ProjectId),Iso(p.Deadline),Iso(p.Original),Day(p.Baseline),Day(p.Finish)];
                string[] tail = [p.Status,p.ApprovalWait ? "あり" : "なし",Num(Evaluated),Truncated ? "あり" : "なし",note];
                lines.Add(string.Join(",",fields.Select(Report.Cell).Append(Num(p.Finish.DayNumber - p.Baseline.DayNumber)).Concat(tail.Select(Report.Cell))));
            }
        }
        return string.Join("\r\n",lines) + "\r\n";
    }
}
