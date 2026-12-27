namespace Planning.Desktop;

public sealed partial class Shell
{
    private StackPanel WorkPage()
    {
        if (InputPlan.Works.Length == 0) return MissingData("計算対象のチケットがありません。");
        if (!Data.Normal.Works.ContainsKey(selectedWork)) selectedWork = InputPlan.Works.First().Id;
        var task = InputPlan.Works.Single(t => t.Id == selectedWork);
        var w = Data.Normal.Works[task.Id];
        var alternative = Chosen.Works[task.Id];
        var comparing = Chosen != Data.Normal && !Rejected(Chosen);
        var projects = InputPlan.Projects.Where(p => InputPlan.Works.Any(w => w.ProjectId == p.Id)).ToArray();
        var selectProject = Choice(projects.Select(p => p.Id + "   " + Names.Project(p.Id)),
            Array.FindIndex(projects, p => p.Id == Active), i => { selectedWork = InputPlan.Works.First(t => t.ProjectId == projects[i].Id).Id; Refresh(); });
        var all = InputPlan.Works.Where(t => t.ProjectId == Active).OrderBy(t => t.Estimate.Completed).ToArray();
        var startRow = Array.FindIndex(all, w => w.Id == task.Id) / 20 * 20;
        var works = all.Skip(startRow).Take(20).ToArray();
        var page = Col(TitleLine("工程を選ぶと、残り時間の根拠と前後の作業を確認できます。", CompareButton()));
        if (all.Length > 20) page.Children.Add(Pad(Choice(all.Select(t => $"#{t.Id}  {Names.Work(t.Id)}"), Array.IndexOf(all, task), i => { selectedWork = all[i].Id; Refresh(true); }), b: 12));
        if (Rejected(Chosen)) page.Children.Add(Pad(Message("選択案の条件が無効です。通常勤務の予測を表示します。", true), b: 12));
        var chart = Col(Pad(Row("* 195 14 165", Flow(Legend("#BBCCD6", "現計画"), Legend("#159B8D", "通常予測"),
            comparing ? Legend("#5B76CF", "比較案") : Legend("#DC6458", "期日超過")), selectProject, new Border(), ScenarioChoice()), 18, 14, 18, 14), Gantt(works, comparing));
        var project = projects.Single(p => p.Id == Active);
        var date = Data.Normal.Projects[Active];
        var trial = comparing ? $"　／　{Data.Selected.Name} {DateText(Chosen.Projects[Active].Finish)}" : "";
        chart.Children.Add(Pad(Row("auto *", Status(project, comparing ? Chosen.Projects[Active] : date),
            Pad(Txt($"合意納期 {DateText(project.Deadline)}　／　通常勤務 {DateText(date.Finish)}{trial}", 13, Muted, false, true), l: 10)), 18, 10, 18, 12));
        page.Children.Add(Pad(Card(chart, 0, 0), b: 15));
        var effort = w.Effort;
        var estimate = task.Estimate;
        var related = InputPlan.Links.Where(l => l.Before == task.Id || l.After == task.Id).Select(link =>
        {
            var from = link.Before == task.Id;
            var other = from ? link.After : link.Before;
            if (!Data.Normal.Works.ContainsKey(other)) return ActionText($"対象外 #{other} を確認", () => Go(5));
            return ActionText((from ? "後続" : "先行") + $"   #{other} {Names.Work(other)}", () => { selectedWork = other; Refresh(); });
        }).ToArray();
        var relations = new WrapPanel();
        foreach (var link in related) relations.Children.Add(link);
        var detail = Col(Row("* auto", Txt($"#{task.Id}   {Names.Work(task.Id)}", 17, Ink, true, true),
            ActionText($"{Names.Worker(task.WorkerId)}の稼働を見る", () =>
            {
                if (!InputPlan.Workers.Any(person => person.Id == task.WorkerId)) { Go(5); return; }
                selectedWorker = task.WorkerId;
                selectedDay = w.Start ?? DateOnly.FromDateTime(InputPlan.Basis.AsOf.DateTime);
                offset = Math.Max(0, (selectedDay.DayNumber - DateOnly.FromDateTime(InputPlan.Basis.AsOf.DateTime).DayNumber) / 7 * 7); Go(2);
            })),
            Pad(Txt($"通常勤務　{(estimate.Completed ? "完了" : estimate.IsStarted ? "着手済み" : "未着手")}　{(IsRemote ? "初回取得" : "初回計画")} {H(estimate.Initial ?? estimate.Planned)}　次の作業日 {DateText(w.Start)}　完了 {DateText(w.Finish)}", 13, Muted, false, true), t: 7),
            Pad(relations, t: 5, b: 10),
            Row("* * * *", Value("標準工数", H(estimate.Standard)), Value("予定時間", H(estimate.Planned)),
                Value("実績", H(effort.Actual)), Value("進捗率", estimate.Meaning == ProgressMeaning.Missing ? "—" : $"{estimate.Progress}%")),
            Pad(Rule(), t: 14, b: 13),
            Row("* * *", Value("残作業", H(effort.Remaining)), Value("総工数見込み", H(effort.Total)),
                Value("工程の締切", DateText(w.Agreed?.Limit))));
        if (comparing) detail.Children.Add(Pad(Txt($"比較案  ·  {Names.Worker(alternative.Work.WorkerId)}  /  残り {H(alternative.Effort.Remaining)}  /  引き継ぎ等 {H(alternative.Effort.Support)}  /  完了 {DateText(alternative.Finish)}", 13, Blue, true, true), t: 10));
        if (w.Agreed is { } g) detail.Children.Add(Pad(Message(g.Shortage > 0 ? $"通常勤務で期限内に使えるのは {H(g.Available)}。あと {H(g.Shortage)} 必要です。" :
            $"通常勤務の締切までの余裕   {H(g.Slack)}", g.Shortage > 0), t: 13));
        if (comparing && alternative.Agreed is { } margin)
            detail.Children.Add(Pad(Txt($"比較案の工程締切 {DateText(margin.Limit)}　不足 {H(margin.Shortage)}", 13, Blue, true, true), t: 8));
        if (comparing && alternative.Requested is { } req)
            detail.Children.Add(Pad(Txt($"希望日から逆算した締切 {DateText(req.Limit)}　不足 {H(req.Shortage)}", 13, Blue, true, true), t: 8));
        foreach (var diag in Data.Normal.Diagnostics.Where(d => d.WorkId == selectedWork))
            detail.Children.Add(Pad(Txt(diag.Message, 13, Ochre, false, true), t: 7));

        var hours = Id(Input(effort.Remaining?.ToString("0.##") ?? ""), "remaining");
        var input = Col(Txt("通常勤務の残り時間", 16, Ink, true), Pad(Txt($"現在の根拠   {effort.Source}", 13, Muted, false, true), t: 7, b: 13),
            Flow(hours, Pad(Txt("時間", 13, Muted), l: 9)), Pad(Txt($"{InputPlan.Basis.AsOf.AddDays(-1):M月d日} の作業分まで反映済みとして記録します。", 12, Muted, false, true), t: 10, b: 14));
        void Update(bool clear)
        {
            decimal r = 0;
            if (!clear && (!decimal.TryParse(hours.Text, out r) || r <= 0 || r > 10000))
            { Tell("残り時間は0を超え10,000以下の数値で入力してください。", true); return; }
            var plan = InputPlan;
            var proof = clear ? null : new Confirmation(r, task.WorkerId, DateOnly.FromDateTime(plan.Basis.AsOf.DateTime).AddDays(-1), estimate.Revision);
            var updated = task with { Estimate = estimate with { Confirmation = proof } };
            Revise(plan with { Works = plan.Works.Select(t => t.Id == updated.Id ? updated : t).ToArray() },
                $"#{task.Id} の確認値を{(clear ? "解除" : "更新")}し、全案件と比較案を再計算しました。");
        }
        var apply = Id(Btn("更新して再計算", () => Update(false), true), "applyRemaining");
        var clearBtn = ActionText("確認値を解除", () => Update(true)); clearBtn.IsEnabled = estimate.Confirmation != null;
        input.IsEnabled = !Data.Stale && !estimate.Completed && task.WorkerId > 0;
        if (IsRemote && estimate.PlannedFor == 0 && estimate.Planned > 0)
        {
            input.Children.Add(Pad(Btn("新担当向け予定を確認", () =>
            {
                var confirmed = task with { Estimate = estimate with { PlannedFor = task.WorkerId } };
                Revise(InputPlan with { Works = InputPlan.Works.Select(t => t.Id == task.Id ? confirmed : t).ToArray() }, "新担当向けの予定時間を確認しました。");
            }), b: 8));
        }
        if (IsRemote) detail.Children.Add(Pad(Txt($"工程 {task.Skill}　／　登録 {DateText(task.Start)} ～ {DateText(task.Due)}", 13, Muted, false, true), t: 10));
        input.Children.Add(apply); input.Children.Add(Pad(clearBtn, t: 6));
        page.Children.Add(Row("* 14 282", Card(detail), new Border(), Card(input)));
        return page;
    }

    private static StackPanel Value(string label, string value, string color = Ink) =>
        Col(Txt(label, 12, Muted), Pad(Txt(value, 18, color, true), t: 4));

    private StackPanel PeoplePage()
    {
        var plan = InputPlan;
        var result = Rejected(Chosen) ? Data.Normal : Chosen;
        var first = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var days = Enumerable.Range(0, 8).Select(i => first.AddDays(i + offset)).ToArray();
        var lastDay = IsRemote ? first.AddDays(plan.Days - 1) : Day(28);
        if (plan.Workers.Length == 0) return MissingData("個人のユーザーIDと勤務枠を確認してください。");
        if (!days.Contains(selectedDay)) selectedDay = days[0];
        var page = Col(TitleLine("各セルは割当時間 / 通常枠です。日ごとの予約と空きを確認できます。", ScenarioChoice()));
        if (Rejected(Chosen)) page.Children.Add(Pad(Message("選択案の条件が無効です。通常勤務の稼働を表示します。", true), b: 12));
        var back = Btn("前の週", () => { offset -= 7; Refresh(); }); back.IsEnabled = offset >= 7;
        var next = Btn("次の週", () => { offset += 7; Refresh(); }); next.IsEnabled = days[^1] < lastDay;
        var panel = Col(Pad(Row("* auto", Flow(Legend("#169F92", "空きあり"), Legend("#5680C9", "満枠"), Legend("#E19A34", "追加勤務"),
            Legend("#BCC9D1", "非稼働")), Flow(back, Pad(next, l: 8))), 15, 12, 15, 12));
        string sizes = "126 " + string.Join(" ", days.Select(_ => "*"));
        var labels = Row(sizes, Txt("担当者", 12, Muted, true));
        for (int i = 0; i < days.Length; i++) Put(labels, Center($"{days[i]:M/d(ddd)}", 12), i + 1);
        panel.Children.Add(Strip(labels, CanvasColor, 9));

        string ShiftName(Shift shift) => shift switch
        {
            Shift.Overtime => "平日残業",
            Shift.Holiday => "休日勤務",
            Shift.Reserve => "予備枠",
            _ => "通常勤務"
        };
        bool Lost(int id, DateOnly d) => result.Changes.OfType<Extra>().Any(e => e.WorkerId == id && e.DayOff == d);
        var calendar = new Planning.Calendar(plan, result.Changes.OfType<Extra>());
        var regular = calendar.Open.SelectMany(w => w.Value.Where(s => s.Value.Shift == Shift.Regular)
            .Select(s => (w.Key, DateOnly.FromDateTime(s.Key)))).ToLookup(s => s);
        decimal Hours(int id, DateOnly day) => regular[(id, day)].Count() * calendar.Unit;

        var selected = plan.Workers.First(w => w.Id == selectedWorker);
        var selectedPeriods = selected.Hours.Where(h => h.Day == selectedDay).ToArray();
        var dayOff = selected.Unavailable?.Contains(Period.On(selectedDay, 0, 24)) == true;
        var allocations = result.Allocations.Where(a => a.WorkerId == selectedWorker && a.Period.Day == selectedDay).ToArray();
        var workTime = Hours(selectedWorker, selectedDay);
        var free = workTime - allocations.Where(a => a.Shift == Shift.Regular).Sum(a => a.Period.Hours);
        var offButton = Id(Btn(dayOff ? "休暇を解除" : "終日休暇にする", () =>
        {
            var abs = (selected.Unavailable ?? []).Where(p => p.Day != selectedDay).ToList();
            if (!dayOff) abs.Add(Period.On(selectedDay, 0, 24));
            var next = selected with { Unavailable = abs.ToArray() };
            Revise(plan with { Workers = plan.Workers.Select(w => w.Id == next.Id ? next : w).ToArray() },
                $"{Names.Worker(next.Id)}の {DateText(selectedDay)} の勤務条件を更新しました。");
        }), "toggleLeave");
        offButton.IsEnabled = !Data.Stale && (dayOff || selectedPeriods.Length > 0);
        var info = Col(Row("* auto", Txt($"{Names.Worker(selectedWorker)}   ·   {selectedDay:M月d日（ddd）}     空き {H(Math.Max(0, free))}", 16, Ink, true), offButton));
        if (allocations.Length == 0)
            info.Children.Add(Txt(dayOff ? "休暇" : Lost(selectedWorker, selectedDay) ? "振替休日" : workTime > 0 ? "作業の割り当てはありません。" : "通常の勤務枠はありません。", 13, Muted));
        foreach (var a in allocations)
        {
            bool moved = result.Changes.OfType<Move>().Any(m => m.WorkId == a.WorkId && m.To.Any(t => t.Day == selectedDay));
            var label = moved ? "移動後の指定予約" : plan.Bookings.FirstOrDefault(b => b.WorkId == a.WorkId && b.Period.Day == selectedDay)?.Kind switch
            { BookingKind.Explicit => "指定予約", BookingKind.Fixed => "固定予約", _ => "仮置き" };
            var activity = a.Activity switch
            {
                Activity.Main => WorkTitle(a.WorkId),
                Activity.Preparation => "引き継ぎ準備",
                Activity.Meeting => "共同説明",
                Activity.Training => "習熟",
                _ => "支援"
            };
            var number = result.Changes.OfType<Insert>().Any(c => c.Task.Id == a.WorkId) ? $"仮-{a.WorkId}" : $"#{a.WorkId}";
            info.Children.Add(Pad(Txt($"{a.Period.Start:HH:mm} ～ {a.Period.End:HH:mm}     {number}   {activity}     {ShiftName(a.Shift)} ／ {label}", 13, Muted), t: 5));
        }
        foreach (var diag in result.Diagnostics.Where(d => d.WorkId != null && result.Works.TryGetValue(d.WorkId.Value, out var w) && w.Work.WorkerId == selectedWorker))
            info.Children.Add(Pad(Txt(diag.Message, 12, Ochre, false, true), t: 4));
        page.Children.Add(Pad(Card(info, 18, 12), b: 14));
        foreach (var person in plan.Workers)
        {
            var name = Row("auto *", Pad(Chip(person.Id.ToString("00"), Muted, CanvasColor), r: 8), Txt(Names.Worker(person.Id), 13, Ink, true));
            var row = Row(sizes, name);
            for (int i = 0; i < days.Length; i++)
            {
                var day = days[i];
                var hours = Hours(person.Id, day);
                bool absent = hours == 0 && (person.Unavailable?.Any(p => p.Day == day) == true || Lost(person.Id, day));
                var used = result.Allocations.Where(a => a.WorkerId == person.Id && a.Period.Day == day).ToArray();
                var total = used.Sum(a => a.Period.Hours);
                var extra = used.Any(a => a.Shift is Shift.Overtime or Shift.Holiday);
                var active = person.Id == selectedWorker && day == selectedDay;
                var bg = extra ? Sand : hours == 0 ? "#F1F4F6" : total >= hours ? Sky : total > 0 ? Wash : White;
                var cell = Center(absent ? "休" : total == 0 && hours == 0 ? "—" : $"{total:0.##} / {hours:0.##}", 12, extra ? Ochre : hours == 0 ? Muted : total >= hours ? Blue : total > 0 ? Teal : Muted, total > 0);
                var btn = Id(Press(cell, () => { selectedDay = day; selectedWorker = person.Id; Refresh(true); },
                    bg, active ? Teal : null, 2, 6, 4), $"person{person.Id}d{day.Day}");
                btn.ToolTip = $"{Names.Worker(person.Id)} {day:M/d}   割当 {H(total)}   通常 {H(hours)}";
                Put(row, Pad(btn, 2, 0, 2), i + 1);
            }
            panel.Children.Add(Rule()); panel.Children.Add(Strip(row, White, 4));
        }
        page.Children.Add(Card(panel, 0, 0));
        return page;
    }
}
