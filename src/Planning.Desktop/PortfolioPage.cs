using System.Windows.Automation;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private const int PortfolioDays = 8, PortfolioRows = 12;
    private const string PortfolioColumns = "226 * * * * * * * *";
    private const string ActualColor = "#7455A4", PlanColor = "#B2C4D0";
    private int portfolioOffset, portfolioPage;
    private int? portfolioWorker;
    private string? portfolioProject;

    private void ResetPortfolio()
    {
        portfolioOffset = portfolioPage = 0;
        portfolioProject = null;
        portfolioWorker = null;
    }

    private StackPanel PortfolioPage()
    {
        if (intakeOpen && (wbsReceipt != null || Data.Stale || wbsDraft == null || !wbsDraft.Intake && wbsPreview == null))
            intakeOpen=false;
        if (intakeOpen && !ReferenceEquals(wbsSource,Data.Normal))
        {
            wbsSource = Data.Normal;
            wbsPreview = null;
            wbsConfirm = false;
        }
        var preview = intakeOpen ? wbsPreview : null;
        var plan = preview?.ScheduledPlan ?? InputPlan;
        var normal = Data.Normal;
        var result = preview?.After ?? (intakeOpen || Rejected(Chosen) ? normal : Chosen);
        var newLines = preview?.Lines.ToDictionary(l => l.WorkId) ?? [];
        string ProjectLabel(string id) => id == preview?.Request.ProjectId && preview.Request.NewProjectName != null ?
            preview.Request.NewProjectName : ProjectTitle(id);
        string WorkLabel(int id) => newLines.TryGetValue(id,out var line) ?
            preview!.Request.Single ? preview.Request.Subject : line.Phase.Name : WorkTitle(id);
        var basis = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var projects = plan.Projects.Concat(result.Changes.OfType<Insert>().Select(i => i.Project)).ToArray();
        var works = result.Works.Values.ToLookup(r => r.Work.ProjectId);
        var members = plan.Workers.Select(w => w.Id).Concat(result.Works.Values.Select(r => r.Work.WorkerId))
            .Distinct().Order().ToArray();
        if (!projects.Any(p => p.Id == portfolioProject)) portfolioProject = null;
        if (portfolioWorker is int person && !members.Contains(person)) portfolioWorker = null;

        // Keep both sides of a reassignment, including participants in a handover.
        var involved = normal.Allocations.Concat(result.Allocations).Select(a => (a.WorkId, a.WorkerId))
            .Concat(normal.Works.Values.Concat(result.Works.Values).Select(r => (r.Work.Id, r.Work.WorkerId)))
            .ToHashSet();
        var rows = projects.Where(p => portfolioProject == null || p.Id == portfolioProject)
            .OrderByDescending(p => p.Id == preview?.Request.ProjectId)
            .SelectMany(p => works[p.Id].Where(r => portfolioWorker == null || involved.Contains((r.Work.Id, portfolioWorker.Value)))
                .OrderByDescending(r => newLines.ContainsKey(r.Work.Id))
                .ThenBy(r => r.Work.Estimate.Completed).ThenBy(r => r.Work.Start).ThenBy(r => r.Work.Id))
            .ToArray();
        var people = plan.Workers.Where(w => (portfolioWorker == null || portfolioWorker == w.Id) &&
            (portfolioProject == null || works[portfolioProject].Any(r => involved.Contains((r.Work.Id, w.Id))))).ToArray();

        var firstDay = result.Works.Values.SelectMany(r => (r.Work.Estimate.Entries ?? []).Select(e => e.Day)
            .Append(r.Work.Start ?? basis)).Append(basis).Min();
        int min = firstDay.DayNumber - basis.DayNumber, max = Math.Max(0, plan.Days - PortfolioDays);
        portfolioOffset = Math.Clamp(portfolioOffset, min, max);
        var days = Enumerable.Range(0, PortfolioDays).Select(i => basis.AddDays(i + portfolioOffset)).ToArray();
        Button Step(string name, string id, int shift)
        {
            var target = Math.Clamp(portfolioOffset + shift, min, max);
            var btn = Id(Btn(name, () => { portfolioOffset = target; Refresh(); }), id);
            btn.IsEnabled = target != portfolioOffset;
            return Pad(btn, l: 6);
        }

        var screen = Col(TitleLine(intakeOpen ? "通常勤務を基準に、案件追加前後の日程と担当者の負荷を比較します。" :
            "工程と担当者の空き時間を確認しながら、案件やチケットを追加できます。",
            intakeOpen ? Id(Btn("追加を閉じる",CloseIntake),"closeIntake") : ScenarioChoice()));
        if (!Data.Stale && wbsReceipt == null)
            screen.Children.Add(Pad(IntakePanel(days,basis,preview),b:12));
        if (!intakeOpen && Rejected(Chosen))
            screen.Children.Add(Pad(Message("選択案の条件が無効です。通常勤務の予測を表示します。", true), b: 10));
        else if (!normal.Feasible || !result.Feasible)
            screen.Children.Add(Pad(Message("未解決の条件があります。保留中の工程は配置できた分だけ表示します。", true), b: 10));
        else if (result.Projects.Values.Any(p => p.State == State.Conditional))
            screen.Children.Add(Pad(Message("追加勤務の承認を前提にした条件付きの予測です。", true), b: 10));

        var project = Id(Choice(projects.Select(p => $"{p.Id}　{ProjectLabel(p.Id)}").Prepend("全案件"),
            Array.FindIndex(projects, p => p.Id == portfolioProject) + 1,
            i => { portfolioProject = i == 0 ? null : projects[i - 1].Id; portfolioPage = 0; Refresh(true); }), "portfolioProject");
        var worker = Id(Choice(members.Select(id => $"{id}　{Names.Worker(id)}").Prepend("全担当者"),
            Array.FindIndex(members, id => id == portfolioWorker) + 1,
            i => { portfolioWorker = i == 0 ? null : members[i - 1]; portfolioPage = 0; Refresh(true); }), "portfolioWorker");
        AutomationProperties.SetName(project, "案件");
        AutomationProperties.SetName(worker, "担当者");
        int pages = Math.Max(1, (rows.Length + PortfolioRows - 1) / PortfolioRows);
        portfolioPage = Math.Min(portfolioPage, pages - 1);
        var count = pages == 1 ? (UIElement)Txt($"{rows.Length} 工程 ・ {people.Length} 名", 13, Muted, true) :
            Id(Choice(Enumerable.Range(0, pages).Select(n => $"{n * PortfolioRows + 1} ～ {Math.Min(rows.Length, (n + 1) * PortfolioRows)} / {rows.Length} 工程"),
                portfolioPage, n => { portfolioPage = n; Refresh(true); }), "portfolioWorkPage");
        screen.Children.Add(Pad(Row("1.5* 10 * 14 auto", project, new Border(), worker, new Border(), count), b: 10));
        screen.Children.Add(Pad(Row("* auto", Id(Txt($"{days[0]:yyyy年M月d日} ～ {days[^1]:M月d日}", 15, Ink, true), "portfolioRange"),
            Flow(Id(Btn(loadFirst ? "工程を先に表示" : "負荷を先に表示",() => { loadFirst=!loadFirst; Refresh(); },false,loadFirst ? "bars" : "people"),"portfolioToggle"),
                Step("前週", "portfolioPrevious", -7), Step("前日", "portfolioBackDay", -1),
                Pad(Id(Btn("基準日", () => { portfolioOffset = 0; Refresh(); }), "portfolioToday"), l: 6),
                Step("翌日", "portfolioForwardDay", 1), Step("次週", "portfolioNext", 7))), b: 12));

        bool Holiday(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            plan.Holidays?.Contains(day) == true;
        Grid Dates(string caption)
        {
            var line = Row(PortfolioColumns, Pad(Txt(caption, 12, Muted, true), l: 14));
            for (int i = 0; i < days.Length; i++)
            {
                var day = days[i];
                Put(line, Box(Center($"{day:M/d}\n{day:ddd}", 12, day == basis ? Teal : Holiday(day) ? Coral : Muted, true),
                    day == basis ? Wash : CanvasColor, 0, 0, 5), i + 1);
            }
            return line;
        }

        var legend = new WrapPanel();
        legend.Children.Add(Legend(PlanColor, "登録期間"));
        legend.Children.Add(Legend(ActualColor, "実績"));
        legend.Children.Add(Legend(Teal, "通常予測"));
        if (result != normal) legend.Children.Add(Legend(Blue, "選択案"));
        legend.Children.Add(Legend(Coral, "合意納期"));
        var chart = Col(Pad(Row("auto *", Pad(Txt("案件横断ガント", 16, Ink, true), r: 20), legend), 14, 12, 10, 12),
            Dates("工程・担当者  /  工数"));
        var before = normal.Allocations.ToLookup(a => (a.WorkId, a.Period.Day));
        var after = result.Allocations.ToLookup(a => (a.WorkId, a.Period.Day));
        var actuals = result.Works.Values.SelectMany(r => (r.Work.Estimate.Entries ?? []).Distinct()
            .GroupBy(e => e.Id).Where(g => g.Count() == 1 && g.First().Hours >= 0)
            .Select(g => (r.Work.Id, Entry: g.First()))).ToArray();
        var actualByDay = actuals.ToLookup(x => (x.Id, x.Entry.Day), x => x.Entry.Hours);
        bool showActual = actuals.Any(x => x.Entry.Day >= days[0] && x.Entry.Day <= days[^1]);
        foreach (var group in rows.Skip(portfolioPage * PortfolioRows).Take(PortfolioRows).GroupBy(r => r.Work.ProjectId))
        {
            var p = projects.First(p => p.Id == group.Key);
            var prior = normal.Projects.GetValueOrDefault(p.Id);
            var current = result.Projects[p.Id];
            string forecast = prior == null ? preview != null ? "追加" : "割り込み" : $"通常 {DateText(prior.Finish)}";
            if (result != normal) forecast += $"  →  選択案 {DateText(current.Finish)}";
            var title = Txt(p.Id == ProjectLabel(p.Id) ? p.Id : $"{p.Id}　{ProjectLabel(p.Id)}", 14, Ink, true);
            title.ToolTip = title.Text;
            chart.Children.Add(Box(Row("* auto auto", title,
                Pad(Txt($"納期 {DateText(p.Deadline)}　　{forecast}", 13, Ink), 8, 0, 12), Status(p, current)), "#EFF4F7", 0, 14, 6));
            foreach (var item in group)
            {
                var id = item.Work.Id;
                var original = normal.Works.GetValueOrDefault(id);
                var registered = original?.Work;
                var owner = Names.Worker(item.Work.WorkerId);
                if (registered != null && registered.WorkerId != item.Work.WorkerId)
                    owner = Names.Worker(registered.WorkerId) + " → " + owner;
                var label = $"{(registered == null ? "仮-" : "#")}{id}  {(item.Work.Urgent ? "緊急 " : "")}{WorkLabel(id)}";
                var skill = Skill(item.Work.Skill);
                var hours = $"予定 {H(item.Work.Estimate.Planned)}　実績 {H(item.Effort.Actual)}　残 {H(item.Effort.Remaining)}";
                var state = item.Finish == null ? Condition(item.State) : item.Work.Estimate.Completed ? "完了" :
                    item.State == State.Conditional ? "条件付き" : "予測";
                var color = item.Finish == null ? Ochre : item.Finish > item.Work.Due ? Coral : Muted;
                var row = Row(PortfolioColumns, Pad(Col(Txt(label, 13, Ink, true),
                    Row("* auto", Txt($"{skill}  /  {owner}", 12, Muted), Txt($"{state} {DateText(item.Finish)}", 12, color, true)),
                    Txt(hours, 12, Muted)), 14, 7, 8, 7));
                for (int i = 0; i < days.Length; i++)
                {
                    var day = days[i];
                    var bands = Col();
                    var period = registered?.Start <= day && day <= registered?.Due;
                    var planBand = Box(null, period ? PlanColor : "Transparent", 0);
                    planBand.Height = 5;
                    bands.Children.Add(planBand);
                    void Band(decimal hours, string shade)
                    {
                        var block = Box(hours > 0 ? Center(H(hours), 11, White, true) : null,
                            hours > 0 ? shade : "Transparent", 3);
                        block.Height = 16;
                        bands.Children.Add(Pad(block, 1, 2, 1));
                    }
                    if (showActual) Band(actualByDay[(id, day)].Sum(), ActualColor);
                    Band(before[(id, day)].Sum(a => a.Period.Hours), Teal);
                    if (result != normal) Band(after[(id, day)].Sum(a => a.Period.Hours), Blue);
                    bands.VerticalAlignment = VerticalAlignment.Center;
                    var cell = Box(bands, day == basis ? "#F2FAF9" : Holiday(day) ? CanvasColor : White, 0);
                    cell.BorderBrush = ColorOf(day == p.Deadline ? Coral : "#ECF0F4");
                    cell.BorderThickness = new(0, 0, day == p.Deadline ? 2 : 1, 0);
                    Put(row, cell, i + 1);
                }
                var open = Id(Press(row, () =>
                {
                    if (registered == null) { Go(preview == null ? 3 : 14); return; }
                    selectedWork = id;
                    Go(1);
                }, corner: 0), $"portfolioWork{id}");
                var note = result.Diagnostics.FirstOrDefault(d => d.WorkId == id)?.Message;
                open.ToolTip = $"{label}　{skill} / {owner}\n{hours}　支援 {H(item.Effort.Support)}\n" +
                    $"登録 {DateText(registered?.Start)} ～ {DateText(registered?.Due)}　通常完了 {DateText(original?.Finish)}" +
                    (note == null ? "" : "\n" + note) + (registered == null ? preview == null ? "\n変更案の比較を開く" : "\nチケット案を確認" : "");
                AutomationProperties.SetName(open, label);
                chart.Children.Add(Rule());
                chart.Children.Add(open);
            }
        }
        if (rows.Length == 0) chart.Children.Add(Strip(Txt("該当する工程がありません。", 13, Muted)));
        var gantt=Card(chart,0,0);
        var load=PortfolioLoad(result, days, people, actuals.Select(x => x.Entry), Dates("担当者  /  表示期間の合計"),WorkLabel);
        screen.Children.Add(Pad(loadFirst ? load : gantt,b:14));
        screen.Children.Add(loadFirst ? gantt : load);
        return screen;
    }

    private Border PortfolioLoad(Result result, DateOnly[] days, Worker[] people, IEnumerable<ActualEntry> entries, Grid dates,Func<int,string> workLabel)
    {
        var plan = InputPlan;
        var basis = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var shifts = result.Changes.OfType<Extra>().ToArray();
        // Use the scheduler's slot rules, restricted to the visible time window.
        var start = days[0] > basis ? days[0] : basis;
        var clock = start == basis ? plan.Basis.AsOf : new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), plan.Basis.AsOf.Offset);
        var calendar = new Planning.Calendar(plan with
        {
            Basis = plan.Basis with { AsOf = clock },
            Workers = people,
            Days = Math.Clamp(days[^1].DayNumber - start.DayNumber + 1, 1, plan.Days)
        }, shifts);
        var used = result.Allocations.Where(a => a.Period.Day >= days[0] && a.Period.Day <= days[^1])
            .ToLookup(a => (a.WorkerId, a.Period.Day));
        var prior = Data.Normal.Allocations.Where(a => a.Period.Day >= days[0] && a.Period.Day <= days[^1])
            .ToLookup(a => a.WorkerId);
        var actuals = entries.Distinct().ToLookup(e => (e.WorkerId, e.Day));
        var caption = portfolioProject == null ? "通常の割当 / 通常枠（時間）" : "該当者の全案件を集計  ·  通常の割当 / 通常枠（時間）";
        var table = Col(Pad(Row("auto *", Pad(Txt("担当者別負荷", 16, Ink, true), r: 18),
            Txt(caption, 13, Muted, false, true)), 14, 12, 14, 8),
            Pad(Txt(intakeOpen ? wbsPreview != null ? "仮配置後の負荷です。セルにマウスを合わせると作業の内訳を確認できます。" :
                "セルを選ぶと着手可能日に反映します。単票は担当者も指定します。追加勤務・予備枠は通常の空きに含みません。" :
                "基準日以降のセルを選ぶと、稼働予定で内訳を確認できます。追加勤務・予備枠は通常の空きに含みません。", 12, Muted, false, true), 14, 0, 14, 10),
            dates);
        if (people.Length == 0) table.Children.Add(Strip(Txt("該当する担当者の勤務枠がありません。", 13, Muted)));
        foreach (var person in people)
        {
            var name = Names.Worker(person.Id);
            var slots = calendar.Open[person.Id].ToLookup(k => DateOnly.FromDateTime(k.Key), k => k.Value.Shift);
            var row = Row(PortfolioColumns);
            decimal total = 0, totalExtra = 0, available = 0, scoped = 0, actual = 0;
            for (int i = 0; i < days.Length; i++)
            {
                var day = days[i];
                var logged = actuals[(person.Id, day)].Sum(e => e.Hours);
                actual += logged;
                if (day < basis)
                {
                    Put(row, Box(Center(logged == 0 ? "—" : $"実績\n{H(logged)}", 12, logged == 0 ? Muted : ActualColor),
                        "#F6F4FA", 4), i + 1);
                    continue;
                }

                var assigned = used[(person.Id, day)];
                decimal Hours(Shift shift) => assigned.Where(a => a.Shift == shift).Sum(a => a.Period.Hours);
                var regular = Hours(Shift.Regular);
                var overtime = Hours(Shift.Overtime);
                var holiday = Hours(Shift.Holiday);
                var reserve = Hours(Shift.Reserve);
                var capacity = slots[day].Count(s => s == Shift.Regular) * calendar.Unit;
                var free = capacity - regular;
                var extra = overtime + holiday;
                var sum = regular + extra + reserve;
                total += sum;
                totalExtra += extra;
                available += free;
                if (portfolioProject != null)
                    scoped += assigned.Where(a => result.Works[a.WorkId].Work.ProjectId == portfolioProject).Sum(a => a.Period.Hours);

                var midnight = day.ToDateTime(TimeOnly.MinValue);
                var leave = person.Unavailable?.Any(p => p.Start < midnight.AddDays(1) && p.End > midnight) == true;
                var off = shifts.Any(e => e.WorkerId == person.Id && e.DayOff == day);
                var noWork = capacity == 0 && sum == 0;
                var top = !person.Complete ? "要確認" : capacity > 0 ? $"{regular:0.##}/{capacity:0.##}" : sum > 0 ? "通常なし" :
                    off ? "振替休" : leave ? "休暇" : slots[day].Contains(Shift.Reserve) ? "予備枠" : "—";
                string bottom = holiday > 0 ? $"休日{H(holiday)}" : overtime > 0 ? $"残業{H(overtime)}" :
                    reserve > 0 ? $"予備{H(reserve)}" : noWork || !person.Complete ? "" :
                    leave ? "一部休暇" : free == 0 ? "満枠" : $"空 {H(free)}";
                var (fg, bg) = !person.Complete || extra > 0 || reserve > 0 ? (Ochre, Sand) : noWork ? (Muted, CanvasColor) :
                    free == 0 ? (Blue, Sky) : (Teal, Wash);
                var cell = Col(Center(top, 12, fg, true));
                if (bottom.Length > 0) cell.Children.Add(Center(bottom, 11, fg));
                var btn = Id(Press(cell, () =>
                {
                    if (intakeOpen)
                    {
                        if (wbsPreview != null || wbsDraft == null) return;
                        wbsDraft.Start = day.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
                        if (wbsDraft.Single)
                        {
                            var row = wbsDraft.Rows.Single();
                            if (row.Worker != person.Id) row.Factor="";
                            row.Worker=person.Id;
                        }
                        Refresh(true);
                        return;
                    }
                    selectedWorker = person.Id;
                    selectedDay = day;
                    offset = (day.DayNumber - basis.DayNumber) / 7 * 7;
                    Go(2);
                }, bg, corner: 4), $"portfolioDay{person.Id}_{day:yyyyMMdd}");
                var description = $"{name}　{day:M/d}　通常 {H(regular)} / {H(capacity)}　空き {H(free)}\n" +
                    $"残業 {H(overtime)}　休日勤務 {H(holiday)}　予備 {H(reserve)}　工程実績 {H(logged)}";
                var detail = assigned.GroupBy(a => a.WorkId).Select(g => $"#{g.Key}  {workLabel(g.Key)}　{H(g.Sum(a => a.Period.Hours))}");
                btn.ToolTip = string.Join("\n", detail.Prepend(description));
                AutomationProperties.SetName(btn, description);
                Put(row, Pad(btn, 1, 3, 1, 3), i + 1);
            }
            string load = result == Data.Normal ? $"割当 {H(total)}" :
                $"通常 {H(prior[person.Id].Sum(a => a.Period.Hours))} → 案 {H(total)}";
            string summary = $"空き {H(available)}　追加 {H(totalExtra)}" +
                (portfolioProject != null ? $"　対象 {H(scoped)}" : actual > 0 ? $"　実績 {H(actual)}" : "");
            var label = Col(Row("* auto", Txt(name, 13, Ink, true), Txt(load, 12, Muted)),
                Txt(person.Complete ? summary : "勤務枠を要確認", 12, person.Complete ? Muted : Ochre));
            label.ToolTip = $"{name}　{load}\n{summary}";
            Put(row, Pad(label, 14, 6, 9, 6), 0);
            table.Children.Add(Rule());
            table.Children.Add(row);
        }
        return Card(table, 0, 0);
    }
}
