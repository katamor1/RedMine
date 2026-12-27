using System.Globalization;

namespace Planning.Desktop;

// The caller checks session freshness before constructing a report. Only the
// fields below leave the calculation model, never worker profiles or settings.
public sealed class Report
{
    private readonly Plan plan;
    private readonly DisplayNames Names;
    private readonly Result normal;
    private readonly Result proposal;
    private readonly string scenarioName;
    private readonly string conditions;
    private readonly HashSet<int> local;

    public Comparison Comparison { get; }
    public string Reply { get; }

    public Report(Plan plan, Result normal, Result proposal, string scenarioName, DisplayNames? names = null)
    {
        Names = names ?? new DisplayNames();
        if (!plan.Basis.AsOf.EqualsExact(normal.Basis.AsOf) || !normal.Feasible)
            throw new InvalidOperationException("現行の通常案を確認してください。");
        Comparison = Planner.Compare(plan, normal, proposal);
        this.plan = plan;
        this.normal = normal;
        this.proposal = proposal;
        this.scenarioName = scenarioName;
        local = proposal.Changes.OfType<Insert>().Select(c => c.Task.Id).ToHashSet();
        var adjustments = Adjustments().ToArray();
        conditions = string.Join(" / ", adjustments);
        var at = plan.Basis.AsOf.ToString("yyyy年M月d日 H:mm", CultureInfo.InvariantCulture);
        Reply = string.Join(Environment.NewLine, new[] { $"{at}時点の試算です。" }
            .Concat(adjustments).Concat(Comparison.Impacts.Select(Outlook)));
    }

    private string Outlook(Impact impact)
    {
        var (id, before, after, deadline) = impact;
        var project = proposal.Projects[id];
        var subject = $"「{Names.Project(id)}」";
        var message = before is null
            ? $"{subject}は{Day(after)}に完了する見込みです。"
            : before == after
                ? $"{subject}は通常どおり{Day(after)}に完了する見込みです。"
                : $"{subject}の完了は通常の{Day(before)}から{Day(after)}に{(after < before ? "早まる" : "延びる")}見込みです。";
        if (project.ApprovalWait) message += $"{Day(after)}の外部承認が前提です。";
        if (after > deadline)
            message += project.LateDays > 0 ? $"納期を{project.LateDays}営業日超過します。" : $"納期の{Day(deadline)}を過ぎます。";
        else if (after == deadline && before < deadline)
            message += "納期当日の完了となり、余裕がなくなります。";
        else if (deadline is null) message += "納期は未設定です。";
        if (after > Requested(id)) message += "希望日には間に合いません。";
        return message;
    }

    public IEnumerable<string> Adjustments()
    {
        foreach (var change in proposal.Changes)
        {
            switch (change)
            {
                case Move m:
                    var old = normal.Works[m.WorkId];
                    var destination = proposal.Works[m.WorkId];
                    var dates = old.Start == destination.Start ? "同日内で" : $"{Day(old.Start)}から{Day(destination.Start)}に";
                    yield return $"{Names.Work(m.WorkId)}（{Number(old.Effort.Remaining)}時間）を{dates}移すには、日程変更の確認が必要です。";
                    break;
                case Advance a:
                    yield return $"{Names.Work(a.WorkId)}を{Day(a.Start)}から開始できる前提です。先行・後続の日程を合わせて確認してください。";
                    break;
                case SetRemaining s:
                    yield return $"{Names.Work(s.WorkId)}は残り{Number(s.Hours)}時間と仮定しています。";
                    break;
                case Reassign r:
                    yield return $"「{Names.Project(proposal.Works[r.WorkId].Work.ProjectId)}」の #{r.WorkId} {Names.Work(r.WorkId)}を{Names.Worker(r.ToWorker)}が代わって担当する案です。新担当の予定時間（{Number(proposal.Works[r.WorkId].Effort.Remaining)}時間）を確認してください。";
                    if (r.Preparation > 0) yield return $"予定時間には代行準備 {Number(r.Preparation)}時間を含みます。";
                    break;
                case Handover h:
                    var meeting = proposal.Allocations.First(a => a.WorkId == h.WorkId && a.Activity == Activity.Meeting);
                    var from = Names.Worker(normal.Works[h.WorkId].Work.WorkerId);
                    var period = meeting.Period;
                    yield return $"{Names.Work(h.WorkId)}を{from}から{Names.Worker(h.ToWorker)}に引き継ぐ案です。"
                        + $"{Day(period.Day)}の{period.Start:H:mm}～{period.End:H:mm}に両者で説明の時間を確保する必要があります。"
                        + $"引き継ぎ全体で{Number(proposal.Works[h.WorkId].Effort.Support)}人時、新担当の本作業は残り{Number(h.Remaining)}時間です。";
                    break;
                case Extra e when e.DayOff.HasValue:
                    yield return $"{Names.Worker(e.WorkerId)}は{Day(e.DayOff)}に振替休日を取る前提です。";
                    break;
                case Insert i:
                    yield return $"割り込みで「{Names.Project(i.Project.Id)}」を受け、{Names.Worker(i.Task.WorkerId)}が{Number(proposal.Works[i.Task.Id].Effort.Remaining)}時間対応する案です。";
                    break;
                case Reprioritize p:
                    yield return $"{Names.Worker(p.WorkerId)}の作業順を「{Names.Project(p.ProjectId)}」の優先度変更に合わせて調整します。";
                    break;
                case RequestDate d:
                    yield return $"「{Names.Project(d.ProjectId)}」の希望日は{Day(d.Target)}です。合意納期は変更しません。";
                    break;
            }
        }

        var extras = proposal.Allocations.Where(a => a.Shift is Shift.Overtime or Shift.Holiday)
            .GroupBy(a => (a.WorkerId, a.Shift));
        foreach (var group in extras)
        {
            var days = group.GroupBy(a => a.Period.Day).OrderBy(g => g.Key)
                .Select(g => $"{Day(g.Key)}に{Number(g.Sum(a => a.Period.Hours))}時間").ToArray();
            var total = days.Length > 1 ? $"の計{Number(group.Sum(a => a.Period.Hours))}時間" : "";
            yield return $"{Names.Worker(group.Key.WorkerId)}の{ShiftName(group.Key.Shift)}は{string.Join("、", days)}{total}です。";
        }
        foreach (var condition in Comparison.Conditions) yield return condition + "です。";
    }

    public string ImpactCsv() => Csv(
        "案件ID,案件名,通常完了,変更後完了,合意納期,希望日,納期判定,通常総人時,変更後総人時,引き継ぎ・支援残り人時,追加勤務時間,条件・承認事項",
        Comparison.Impacts.Select(i =>
        {
            var rows = proposal.Works.Values.Where(w => w.Work.ProjectId == i.ProjectId).ToArray();
            var extra = proposal.Allocations.Where(a => a.Shift is Shift.Holiday or Shift.Overtime
                && proposal.Works[a.WorkId].Work.ProjectId == i.ProjectId).Sum(a => a.Period.Hours);
            var status = i.Deadline is null ? "未設定" : i.After > i.Deadline ? "超過"
                : i.After == i.Deadline ? "当日完了" : "余裕あり";
            return new[] { i.ProjectId, Names.Project(i.ProjectId), Iso(i.Before), Iso(i.After), Iso(i.Deadline),
                Iso(Requested(i.ProjectId)), status, Total(normal, i.ProjectId), Total(proposal, i.ProjectId),
                Number(rows.Sum(w => w.Effort.Support)), Number(extra), conditions };
        }));

    public string TransferCsv() => Csv(
        "案件ID,案件名,チケットID,作業名,旧担当,新担当,旧開始,新開始,旧期日,新期日,旧予定時間,新予定時間,予定時間の根拠,変更理由,確認・承認事項",
        Comparison.Transfers.Select(t =>
        {
            var id = t.WorkId;
            var project = proposal.Works[id].Work.ProjectId;
            var reassigned = t.FromWorker != t.ToWorker;
            var evidence = !reassigned ? "" : t.Hours is null
                ? $"本作業の残り{Number(proposal.Works[id].Effort.Remaining)}時間は総工数と区別し、予定時間は上書きしない"
                : proposal.Changes.OfType<Reassign>().Any(c => c.WorkId == id && c.Quoted.HasValue)
                    ? "新担当の本人見積もり" : "標準工数から新担当向けに換算";
            if (proposal.Changes.OfType<Reassign>().FirstOrDefault(c => c.WorkId == id) is { Preparation: > 0 } assignment)
                evidence += $"（代行準備 {Number(assignment.Preparation)}時間込み）";
            var reason = reassigned ? (t.Hours is null ? "途中交代" : "担当変更")
                : proposal.Changes.OfType<Move>().Any(m => m.WorkId == id) ? "予約移動"
                : proposal.Changes.OfType<Advance>().Any(a => a.WorkId == id) ? "前倒し"
                : proposal.Changes.Any(c => c is Insert) ? "割り込みに伴う調整" : "関連作業の日程調整";
            var checks = string.Join(" / ", new[] { t.Check, conditions }.Where(x => x.Length > 0));
            return new[] { project, Names.Project(project), Ticket(id), Names.Work(id),
                reassigned ? Names.Worker(t.FromWorker) : "", reassigned ? Names.Worker(t.ToWorker) : "",
                t.OldStart != t.Start ? Iso(t.OldStart) : "", t.OldStart != t.Start ? Iso(t.Start) : "",
                t.OldDue != t.Due ? Iso(t.OldDue) : "", t.OldDue != t.Due ? Iso(t.Due) : "",
                reassigned ? Number(t.OldHours) : "", reassigned ? Number(t.Hours) : "", evidence, reason, checks };
        }));

    public string AllocationCsv()
    {
        var original = normal.Allocations.ToHashSet();
        var proposed = proposal.Allocations.ToHashSet();
        return Csv("区分,案件ID,チケットID,作業名,担当者ID,担当者,開始日時,終了日時,時間,作業種別,勤務種別,条件・承認事項",
            original.Union(proposed).OrderBy(a => a.Period.Start).ThenBy(a => a.WorkerId).ThenBy(a => a.WorkId)
                .Select(a => new[] { !original.Contains(a) ? "変更後" : !proposed.Contains(a) ? "変更前" : "変更なし",
                    proposal.Works[a.WorkId].Work.ProjectId, Ticket(a.WorkId),
                    local.Contains(a.WorkId) ? Names.Project(proposal.Works[a.WorkId].Work.ProjectId) : Names.Work(a.WorkId),
                    Number(a.WorkerId), Names.Worker(a.WorkerId), Iso(a.Period.Start), Iso(a.Period.End),
                    Number(a.Period.Hours), a.Activity switch
                    {
                        Activity.Preparation => "準備", Activity.Meeting => "共同説明",
                        Activity.Training => "習熟", Activity.Support => "支援", _ => "本作業"
                    }, ShiftName(a.Shift), proposed.Contains(a) ? conditions : "" }));
    }

    private string Csv(string columns, IEnumerable<string[]> rows)
    {
        var b = plan.Basis;
        string[] metadata = [Number(b.Snapshot), Number(b.Local), Number(b.Settings), Number(b.Reservations),
            Number(b.Rules), b.AsOf.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture), scenarioName];
        var header = "取得番号,入力版,設定版,予約版,計算規則版,基準日時,案名," + columns;
        return string.Join("\r\n", rows.Select(row => string.Join(",", metadata.Concat(row).Select(Cell)))
            .Prepend(header)) + "\r\n";
    }

    internal static string Cell(string text)
    {
        var first = text.SkipWhile(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\uFEFF').FirstOrDefault();
        if (first is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠') text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private DateOnly? Requested(string id) =>
        proposal.Changes.OfType<RequestDate>().LastOrDefault(r => r.ProjectId == id)?.Target
        ?? plan.Projects.FirstOrDefault(p => p.Id == id)?.Requested
        ?? proposal.Changes.OfType<Insert>().FirstOrDefault(i => i.Project.Id == id)?.Project.Requested;
    private string Ticket(int id) => local.Contains(id) ? $"仮-{id}" : Number(id);
    private string Day(DateOnly? d) => d?.ToString(d.Value.Year == plan.Basis.AsOf.Year
        ? "M月d日" : "yyyy年M月d日", CultureInfo.InvariantCulture) ?? "未定";
    private static string ShiftName(Shift shift) => shift switch
    {
        Shift.Overtime => "残業",
        Shift.Holiday => "休日勤務",
        Shift.Reserve => "予備",
        _ => "通常勤務"
    };
    private string Total(Result result, string project) => !result.Projects.ContainsKey(project) ? ""
        : Number(result.Works.Values.Where(w => w.Work.ProjectId == project)
            .Aggregate((decimal?)Names.OtherActual.GetValueOrDefault(project), (sum, w) => sum + w.Effort.Total));
    private static string Number(decimal? n) => n?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "";
    private static string Iso(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
    private static string Iso(DateTime time) => time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
