using System.Globalization;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private RecommendationSet? searchResult;
    private Insert? draftInterruption;
    private readonly Dictionary<int, Scenario> addedRanks = [];
    private Result? searchedNormal;
    private CancellationTokenSource? search;
    internal Task SearchTask { get; private set; } = Task.CompletedTask;
    private int choiceIndex;
    private string ProjectTitle(string id) => Names.Project(id);
    private string WorkTitle(int id) => Chosen.Changes.OfType<Insert>().FirstOrDefault(x => x.Task.Id == id)
        is { } item ? ProjectTitle(item.Project.Id) : Names.Work(id);

    private void CancelSearch()
    {
        search?.Cancel();
        search = null;
    }

    private StackPanel StaffingPage()
    {
        var screen = CapacityPage();
        if (InputPlan.Workers.Length == 0) return screen;
        void SaveSettings()
        {
            var dialog = new SaveFileDialog { FileName = "勤務設定.staff.json", Filter = "担当者設定 (*.staff.json)|*.staff.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                WorkforceFile.Save(Data, dialog.FileName);
                Tell("適用済みの全員分の設定を保存しました。担当者IDと勤務条件を含むため社内で管理してください。");
            }
            catch (Exception ex) { Tell(ex.Message, true); }
        }
        void LoadSettings()
        {
            var dialog = new OpenFileDialog { Filter = "担当者設定 (*.staff.json)|*.staff.json" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            if (MessageBox.Show(Window.GetWindow(this),
                "全員の勤務設定を読み込み、未適用の編集を破棄して再計算します。追加勤務は未承認として読み込みます。続けますか？",
                "勤務設定の読込", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                WorkforceFile.Load(Data, dialog.FileName);
                dirty = true;
                Tell("全員の設定を反映しました。追加勤務の承認状態を再確認してください。");
            }
            catch (Exception ex) { Tell("読み込めませんでした。 " + ex.Message, true); }
        }
        var controls = Flow(Btn("読込", LoadSettings, false, "open"), Pad(Btn("設定を保存", SaveSettings, false, "save"), l: 8));
        controls.IsEnabled = !Data.Stale;
        screen.Children.Insert(Math.Min(1, screen.Children.Count), Pad(Row("* auto",
            Txt("適用済みの勤務設定を全員分まとめて保存・再利用できます。", 13, Muted, false, true), controls), b: 12));
        return screen;
    }

    private StackPanel ReplanningPage()
    {
        var pagePanel = Col(TitleLine("通常勤務を基準に、全案件への影響と納期を比較します。", Btn("能力・勤務設定", () => Go(8), false, "calendar")));
        if (Data.Hold != null || InputPlan.Workers.Length == 0)
        {
            pagePanel.Children.Add(Message("担当者・勤務枠と同期状態を確認してから再計画してください。", true));
            return pagePanel;
        }
        if (searchedNormal != Data.Normal) searchResult = null;
        var plan = InputPlan;
        var staff = plan.Workers.Where(w => w.Complete && w.Skills.Length > 0).OrderBy(w => w.Id).ToArray();
        var prior = draftInterruption;
        var first = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var add = Id(new CheckBox { Content = "割り込みを仮登録して試算", IsChecked = prior != null, FontWeight = FontWeights.SemiBold }, "includeRush");
        add.IsEnabled = staff.Length > 0 || prior != null;
        var priorId = prior?.Project.Id ?? "";
        var title = Id(Input(priorId.StartsWith("仮・", StringComparison.Ordinal) ? priorId[2..] : priorId, 184), "rushTitle");
        title.MaxLength = 32;
        var hours = Id(Input(prior?.Task.Estimate.Planned?.ToString(CultureInfo.InvariantCulture) ?? "6", 83), "rushHours");
        var start = Id(Input((prior?.Task.Start ?? first).ToString("yyyy-MM-dd"), 120), "rushStart");
        var due = Id(Input((prior?.Project.Deadline ?? first).ToString("yyyy-MM-dd"), 120), "rushDue");
        var urgent = Id(new CheckBox { Content = "緊急を優先", IsChecked = prior?.Task.Urgent ?? true, VerticalAlignment = VerticalAlignment.Center }, "rushUrgent");
        var personIndex = prior == null && staff.Length > 0 ? 0 : Array.FindIndex(staff, s => s.Id == prior?.Task.WorkerId);
        var skill = Id(new ComboBox { FontSize = 13, Width = 155 }, "rushSkill");
        void PickWorker(int i)
        {
            var person = staff[i];
            skill.ItemsSource = person.Skills.Select(s => IsRemote ? s : Skill(s)).ToArray();
            skill.SelectedIndex = prior?.Task.WorkerId == person.Id ? Array.IndexOf(person.Skills, prior.Task.Skill) : 0;
        }
        var owner = Id(Choice(staff.Select(w => $"{Names.Worker(w.Id)}  #{w.Id}"), staff.Length == 0 ? -1 : personIndex, PickWorker), "rushOwner");
        owner.Width = 168;
        if (personIndex >= 0) PickWorker(personIndex);
        static StackPanel Field(string label, FrameworkElement control) => Pad(Col(Txt(label, 12, Muted), Pad(control, t: 4)), r: 18, t: 12);
        var form = new WrapPanel();
        foreach (var field in new[] {Field("仮案件名",title), Field("担当者",owner), Field("工程",skill),
            Field("補正済み時間",hours), Field("開始可能日",start), Field("納期",due)}) form.Children.Add(field);
        form.Children.Add(Pad(urgent, t: 31));
        var detail = Col(form, Pad(Txt("日付は yyyy-MM-dd。緊急は着手済みの作業より優先します。仮案件は端末内の試算に限ります。", 12, Muted, false, true), t: 10));
        var output = Col();
        var error = Txt("", 13, Coral, true, true);
        var run = Id(Btn("候補を計算", () => { }, true, "compare"), "runSearch");
        var cancel = Id(ActionText("中止", CancelSearch), "cancelSearch");
        cancel.Visibility = Visibility.Collapsed;
        var fields = Col(Flow(add, Pad(Txt("任意", 12, Muted), l: 10)), detail);
        void Changed()
        {
            output.Children.Clear();
            searchResult = null;
            addedRanks.Clear();
            if (add.IsChecked != true) draftInterruption = null;
            error.Text = "";
            detail.Visibility = add.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
        detail.Visibility = add.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        foreach (var input in new[] { title, hours, start, due }) input.TextChanged += (_, _) => Changed();
        foreach (var box in new[] { add, urgent })
        {
            box.Checked += (_, _) => Changed();
            box.Unchecked += (_, _) => Changed();
        }
        owner.SelectionChanged += (_, _) => Changed();
        skill.SelectionChanged += (_, _) => Changed();
        var hint = Txt("着手済みの担当は固定。登録済みの追加勤務枠と未着手の代行・予約移動・優先度を検討します。", 13, Muted, false, true);
        pagePanel.Children.Add(Pad(Card(Col(fields, Pad(Rule(), t: 12, b: 12),
            Row("* auto", Col(hint, error), Flow(cancel, run)))), b: 14));
        pagePanel.Children.Add(output);
        void Render()
        {
            output.Children.Clear();
            if (searchResult is { } set) DrawResults(output, plan, set, Render);
        }
        Render();
        async Task CalculateAsync()
        {
            CancelSearch();
            using var cts = new CancellationTokenSource();
            search = cts;
            try
            {
                Changed();
                Insert? insertion = null;
                if (add.IsChecked == true)
                {
                    string name = title.Text.Trim();
                    if (name.Length == 0 || name.Any(char.IsControl)) throw new ArgumentException("仮案件名を入力してください。");
                    if (!decimal.TryParse(hours.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount is <= 0 or > 10000)
                        throw new ArgumentException("補正済み時間は0を超え10,000以下の数値で入力してください。");
                    if (owner.SelectedIndex < 0 || skill.SelectedIndex < 0) throw new ArgumentException("担当者と工程を選んでください。");
                    var release = ConnectionSettings.ParseDate(start.Text.Trim());
                    var limit = ConnectionSettings.ParseDate(due.Text.Trim());
                    if (release < first || limit < release || limit >= first.AddDays(plan.Days))
                        throw new ArgumentException("開始可能日は基準日以降、納期は開始可能日以降かつ計算期間内で指定してください。");
                    var worker = staff[owner.SelectedIndex];
                    string code = worker.Skills[skill.SelectedIndex];
                    string id = "仮・" + name;
                    if (plan.Projects.Any(p => p.Id == id)) throw new ArgumentException("案件名が重複しています。");
                    var ids = plan.Works.Select(w => w.Id).ToHashSet();
                    int ticket = 1000000;
                    while (ids.Contains(ticket)) ticket++;
                    insertion = new(new(id, limit), new(ticket, id, worker.Id, new(amount), code, release, limit, Urgent: urgent.IsChecked == true));
                }
                run.IsEnabled = fields.IsEnabled = false;
                cancel.Visibility = Visibility.Visible;
                hint.Text = "全案件の作業時間を再配置し、各案の影響を計算しています…";
                var original = Data.Normal;
                var found = await Task.Run(() => Recommendations.Evaluate(plan, insertion, cts.Token), cts.Token);
                if (search != cts || cts.IsCancellationRequested || original != Data.Normal || Data.Hold != null) return;
                searchedNormal = original;
                draftInterruption = insertion;
                searchResult = found;
                choiceIndex = 0;
                Render();
            }
            catch (OperationCanceledException) { error.Text = "計算を中止しました。"; }
            catch (Exception ex) { error.Text = ex.Message; }
            finally
            {
                if (search == cts) search = null;
                run.IsEnabled = fields.IsEnabled = true;
                cancel.Visibility = Visibility.Collapsed;
                hint.Text = "申請前の追加勤務は条件付きです。候補を比較案に追加してもRedmineは変更されません。";
            }
        }
        run.Click += (_, _) => SearchTask = CalculateAsync();
        return pagePanel;
    }

    private void DrawResults(StackPanel target, Plan plan, RecommendationSet set, Action redraw)
    {
        var baseline = Recommendations.Describe(plan, set.Baseline);
        var inserted = set.Baseline.Changes.OfType<Insert>().SingleOrDefault();
        var before = Recommendations.Describe(plan, set.Before);
        var best = set.Candidates.FirstOrDefault();
        var heading = !set.Baseline.Feasible && best == null ? "未配置の工程や入力条件を確認してください。" :
            baseline.MeetsAllDeadlines ? "追加の対策なしで全案件が納期内です。" :
            best?.MeetsAllDeadlines == true ? (best.Conditional ? "承認を条件に全納期を守れる案があります。" : "全案件が納期内に収まる候補があります。") :
            baseline.LateCount == 0 && set.Baseline.Feasible ? "納期未設定の案件があります。" : "試した条件では全案件の納期超過を解消できません。";
        string count = $"{set.Evaluated}案を検査　{set.Candidates.Length}案を提示" + (set.Truncated ? "（探索上限あり）" : "");
        var delivery = Id(Btn("納期を試算", () => OpenDelivery(inserted), false, "calendar"), "deliveryFromSearch");
        delivery.IsEnabled = set.Before.Feasible && set.Baseline.Feasible;
        var ranking = Id(Btn("リスクで選定", () => OpenRanking(inserted), false, "compare"), "rankingFromSearch");
        ranking.IsEnabled = delivery.IsEnabled;
        target.Children.Add(Pad(Row("* auto", Id(Txt(heading, 15, Ink, true, true), "searchSummary"),
            Flow(Pad(Txt(count, 12, Muted),r: 12),delivery,Pad(ranking,l:8))), b: 10));
        if (best == null && baseline.LateCount > 0)
            target.Children.Add(Pad(Txt("代行には未着手工程の標準工数と代行者の係数が必要です。追加勤務を試す場合は勤務枠と上限を確認してください。", 13, Muted, false, true), b: 10));
        string Caption(Recommendation item) => Recommendations.Title(item.Result, Names.Worker, ProjectTitle);
        var entries = set.Candidates.ToList();
        entries.Add(baseline);
        if (inserted != null) entries.Add(before);
        var table = Col();
        const string columns = "55 3* 64 70 67 82";
        table.Children.Add(Heading(columns, "順位", "変更内容", "超過", "延べ遅れ", "追加", "判定"));
        for (int i = 0; i < entries.Count; i++)
        {
            var n = i;
            var item = entries[i];
            var selected = choiceIndex == i;
            var result = item.Result;
            var flag = !result.Feasible ? Chip("要確認", Coral, Rose) :
                item.Conditional ? Chip("条件付", Ochre, Sand) : item.MeetsAllDeadlines ? Chip("納期内") :
                item.LateCount > 0 ? Chip("超過", Coral, Rose) : Chip("未設定", Ochre, Sand);
            var rank = i < set.Candidates.Length ? $"{i + 1}" : "基準";
            var text = Caption(item);
            var cell = Row(columns, Txt(rank, 13, selected ? Teal : Muted, true), Txt(text, 13, Ink, selected, true),
                Txt(result.Feasible ? $"{item.LateCount}件" : "—", 13, item.LateCount > 0 ? Coral : Ink),
                Txt(result.Feasible ? $"{item.LateDays}日" : "—", 13), Txt(H(item.ExtraHours), 13), flag);
            var button = Id(Press(cell, () => { choiceIndex = n; redraw(); }, selected ? Wash : White, null, 18, 8, 0), "rank" + i);
            button.ToolTip = text;
            table.Children.Add(Rule());
            table.Children.Add(button);
        }
        var grid = new ScrollViewer { Content = table, MaxHeight = 286, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var selectedRow = (FrameworkElement)table.Children[2 + choiceIndex * 2];
        grid.Loaded += (_, _) =>
        {
            var bottom = selectedRow.TranslatePoint(new Point(0, selectedRow.ActualHeight), table).Y;
            grid.ScrollToVerticalOffset(Math.Max(0, bottom - grid.ViewportHeight));
        };
        target.Children.Add(Pad(Card(grid, 0, 0), b: 12));
        var active = entries[choiceIndex];
        var chosen = active.Result;
        bool alreadyAdded = addedRanks.TryGetValue(choiceIndex, out var added) && Data.Scenarios.Contains(added);
        var message = Txt("", 13, Coral, true, true);
        void Use(int destination)
        {
            try
            {
                if (Data.Normal != searchedNormal || Data.Hold != null) throw new InvalidOperationException("条件が変わりました。再計算してください。");
                if (chosen.Changes.Length == 0) Data.Select(Data.Scenarios[0].Name);
                else if (alreadyAdded) Data.Select(added!.Name);
                else
                {
                    string prefix = inserted?.Project.Id ?? "再計画";
                    int number = Data.Scenarios.Count;
                    while (Data.Scenarios.Any(s => s.Name == $"{prefix} {number}")) number++;
                    Data.AddRecommendation($"{prefix} {number}", chosen.Changes);
                    addedRanks[choiceIndex] = Data.Selected;
                    dirty = true;
                }
                Go(destination);
            }
            catch (Exception ex) { message.Text = ex.Message; }
        }
        bool create = !alreadyAdded && chosen.Changes.Length > 0;
        var chart = Btn("横断ガントへ", () => Use(10));
        chart.ToolTip = create ? "比較案に追加して、案件横断ガントを開きます。" : "選んだ案の案件横断ガントを開きます。";
        var actions = Flow(chart, Pad(Id(Btn(create ? "比較案に追加" : "比較案を開く", () => Use(3), true, create ? "plus" : "arrow"), "applyRank"), l: 8));
        actions.IsEnabled = chosen.Feasible && Data.Hold == null;
        var info = Col(Row("* auto", Txt(Caption(active), 15, Ink, true, true), actions), message);
        var detail = new List<string>();
        try
        {
            detail.AddRange(new Report(plan, set.Before, chosen, active.Title, Names).Adjustments());
        }
        catch (InvalidOperationException ex) { detail.Add(ex.Message); }
        if (detail.Count > 0) info.Children.Add(Pad(Message(string.Join(Environment.NewLine, detail), active.Conditional), t: 8));
        foreach (var warning in chosen.Diagnostics.Take(5))
            info.Children.Add(Pad(Txt(DiagnosticText(warning), 13, Coral, false, true), t: 5));
        var cols = "2* * * * *";
        info.Children.Add(Pad(Heading(cols, "案件", "合意納期", "通常", "対策なし", "選択案"), t: 12));
        foreach (var project in plan.Projects.Concat(inserted == null ? [] : new[] { inserted.Project }))
        {
            var date = chosen.Projects.GetValueOrDefault(project.Id)?.Finish;
            info.Children.Add(Strip(Row(cols, Txt(ProjectTitle(project.Id), 13, Ink, true, true),
                Txt(DateText(project.Deadline)), Txt(DateText(set.Before.Projects.GetValueOrDefault(project.Id)?.Finish)),
                Txt(DateText(set.Baseline.Projects.GetValueOrDefault(project.Id)?.Finish)),
                Txt(DateText(date), 14, date > project.Deadline ? Coral : Teal, true)), White, 6));
        }
        target.Children.Add(Card(info));
    }
}
