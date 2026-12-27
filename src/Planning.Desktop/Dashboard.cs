namespace Planning.Desktop;

public sealed partial class Shell
{
    private StackPanel Overview()
    {
        var normal = Data.Normal;
        var list = InputPlan.Projects;
        var delays = list.Count(p => normal.Projects[p.Id].Finish > p.Deadline);
        var unknown = list.Count(p => normal.Projects[p.Id].Finish == null);
        var action = Flow(Pad(Id(Btn("日次の変化", () => Go(12), false, "time"), "openDaily"), r: 8), CompareButton());
        var page = Col(TitleLine($"通常勤務での完了予測   /   {InputPlan.Workers.Length} 名の稼働予定を反映", action));
        var tight = list.Count(p => normal.Projects[p.Id].Finish is not null && normal.Projects[p.Id].Finish == p.Deadline);
        page.Children.Add(Pad(Row("* * * *",
            Metric("対象案件", list.Length, "overview", Blue, Sky),
            Metric("納期超過", delays, "warning", Coral, Rose),
            Metric("納期当日", tight, "time", Ochre, Sand),
            Metric("要確認", unknown, "file", Teal, Wash, true)), b: 16));

        var people = new[] { 0 }.Concat(InputPlan.Workers.Select(w => w.Id).Order()).ToArray();
        bool Changed(string id) => Data.Previous?.Projects.GetValueOrDefault(id) is { } old &&
            old.Finish != normal.Projects[id].Finish;
        var filter = Choice(people.Select(id => id == 0 ? "全担当者" : Names.Worker(id)), Math.Max(0, Array.IndexOf(people, workerFilter)),
            i => { workerFilter = people[i]; Refresh(); });
        filter.Width = 124;
        var only = new CheckBox { IsChecked = changedOnly, Content = "完了予測が変化", FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        only.Click += (_, _) => { changedOnly = only.IsChecked == true; Refresh(); };
        var table = Col(Pad(Row("* auto", Txt("案件別の納期", 16, Ink, true), Flow(Pad(only, r: 17), filter)), 18, 13, 18, 12));
        var widths = "2.5* 1.1* 1.1* 1.1* 1.2* 1.2* 1.4* 22";
        table.Children.Add(Heading(widths, "案件名", "合意納期", "現計画", "前回予測", "完了予測", "前回比(暦日)", "納期判定"));
        int displayed = 0;
        foreach (var p in list.OrderBy(x => normal.Projects[x.Id].Finish is null ? 0 :
                     normal.Projects[x.Id].Finish > x.Deadline ? 1 : normal.Projects[x.Id].Finish == x.Deadline ? 2 : 3)
                     .ThenByDescending(x => x.Priority).ThenBy(x => x.Deadline).ThenBy(x => x.Id))
        {
            var project = p.Id;
            var current = normal.Projects[project];
            var prev = Data.Previous?.Projects.GetValueOrDefault(project);
            var works = InputPlan.Works.Where(w => w.ProjectId == project).ToArray();
            if (workerFilter != 0 && !works.Any(t => t.WorkerId == workerFilter) ||
                changedOnly && !Changed(project)) continue;
            displayed++;
            var diff = current.Finish?.DayNumber - prev?.Finish?.DayNumber;
            var change = diff switch { null => "—", 0 => "変化なし", > 0 => $"+{diff}日", _ => $"{diff}日" };
            var title = Row("auto *", Pad(Chip(project, Blue, Sky), r: 8), Txt(Names.Project(project), 13, Ink, true));
            var grid = Row(widths, title, Txt(DateText(p.Deadline)), Txt(DateText(works.Select(w => w.Due).Max())),
                Txt(DateText(prev?.Finish), 14, Muted), Txt(DateText(current.Finish), 15, current.Finish > p.Deadline ? Coral : Ink, true),
                Txt(change, 13, diff > 0 ? Coral : diff < 0 ? Teal : Muted), Status(p, current), Icon("next", Muted, 14));
            var select = Id(Press(grid, () => { selectedWork = works.FirstOrDefault()?.Id ?? 0; Go(selectedWork == 0 ? 5 : 1); }, White, null, 18, 15, 0), "project" + project);
            select.ToolTip = "工程と遅延の原因を確認";
            table.Children.Add(Rule()); table.Children.Add(select);
        }
        if (displayed == 0) table.Children.Add(Strip(Txt("条件に一致する案件がありません。", 14, Muted)));
        page.Children.Add(Pad(Card(table, 0, 0), b: 16));

        var issue = normal.Works.Values.OrderByDescending(w => w.Agreed?.Shortage ?? 0).FirstOrDefault();
        var heading = Row("* auto", Txt("工程スケジュール", 16, Ink, true),
            Flow(Legend("#B9C9D3", "現計画"), Legend("#159B8D", "通常予測"), Legend("#DC6458", "期日超過"), ActionText("ガントを開く", () => Go(1))));
        var schedule = Col(Pad(heading, 18, 12, 15, 10));
        var shown = InputPlan.Works.Where(w => (workerFilter == 0 || w.WorkerId == workerFilter) &&
            (!changedOnly || Changed(w.ProjectId))).ToArray();
        if (IsRemote) shown = shown.Where(w => !w.Estimate.Completed).ToArray();
        if (shown.Length > 0)
        {
            schedule.Children.Add(Gantt(shown.Take(25).ToArray(), false));
            if (shown.Length > 25) schedule.Children.Add(Strip(Txt("先頭25工程を表示中です。案件を開くと他の工程も確認できます。", 13, Muted)));
        }
        else schedule.Children.Add(Strip(Txt("表示する工程がありません。", 13, Muted)));
        if (!changedOnly && workerFilter == 0 && issue?.Agreed is { Shortage: > 0 } gap)
        {
            var w = issue.Work;
            schedule.Children.Add(Pad(Box(Row("28 * auto", Icon("time", Ochre), Txt(
                $"{Names.Worker(w.WorkerId)}の「{Names.Work(w.Id)}」は {DateText(gap.Limit)} までに {H(gap.Shortage)} 不足  （残り {H(gap.Required)} ／ 確保可能 {H(gap.Available)}）", 13, Ochre, true, true),
                ActionText("対策を見る", () => { selectedWork = w.Id; Go(3); })), Sand, 7, 13, 8), 16, 8, 16, 14));
        }
        else schedule.Children.Add(new Border { Height = 9 });
        page.Children.Add(Card(schedule, 0, 0));
        return page;
    }

    private static Border Metric(string caption, int value, string icon, string color, string fill, bool last = false)
    {
        var symbol = Box(Icon(icon, color, 19), fill, 10, 11, 11);
        symbol.VerticalAlignment = VerticalAlignment.Center;
        return Pad(Card(Row("* auto", Col(Txt(caption, 13, Muted, true),
            Flow(Txt(value.ToString(), 26, value > 0 ? color : Ink, true), Pad(Txt("件", 13, Muted), 6, 9))), symbol), 17, 13), r: last ? 0 : 12);
    }

    private UIElement Gantt(Work[] works, bool candidate)
    {
        var basis = DateOnly.FromDateTime(InputPlan.Basis.AsOf.DateTime);
        var first = IsRemote ? basis.AddDays(ganttOffset) : works.Select(x => x.Start ?? basis).Append(basis).Min();
        var chartEnd = works.SelectMany(w => new[] { w.Due, Data.Normal.Works[w.Id].Finish, candidate ? Chosen.Works[w.Id].Finish : null })
            .Where(d => d != null).Select(d => d!.Value).Append(first.AddDays(9)).Max();
        int count = IsRemote ? 14 : Math.Clamp(chartEnd.DayNumber - first.DayNumber + 1, 10, 31);
        var days = Enumerable.Range(0, count).Select(first.AddDays).ToArray();
        var widths = "224 " + string.Join(" ", days.Select(_ => "*"));
        var ticks = Row(widths, Pad(Txt($"工程 / 担当者     {first:yyyy年M月}", 12, Muted, true), l: 18));
        for (int i = 0; i < count; i++)
        {
            var d = days[i]; var focus = d == basis;
            Put(ticks, Box(Center(IsRemote ? $"{d:M/d} {d:ddd}" : $"{d:d日}  {d:ddd}", 12, focus ? Teal : Muted, focus),
                focus ? Wash : "#F4F7FA", 0, 0, 9), i + 1);
        }
        var lines = Col(ticks);
        if (IsRemote) lines.Children.Insert(0, RangeButtons(basis));
        var normalDays = Data.Normal.Allocations.Select(a => (a.WorkId, a.Period.Day)).ToHashSet();
        var trialDays = candidate ? Chosen.Allocations.Select(a => (a.WorkId, a.Period.Day)).ToHashSet() : normalDays;
        foreach (var task in works)
        {
            int id = task.Id;
            var forecast = Data.Normal.Works[id];
            var result = candidate ? Chosen.Works[id] : forecast;
            var owner = result.Work.WorkerId;
            var label = Row("auto *", Pad(Chip(task.ProjectId, Blue, Sky), r: 8),
                Col(Txt(Names.Work(id), 13, Ink, true), Txt($"#{id}    {Names.Worker(owner)}   ·   {H(result.Effort.Remaining)}", 11, Muted)));
            var line = Row(widths, Pad(label, 16, 6, 0, 6)); line.Height = candidate ? 66 : 53;
            var deadline = InputPlan.Projects.First(p => p.Id == task.ProjectId).Deadline;
            for (int i = 0; i < count; i++)
            {
                var day = days[i];
                bool weekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
                var area = Box(null, day == basis ? "#F0FAF8" : weekend ? "#F4F6F9" : "Transparent", 0);
                area.BorderBrush = ColorOf(day == deadline ? "#DE9D90" : "#EDF1F4");
                area.BorderThickness = new(0, 0, day == deadline ? 2 : 1, 0);
                Put(line, area, i + 1);
                void Band(string color, int top, int size, bool prev, bool next)
                {
                    var block = Box(null, color, 0);
                    block.Height = size; block.VerticalAlignment = VerticalAlignment.Top;
                    block.CornerRadius = new(prev ? 0 : 4, next ? 0 : 4, next ? 0 : 4, prev ? 0 : 4);
                    Put(line, Pad(block, prev ? 0 : 3, top, next ? 0 : 3), i + 1);
                }
                if (task.Start <= day && day <= task.Due) Band("#BBCCD6", candidate ? 10 : 14, 7, task.Start < day, day < task.Due);
                void ForecastBar(Result run, int y, string color)
                {
                    var allocated = ReferenceEquals(run, Data.Normal) ? normalDays : trialDays;
                    bool On(DateOnly when) => allocated.Contains((id, when));
                    string Shade(DateOnly when) => !candidate && when > task.Due ? "#DC6458" : color;
                    if (On(day)) Band(Shade(day), y, 11, On(day.AddDays(-1)) && Shade(day) == Shade(day.AddDays(-1)),
                        On(day.AddDays(1)) && Shade(day) == Shade(day.AddDays(1)));
                }
                ForecastBar(Data.Normal, candidate ? 23 : 26, "#159B8D");
                if (candidate) ForecastBar(Chosen, 40, "#5B76CF");
            }
            var btn = Id(Press(line, () => { selectedWork = id; Go(1); }, page == 1 && id == selectedWork ? "#F3FAF9" : White, null, 0, 0, 0), "work" + id);
            btn.ToolTip = $"#{id} {Names.Work(id)}　通常 {DateText(forecast.Finish)}　納期 {DateText(deadline)}";
            lines.Children.Add(Rule()); lines.Children.Add(btn);
        }
        if (count <= 11) return lines;
        lines.MinWidth = 224 + count * 54;
        return new ScrollViewer { Content = lines, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }
}
