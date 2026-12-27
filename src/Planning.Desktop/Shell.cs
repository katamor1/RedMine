using System.Windows.Automation;
using System.Windows.Input;
using System.IO;
using Microsoft.Win32;
using Planning.Examples;

namespace Planning.Desktop;

public sealed partial class Shell : UserControl
{
    internal Workspace Data { get; private set; } = new();
    private static readonly string[] Pages = ["案件一覧", "工程・ガント", "稼働予定", "変更案の比較", "納期回答・出力", "設定・診断", "Redmine 連携", "試験運用・精度", "能力・勤務設定", "割り込み・再計画", "案件横断ガント", "反映・復旧", "日次の変化", "納期の試算", "WBS作成", "納期リスク", "再計画の推奨"];
    private static readonly string[] Symbols = ["overview", "bars", "people", "compare", "file", "settings", "sync", "check", "calendar", "plus", "bars", "check", "time", "calendar", "plus", "bars", "compare"];
    private readonly ContentControl sidebar = new(), header = new();
    private readonly ScrollViewer body = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private int page, workerFilter, selectedWork = 101, selectedWorker = 1;
    private bool changedOnly, dirty, editing;
    private DateOnly selectedDay = Day(3);
    private int offset;
    private string? banner;
    private bool warning;
    private string Active => Data.Normal.Works[selectedWork].Work.ProjectId;
    private Result Chosen => Data.Selected.Result;
    private static bool Rejected(Result result) => result.Diagnostics.Any(d => d.Code == "InvalidChange");
    private Plan InputPlan => Data.CurrentInput;
    private DisplayNames Names => Data.Names;
    private bool IsRemote => Data.Remote != null;
    private int ganttOffset;
    private bool NoData => sync.Failure != null && !IsRemote;

    public Shell()
    {
        FontFamily = new FontFamily("Segoe UI, Yu Gothic UI, Meiryo UI");
        FontSize = 14;
        Foreground = ColorOf(Ink);
        Background = ColorOf(CanvasColor);
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        var main = new DockPanel();
        DockPanel.SetDock(header, Dock.Top); main.Children.Add(header); main.Children.Add(body);
        sidebar.HorizontalContentAlignment = header.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        sidebar.VerticalContentAlignment = header.VerticalContentAlignment = VerticalAlignment.Stretch;
        Content = Row("188 *", sidebar, main);
        PreviewKeyDown += (_, e) =>
        {
            if (pending != null || Keyboard.Modifiers != ModifierKeys.Control) return;
            if (e.Key is >= Key.D1 and <= Key.D9) { Go(e.Key - Key.D1); e.Handled = true; }
            if (e.Key is Key.R or Key.G) { Go(e.Key == Key.R ? 9 : 10); e.Handled = true; }
            if (e.Key == Key.U) { Go(11); e.Handled = true; }
            if (e.Key == Key.D) { Go(12); e.Handled = true; }
            if (e.Key == Key.T) { Go(13); e.Handled = true; }
            if (e.Key == Key.W) { Go(14); e.Handled = true; }
            if (e.Key == Key.L) { Go(16); e.Handled = true; }
            if (e.Key == Key.K) { Go(15); e.Handled = true; }
            if (e.Key == Key.S && !editing && !IsRemote && !NoData) { Save(); e.Handled = true; }
            if (e.Key == Key.O) { Open(); e.Handled = true; }
        };
        Go(0);
    }

    internal void Go(int index)
    {
        if (pending != null) return;
        if (index != 11) historyMode = false;
        if (page is 9 or 10 or 13 or 14 or 15 or 16) CancelSearch();
        if (page == 15 || index != 15) riskSource = null;
        if (page == 16 || index != 16) rankingSource = null;
        page = NoData ? 6 : index;
        editing = false;
        banner = null;
        Refresh(true);
    }

    private void Refresh(bool top = false)
    {
        if (page==10) CancelSearch();
        var scroll = top ? 0 : body.VerticalOffset;
        sidebar.Content = Side();
        header.Content = Header();
        var screen = page switch
        {
            0 => Overview(),
            1 => WorkPage(),
            2 => PeoplePage(),
            3 => ComparePage(),
            4 => ReportPage(),
            5 => Settings(),
            6 => ConnectionPage(),
            7 => TrialPage(),
            8 => StaffingPage(),
            9 => ReplanningPage(),
            10 => PortfolioPage(),
            11 => WritePage(),
            12 => DailyPage(),
            13 => DeliveryPage(),
            14 => WbsPage(),
            15 => RiskPage(),
            _ => RankingPage()
        };
        if (Data.Hold is { } hold && page is not (6 or 14 or 15 or 16)) screen.Children.Insert(0, Pad(Message(hold, true), b: 12));
        if (banner != null) screen.Children.Insert(0, Pad(Message(banner, warning), b: 12));
        body.Content = Pad(screen, 26, 22, 26, 28);
        body.ScrollToVerticalOffset(scroll);
    }

    private void Tell(string text, bool problem = false)
    {
        banner = text; warning = problem; Refresh(true);
    }

    private UIElement Side()
    {
        const string navy = "#142D3C", dim = "#A9BFCC";
        var root = new DockPanel();
        var logo = Col();
        for (int i = 0; i < 3; i++)
            logo.Children.Add(Pad(new Border
            {
                Width = 19,
                Height = 5,
                CornerRadius = new(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = ColorOf(i == 1 ? "#ABEBDD" : "#43CFB5")
            }, i == 1 ? 9 : i == 0 ? 0 : 3, 2, 0, 2));
        var navigation = Col(Pad(Flow(Pad(logo, t: 6, r: 10), Txt("Replan", 25, White, true)), 8, 8, 0, 22));
        foreach (int i in new[] { 0, 14, 12, 1, 2, 10, 8, 9, 13, 15, 16, 3, 4, 11, 5, 6, 7 })
        {
            var n = i;
            if (i == 0 || i == 8) navigation.Children.Add(Pad(Txt(i == 0 ? "プロジェクト" : "計画の調整", 12, dim, true), 12, i == 0 ? 0 : 13, 0, 6));
            if (i == 5) navigation.Children.Add(Pad(Box(null, "#304A5A", 0), 7, 12, 7, 10));
            var selected = n == page;
            var label = Flow(Pad(Icon(Symbols[n], selected ? "#75E9D5" : dim, 18), r: 9),
                Txt(Pages[n], Pages[n].Length > 8 ? 13 : 14, selected ? White : "#D4E0E6", selected));
            var btn = Id(Press(label, () => Go(n), selected ? "#24515A" : navy, null, 12, 9, 7), "nav" + i);
            btn.IsEnabled = pending == null && (!NoData || i == 6);
            btn.ToolTip = Pages[i] + "    Ctrl+" + (i == 9 ? "R" : i == 10 ? "G" : i == 11 ? "U" : i == 12 ? "D" : i == 13 ? "T" : i == 14 ? "W" : i == 15 ? "K" : i == 16 ? "L" : (i + 1).ToString());
            AutomationProperties.SetName(btn, Pages[i]);
            navigation.Children.Add(Pad(btn, b: 3));
        }
        var footer = Pad(Col(Flow(Pad(Dot("#60DAAE"), r: 8), Txt(IsRemote ? "Redmine 連携" : NoData ? "未取得" : "サンプル版", 12, White, true)),
            Pad(Txt(IsRemote ? $"取得 #{InputPlan.Basis.Snapshot}　{(Data.Stale ? "参照専用" : "同期済み")}" : "Redmine 未接続", 12, dim), 16, 5)), 12, 10, 0, 10);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = navigation, ClipToBounds = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        return Box(root, navy, 0, 12, 16);
    }

    private UIElement Header()
    {
        if (page == 12 && dailyFile != null)
            return Box(Flow(Pad(Icon("file", Teal), r: 10), Txt("保存済みの日次記録", 14, Ink, true),
                Pad(Chip("閲覧のみ", Blue, Sky), l: 12)), White, 0, 26, 18);
        if (IsRemote || NoData || page == 6) return ConnectionHeader();
        var left = Flow(Pad(Icon("calendar", Muted), r: 9),
            Txt($"{InputPlan.Basis.AsOf:yyyy年M月d日（ddd） HH:mm}", 14, Ink, true),
            Pad(Chip("サンプル", Blue, Sky), 15));
        var save = Id(Btn(dirty ? "保存 *" : "保存", Save, false, "save"), "save");
        save.IsEnabled = !editing;
        save.ToolTip = editing ? "案を追加してから保存してください。" : "現在の計画と試算条件を保存   Ctrl+S";
        var actions = Flow(Pad(Txt(Data.Urgent ? "割り込み対応" : "見積もり差異", 13, Muted), r: 12),
            Pad(Id(Btn("開く", Open, false, "open"), "open"), r: 8), save);
        var bar = Box(Row("* auto", left, actions), White, 0, 26, 13);
        bar.BorderBrush = ColorOf(Line); bar.BorderThickness = new(0, 0, 0, 1);
        return bar;
    }

    private UIElement TitleLine(string hint, UIElement? action = null) =>
        Pad(Row("* auto", Col(Txt(Pages[page], 25, Ink, true), Pad(Txt(hint, 13, Muted, false, true), t: 5)),
            action ?? new Border()), b: 18);

    private Button CompareButton() => Id(Btn("変更案を比較", () => Go(3), true, "compare"), "compare");
    private Button OutputButton() => Id(Btn("回答案を確認", () => Go(4), true, "arrow"), "output");

    internal bool CanDiscard() => !writing && (!dirty || MessageBox.Show(Window.GetWindow(this),
        IsRemote ? "このセッションでの試算を終了しますか？ 変更案は保存されません。" : "保存していない変更があります。変更を破棄して続けますか？", "Replan", MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);

    internal void SwitchTo(Workspace workspace)
    {
        CancelSearch();
        searchResult = null;
        draftInterruption = null;
        addedRanks.Clear();
        ResetDaily();
        ResetDelivery();
        ResetWbs();
        ResetPortfolio();
        Data = workspace;
        if (!IsRemote) sync = new RemoteSync();
        ganttOffset = 0;
        dirty = false;
        workerFilter = 0; changedOnly = false;
        selectedWork = InputPlan.Works.OrderBy(w => w.Estimate.Completed).FirstOrDefault()?.Id ?? 0;
        selectedWorker = InputPlan.Workers.FirstOrDefault()?.Id ?? 0;
        selectedDay = DateOnly.FromDateTime(InputPlan.Basis.AsOf.DateTime); offset = 0;
        Go(0);
    }
    private void Open()
    {
        var dlg = new OpenFileDialog { Title = "保存した計画を開く", Filter = "Replan 計画 (*.json)|*.json" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true || !CanDiscard()) return;
        try { SwitchTo(Workspace.Load(dlg.FileName)); Tell("保存した計画を読み込みました。"); }
        catch (Exception ex) { Tell("計画を開けませんでした。 " + ex.Message, true); }
    }
    private void Save()
    {
        var dlg = new SaveFileDialog
        {
            Title = "計画と試算条件を保存",
            FileName = "Replan-" + (Data.Urgent ? "割り込み対応" : "見積もり差異") + ".json",
            Filter = "Replan 計画 (*.json)|*.json",
            DefaultExt = ".json"
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try { Data.Save(dlg.FileName); dirty = false; Tell("計画を保存しました。 " + Path.GetFileName(dlg.FileName)); }
        catch (Exception ex) { Tell("保存できませんでした。 " + ex.Message, true); }
    }

    private ComboBox ScenarioChoice()
    {
        var choice = Id(Choice(Data.Scenarios.Select(s => s.Name),
            Data.Scenarios.ToList().IndexOf(Data.Selected), i => { Data.Select(Data.Scenarios[i].Name); banner = null; Refresh(); }), "scenario");
        choice.Width = 165;
        choice.VerticalAlignment = VerticalAlignment.Center;
        choice.ToolTip = Data.Selected.Name;
        return choice;
    }

    private static string FinishState(Project p, ProjectResult r) =>
        r.Finish == null ? Condition(r.State) : p.Deadline == null ? "納期未設定" :
        r.Finish > p.Deadline ? "納期超過" : r.Finish == p.Deadline ? "当日完了" : "余裕あり";

    private static Border Status(Project p, ProjectResult r) => FinishState(p, r) switch
    {
        "納期超過" => Chip("納期超過", Coral, Rose),
        "余裕あり" => Chip("余裕あり"),
        "当日完了" => Chip("当日完了", Blue, Sky),
        var text => Chip(text, Ochre, Sand)
    };

    private void Revise(Plan plan, string message)
    {
        try { Data.Revise(plan); dirty = true; Tell(message); }
        catch (Exception ex) { Tell("更新できませんでした。 " + ex.Message, true); }
    }
}
