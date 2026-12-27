using System.IO;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private DayRecord? dailyBase, dailyFile;
    private int dailyFilter, dailyPerson, dailyOffset;
    private string? dailyProject;
    private const int DailyRows = 12;
    private const string DailyFilter = "Replan 日次記録 (*.daily.json)|*.daily.json";

    private void ResetDaily()
    {
        dailyBase = dailyFile = null;
        dailyFilter = dailyPerson = dailyOffset = 0;
        dailyProject = null;
    }

    internal void UseDailyFiles(DayRecord first, DayRecord? last)
    {
        if (last == null && !IsRemote) throw new InvalidOperationException("Redmineで今回分を同期してください。");
        DailyReview.Compare(first, last ?? DailyRecord.Capture(Data), true);
        ResetDaily();
        dailyBase = first;
        dailyFile = last;
    }

    private StackPanel DailyPage()
    {
        bool offline = dailyFile != null;
        var screen = Col(TitleLine("通常勤務の予測と登録値を比較します。日数は暦日、工数は人時です。",
            offline ? Btn("今回の計画に戻る", () => { ResetDaily(); Refresh(true); }) :
            Btn("割り込み・再計画", () => Go(9), true, "compare")));
        var feedback = Id(Txt("", 13, Coral, true, true), "dailyMessage");
        void MessageText(string text, bool failed = true)
        {
            feedback.Text = text;
            feedback.Foreground = ColorOf(failed ? Coral : Teal);
            body.ScrollToTop();
        }
        DayRecord? Pick(string title)
        {
            var dialog = new OpenFileDialog { Filter = DailyFilter, Title = title };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? DailyRecord.Load(dialog.FileName) : null;
        }
        void Open(bool pair)
        {
            try
            {
                var a = Pick("前回の日次記録を選択");
                if (a == null) return;
                var b = pair ? Pick("今回の日次記録を選択") : null;
                if (pair && b == null) return;
                UseDailyFiles(a,b);
                Refresh(true);
            }
            catch (Exception ex) { MessageText("記録を比較できません。 " + ex.Message); }
        }
        void Save()
        {
            try
            {
                var record = DailyRecord.Capture(Data);
                var dialog = new SaveFileDialog { Filter = DailyFilter, DefaultExt = ".daily.json", FileName = $"Replan-{record.AsOf:yyyyMMdd-HHmmss}.daily.json",
                    Title = "日次記録を新しいファイルに保存", OverwritePrompt = false };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                if (File.Exists(dialog.FileName)) throw new IOException("既存の記録は上書きできません。別名を指定してください。");
                DailyRecord.Save(record,dialog.FileName);
                MessageText("日次記録を保存しました。 " + Path.GetFileName(dialog.FileName), false);
            }
            catch (Exception ex) { MessageText("記録の保存に失敗しました。 " + ex.Message); }
        }
        bool usable = IsRemote && Data.Hold == null && !offline;
        var save = Id(Btn("今回を保存", Save, false, "save"), "saveDaily");
        var open = Id(Btn("前回を読込", () => Open(false), false, "open"), "loadDaily");
        save.IsEnabled = open.IsEnabled = usable;
        var pairButton = Id(Btn("2記録を比較", () => Open(true), false, "compare"), "compareDaily");
        var source = offline ? "記録間の比較　閲覧のみ" : !IsRemote ? "サンプル" :
            dailyBase != null ? "指定した記録と比較" : Data.LastSync == null ? "初回の同期" : "前回の同期と比較";
        var tools = Flow(save, Pad(open,l: 6), Pad(pairButton,l: 6));
        if (dailyBase != null && !offline)
            tools.Children.Add(Pad(ActionText("解除", () => { ResetDaily(); Refresh(true); }),l: 6));
        screen.Children.Add(Row("* auto", Txt(source,14,Ink,true,true),tools));
        screen.Children.Add(Pad(feedback, t: 5));
        if (!offline && Data.Hold != null)
        {
            screen.Children.Add(Message("現在の記録は比較・保存できません。「2記録を比較」で保存済みの記録を確認できます。", true));
            return screen;
        }
        var current = dailyFile ?? DailyRecord.Capture(Data);
        var prior = dailyBase ?? Data.DailyBaseline;
        ProjectDelta[] rows;
        try { rows = DailyReview.Compare(prior, current, dailyBase != null); }
        catch (InvalidOperationException ex) { screen.Children.Add(Message(ex.Message, true)); return screen; }
        string Stamp(DayRecord? r) => r?.AsOf.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy/MM/dd HH:mm:ss") ?? "未記録";
        string Project(string id) => offline ? $"案件 #{id}" : Names.Project(id);
        string Person(int id) => offline ? $"担当 #{id}" : $"{Names.Worker(id)}  #{id}";
        var context = prior == null ? "　次回の比較に備えて今回分を保存できます。" :
            !IsRemote && !offline ? "　同一基準の前回入力と比較" : "";
        screen.Children.Add(Pad(Txt($"前回 {Stamp(prior)}   →   今回 {Stamp(current)} JST　　{current.Workers.Length} 名{context}",
            12, Muted, false, true), b: 12));
        if (offline) screen.Children.Add(Pad(Message("保存済みの2記録をIDで表示中です。表示中の計画やRedmineには反映されません。"), b: 10));
        if (prior != null && (!prior.Workers.SequenceEqual(current.Workers) || rows.Any(p => p.Old == null || p.Now == null)))
            screen.Children.Add(Pad(Message("担当者または案件の取得範囲が異なります。対象外は削除や完了を意味しません。",true), b: 10));

        var targets = rows.SelectMany(p => p.Tickets).Where(t => t.Match != MatchState.None).ToArray();
        screen.Children.Add(Pad(Row("* * * *",
            Metric("未完了の超過", rows.Count(p => p.ActiveLate), "warning", Coral,Rose),
            Metric("前回より後退", rows.Count(p => p.Days > 0), "time", Ochre,Sand),
            Metric("前倒し", rows.Count(p => p.Days < 0), "calendar", Teal,Wash),
            Metric("確認が必要", rows.Count(p => p.Review), "file", Blue,Sky,true)), b: 12));
        if (targets.Length > 0)
        {
            int matches = targets.Count(t => t.Match == MatchState.Matched);
            screen.Children.Add(Pad(Box(Row("* auto", Txt($"前回選択案との照合　{matches} / {targets.Length} 件一致　　未送信の案も含みます。",
                13,Ink,true,true), Id(ActionText("照合結果を見る", () => SetFilter(5)), "matchDaily")), matches == targets.Length ? Wash : Sand,7,14,8), b: 12));
        }
        void SetFilter(int index)
        {
            dailyFilter = index;
            dailyOffset = 0;
            dailyProject = null;
            if (index == 5) dailyPerson = 0;
            Refresh();
        }
        var filter = Id(Choice(["変更・要確認","全案件","納期超過","前倒し","要確認","前回選択案の照合"],
            dailyFilter, SetFilter),"dailyFilter");
        filter.Width = 150;
        var members = current.Workers.Concat(prior?.Workers ?? []).Distinct().Order().ToArray();
        if (!members.Contains(dailyPerson)) dailyPerson = 0;
        var staff = Id(Choice(members.Select(Person).Prepend("全担当者"),Array.IndexOf(members,dailyPerson)+1,
            i => { dailyPerson = i == 0 ? 0 : members[i-1]; dailyOffset = 0; dailyProject = null; Refresh(); }),"dailyStaff");
        staff.Width = 142;
        bool Visible(ProjectDelta p)
        {
            if (dailyPerson != 0 && !p.Tickets.Any(t => t.Involves(dailyPerson))) return false;
            return dailyFilter switch
            {
                1 => true, 2 => p.Late, 3 => p.Days < 0, 4 => p.Review,
                5 => p.Tickets.Any(t => t.Match != MatchState.None && t.Involves(dailyPerson)),
                _ => p.Initial || p.Changed || p.Review || p.ActiveLate ||
                     p.Tickets.Any(t => t.Match != MatchState.None)
            };
        }
        var visible = rows.Where(Visible).ToArray();
        void Export()
        {
            try
            {
                var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"日次比較-{current.AsOf:yyyyMMdd}.csv" };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                WriteCsv(dialog.FileName, DailyReview.Csv(rows,prior?.AsOf,current.AsOf));
                MessageText("全案件の比較結果を保存しました。",false);
            }
            catch (Exception ex) { MessageText("CSVを出力できません。 " + ex.Message); }
        }
        var export = Id(Btn("全件 CSV", Export, false,"download"),"dailyCsv");
        var table = Col(Pad(Row("* auto",Txt($"案件別の変化　{visible.Length} / {rows.Length} 件",16,Ink,true,true),
            Flow(filter, Pad(staff,l: 8),Pad(export,l: 10))),16,11,16,11));
        const string widths = "1.65* 1* 1* 1* .9* 1.1* 1.1*";
        table.Children.Add(Heading(widths,"案件","合意納期","前回完了","今回完了","前回比","総工数差","納期判定"));
        if (visible.Length == 0) table.Children.Add(Strip(Txt("該当する案件はありません。絞り込みを「全案件」に変更すると今回の状況を確認できます。",13,Muted,false,true)));
        if (!visible.Any(p => p.Id == dailyProject)) { dailyProject = visible.FirstOrDefault()?.Id; dailyOffset = 0; }
        var projectRows = Col();
        var grid = new ScrollViewer { Content = projectRows, MaxHeight = 270, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        foreach (var p in visible)
        {
            string id = p.Id;
            bool isSelected = id == dailyProject;
            var verdict = p.Late ? Chip(p.Verdict,Coral,Rose) : p.Now == null || p.Now.Finish == null || p.Now.Deadline == null ?
                Chip(p.Verdict,Ochre,Sand) : Chip(p.Verdict);
            string days = p.Days switch { null => "—", 0 => "同日", >0 => $"+{p.Days}日", _ => $"{p.Days}日" };
            var difference = p.Now?.Total - p.Old?.Total;
            var line = Row(widths,Txt(Project(id),13,Ink,true,true),Txt(DateText(p.Now?.Deadline),13),
                Txt(DateText(p.Old?.Finish),13,Muted),Txt(DateText(p.Now?.Finish),14,p.Late ? Coral : Ink,true),
                Txt(days,13,p.Days > 0 ? Coral : p.Days < 0 ? Teal : Muted,true),
                Txt((difference > 0 ? "+" : "")+DailyReview.Hours(difference),13,difference > 0 ? Ochre : Ink,true),verdict);
            var button = Id(Press(line, () => { dailyProject = id; dailyOffset = 0; Refresh(); },
                isSelected ? Wash : White, null,18,10,0), "dailyProject" + id);
            button.ToolTip = p.Summary;
            if (isSelected) grid.Loaded += (_, _) =>
            {
                var bottom = button.TranslatePoint(new Point(0, button.ActualHeight), projectRows).Y;
                grid.ScrollToVerticalOffset(Math.Max(0, bottom - grid.ViewportHeight));
            };
            projectRows.Children.Add(Rule());
            projectRows.Children.Add(button);
        }
        table.Children.Add(grid);
        screen.Children.Add(Pad(Card(table,0,0), b: 12));
        if (visible.FirstOrDefault(p => p.Id == dailyProject) is not { } selected) return screen;
        var tickets = selected.Tickets.Where(t => t.Involves(dailyPerson) &&
            (dailyFilter == 5 ? t.Match != MatchState.None : dailyFilter == 1 || selected.Initial || t.Changed || t.Attention || t.Match != MatchState.None)).ToArray();
        dailyOffset = Math.Min(dailyOffset,Math.Max(0,(tickets.Length-1)/DailyRows*DailyRows));
        var steps = Flow();
        if (tickets.Length > DailyRows)
        {
            var prev = Btn("前へ", () => { dailyOffset -= DailyRows; Refresh(); });
            var next = Btn("次へ", () => { dailyOffset += DailyRows; Refresh(); });
            prev.IsEnabled = dailyOffset > 0;
            next.IsEnabled = dailyOffset + DailyRows < tickets.Length;
            steps = Flow(prev, Pad(Txt($"{dailyOffset+1}～{Math.Min(tickets.Length,dailyOffset+DailyRows)} / {tickets.Length}",12,Muted),8,0,8),next);
        }
        var detail = Col(Pad(Row("* auto", Col(Txt(Project(selected.Id) + "　工程の確認",16,Ink,true,true),
            Pad(Txt(selected.Summary,13,Muted,false,true), t: 6)),steps), 16,13,16,12));
        const string details = "1.4* 3.4* 90";
        detail.Children.Add(Heading(details,"チケット","前回 → 今回　／　選択案 → 登録値","確認"));
        foreach (var ticket in tickets.Skip(dailyOffset).Take(DailyRows))
        {
            var id = ticket.Id;
            bool canOpen = !offline && ticket.Now != null && Data.Normal.Works.ContainsKey(id);
            UIElement label = Txt($"#{id}",13,Ink,true);
            if (canOpen)
            {
                var openTicket = Id(ActionText($"#{id}　{Names.Work(id)}", () => { selectedWork = id; Go(1); }), "dailyWork" + id);
                openTicket.ToolTip = "工程・ガントで確認　" + Names.Work(id);
                label = openTicket;
            }
            string note = ticket.Notes.Length > 0 ? ticket.Notes :
                selected.Initial ? $"実績 {DailyReview.Hours(ticket.Now?.Actual)}　残り {DailyReview.Hours(ticket.Now?.Remaining)}" : "登録・予測の変化なし";
            var changes = Col(Txt(note,13,Ink,false,true));
            if (ticket.Match != MatchState.None) changes.Children.Add(Pad(Txt("前回案 → 登録　" + ticket.Verification,
                12,ticket.Match == MatchState.Matched ? Teal : Ochre,false,true),t: 6));
            var mark = ticket.Match != MatchState.None ? ticket.Match == MatchState.Matched ? Chip(ticket.MatchText) : Chip(ticket.MatchText,Ochre,Sand) :
                ticket.Attention ? Chip("要確認",Ochre,Sand) : Chip(ticket.Now?.Closed == true ? "完了" : selected.Initial ? "初回" : "確認可",Muted,CanvasColor);
            detail.Children.Add(Rule());
            detail.Children.Add(Strip(Row(details, label, Pad(changes,r: 8),mark), White,10));
        }
        if (tickets.Length == 0) detail.Children.Add(Strip(Txt("該当する工程の変化はありません。納期や工程外実績は上段で確認できます。",13,Muted,false,true)));
        screen.Children.Add(Card(detail,0,0));
        return screen;
    }
}
