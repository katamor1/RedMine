using System.Globalization;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private sealed record RankingSource(Insert? Insert,string? Target,DateOnly? Since,DateOnly? Wish,string History,Result Revision);
    private RankingSource? rankingSource;

    private void OpenRanking(Insert? insert,string? target = null,DateOnly? since = null,DateOnly? wish = null,string history = "")
    {
        rankingSource = new(insert,target,since,wish,history,Data.Normal);
        Go(16);
    }

    private StackPanel RankingPage()
    {
        var normal = Data.Normal;
        var source = rankingSource;
        var added = source?.Insert;
        var screen = Col(TitleLine("同じ過去案件で各案を試し、納期超過を減らせる対策を選びます。",
            Btn("割り込みを試す",() => Go(9),false,"plus")));
        string? hold = source != null && !ReferenceEquals(source.Revision,normal)
            ? "計画が変わりました。条件を指定し直してください。" : Data.Hold;
        if (hold != null)
        {
            screen.Children.Add(Id(Message(hold,true),"rankingBlocked"));
            return screen;
        }
        var plan = InputPlan;
        var active = plan.Works.Where(w => w.Required && !w.Estimate.Completed).Select(w => w.ProjectId).ToHashSet();
        var projects = plan.Projects.Where(p => active.Contains(p.Id)).ToList();
        if (added != null) projects.Insert(0,added.Project);
        if (projects.Count == 0)
        {
            screen.Children.Add(Message("未完了の必須工程がある案件はありません。"));
            return screen;
        }
        static string Iso(DateOnly? d) => d?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) ?? "";
        var index = Math.Max(0,projects.FindIndex(p => p.Id == source?.Target));
        var today = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var request = Id(Input(Iso(source?.Target != null ? source.Wish : projects[index].Requested),120),"rankingRequested");
        var since = Id(Input(Iso(source?.Since ?? today.AddYears(-1)),120),"rankingSince");
        var history = Id(Input(source?.History ?? "",double.NaN),"rankingHistory");
        history.ToolTip = "例　12,15,19　空欄は取得済みの他案件から抽出";
        var preparation = Id(Input("0",84),"rankingPreparation");
        var shown = Col();
        var status = Id(Txt("",13,Muted,true,true),"rankingStatus");
        var run = Id(Btn("再選定",() => { },true,"compare"),"runRanking");
        var cancel = Id(Btn("中止",CancelSearch),"cancelRanking");
        cancel.Visibility = Visibility.Collapsed;
        int revision = 0;
        void Reset()
        {
            revision++;
            shown.Children.Clear();
            status.Text = "条件を変更しました。「再選定」で更新してください。";
            status.Foreground = ColorOf(Ochre);
        }
        var deadline = Txt("",14,Ink,true);
        void UpdateDeadline() => deadline.Text = projects[index].Deadline == null ? "未設定" : Iso(projects[index].Deadline);
        UpdateDeadline();
        var selector = Id(Choice(projects.Select(p => $"{p.Id}　{(p.Id == added?.Project.Id ? added.Task.Skill + "（割り込み）" : Names.Project(p.Id))}"),index,i =>
        {
            index = i;
            request.Text = Iso(projects[i].Requested);
            UpdateDeadline();
            Reset();
        }),"rankingProject");
        foreach (var field in new[] { request,since,history,preparation }) field.TextChanged += (_,_) => Reset();
        static StackPanel Field(string title,FrameworkElement field)
        {
            AutomationProperties.SetName(field,title);
            return Col(Txt(title,12,Muted,true),Pad(field,t:6));
        }
        var fields = Row("1.45* 105 130 130 1* 97",Pad(Field("対象案件",selector),r:10),Field("合意納期",Pad(deadline,t:7)),
            Field("希望日",request),Field("履歴の開始日",since),Pad(Field("過去案件ID",history),r:10),Field("代行準備（h）",preparation));
        var form = Col(Row("* auto",fields,Pad(Flow(run,cancel),l:4,t:20)),
            Pad(Txt("過去案件IDはカンマ区切り、空欄は自動抽出。代行準備は交代1件あたり0～24時間、15分単位で指定します。",12,Muted,false,true),t:10),status);
        if (added != null) form.Children.Insert(0,Pad(Id(Txt($"割り込み {added.Project.Id} を全案に含めます。対象案件を切り替えて既存案件への影響も確認できます。",13,Blue,true,true),"rankingInsert"),b:9));
        screen.Children.Add(Pad(Card(form,16,13),b:12));
        screen.Children.Add(shown);

        async Task Calculate()
        {
            CancelSearch();
            using var cts = new CancellationTokenSource();
            search = cts;
            var version = ++revision;
            shown.Children.Clear();
            try
            {
                var first = ConnectionSettings.ParseDate(since.Text.Trim());
                DateOnly? wish = string.IsNullOrWhiteSpace(request.Text) ? null : ConnectionSettings.ParseDate(request.Text.Trim());
                if (!decimal.TryParse(preparation.Text.Trim(),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var hours))
                    throw new ArgumentException("代行準備は時間で入力してください。例　1.5");
                var ids = history.Text.Split([',','、','，',' ','　'],StringSplitOptions.RemoveEmptyEntries);
                var target = projects[index];
                var input = plan with { Projects=plan.Projects.Select(p => p.Id == target.Id ? p with { Requested=wish } : p).ToArray() };
                var insert = added != null && added.Project.Id == target.Id ? added with { Project=added.Project with { Requested=wish } } : added;
                fields.IsEnabled = false;
                run.Visibility = Visibility.Collapsed;
                cancel.Visibility = Visibility.Visible;
                status.Foreground = ColorOf(Teal);
                status.Text = "勤務枠と先行関係を確認し、対策ごとに過去の見積差を再現しています…";
                var result = await Task.Run(() => RiskRanking.Calculate(input,target.Id,first,insert,wish,
                    ids.Length == 0 ? null : ids,hours,cts.Token),cts.Token);
                bool Current() => page == 16 && revision == version && ReferenceEquals(normal,Data.Normal) && Data.Hold == null;
                if (cts.IsCancellationRequested || search != cts || !Current()) throw new OperationCanceledException();
                status.Text = "";
                DrawRanking(shown,result,Current);
            }
            catch (OperationCanceledException) { status.Text = "選定を中止しました。"; }
            catch (Exception ex) { status.Text = ex.Message; status.Foreground = ColorOf(Coral); }
            finally
            {
                if (search == cts) search = null;
                fields.IsEnabled = true;
                run.Visibility = Visibility.Visible;
                cancel.Visibility = Visibility.Collapsed;
            }
        }
        run.Click += (_,_) => SearchTask = Calculate();
        SearchTask = Calculate();
        return screen;
    }

    private void DrawRanking(StackPanel panel,RiskComparison comparison,Func<bool> current)
    {
        static string P(decimal? p) => RankingStudy.Percent(p);
        static string Date(DateOnly? d) => d?.ToString("M/d",CultureInfo.InvariantCulture) ?? "—";
        string Title(RiskRow row) => RankingStudy.Title(row,Names);
        string Label(RiskRow row) => RankingStudy.Label(comparison,row);
        var basis = comparison.Baseline;
        var best = comparison.Best;
        var feedback = Txt("",13,Muted,true,true);
        void Execute(Action action)
        {
            try
            {
                if (!current()) throw new InvalidOperationException("条件が変わりました。再選定してください。");
                action();
                feedback.Foreground = ColorOf(Teal);
            }
            catch (Exception ex) { feedback.Text = ex.Message; feedback.Foreground = ColorOf(Coral); }
        }
        void Export()
        {
            var dialog = new SaveFileDialog { FileName="再計画の推奨.csv",Filter="CSV (*.csv)|*.csv",DefaultExt=".csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            Execute(() => { WriteCsv(dialog.FileName,RankingStudy.Csv(comparison,Names)); feedback.Text="比較結果を保存しました。"; });
        }
        var csv = Id(Btn("比較 CSV",Export,false,"download"),"rankingCsv");
        var head = Col(Row("* auto",Flow(Pad(Chip(best == null ? "保留" : Label(best),best == null ? Ochre : Teal,
            best == null ? Sand : Wash),r:10),Id(Txt(best == null ? "選定に必要な条件を確認してください" :
            best.IsBaseline ? "現在の配置を維持" : "実施候補",17,Ink,true),"rankingDecision"),
            Pad(Txt($"履歴 {basis.Risk.Samples}案件　対策 {comparison.Evaluated}案を検査" +
                (comparison.Truncated ? "（探索上限に到達）" : ""),12,Muted),l:14)),csv),feedback);
        panel.Children.Add(Pad(Card(head,16,13),b:12));
        if (best == null)
        {
            head.Children.Add(Pad(Id(Message(comparison.Hold ?? "実施可能な案がありません。",true),"rankingHold"),t:9));
            head.Children.Add(Pad(Txt("合意納期または希望日、同じ工程の完了済み案件5件以上、勤務枠や固定条件を確認してください。",
                13,Muted,false,true),t:10));
            return;
        }
        head.Children.Add(Pad(Id(Txt(Title(best),16,Ink,true,true),"rankingTitle"),t:7));
        static Border Tile(string key,string label,string value,string notes,string color,string bg) =>
            Box(Col(Txt(label,12,Muted,true),Pad(Id(Txt(value,20,color,true),key),t:4),
                Pad(Txt(notes,12,Muted,false,true),t:4)),bg,8,12,9);
        var a = basis.Risk;
        var b = best.Risk;
        head.Children.Add(Pad(Row("* * * *",
            Pad(Tile("rankingLate","合意納期の超過率",$"{P(a.LatePercent)} → {P(b.LatePercent)}",
                b.LateCases == null ? "未設定" : $"{Date(b.Deadline)} 超過 {b.LateCases} / {b.Samples}件",Teal,Wash),r:7),
            Pad(Tile("rankingWish","希望日の超過率",$"{P(a.RequestLatePercent)} → {P(b.RequestLatePercent)}",
                b.RequestLateCases == null ? "未設定" : $"{Date(b.Requested)} 超過 {b.RequestLateCases} / {b.Samples}件",Ink,CanvasColor),r:7),
            Pad(Tile("rankingDate","回答候補  P80",$"{Date(a.P80)} → {Date(b.P80)}",
                $"計画完了 {Date(a.Baseline)} → {Date(b.Baseline)}",Ink,CanvasColor),r:7),
            Tile("rankingConfidence","予測の信頼度",$"{a.Confidence} → {b.Confidence}",
                $"本人実績 最少 {b.Factors.Min(f => f.Personal)} / {b.Samples}案件",
                b.Confidence=="低" ? Ochre : Ink,b.Confidence=="低" ? Sand : CanvasColor)),t:10));
        head.Children.Add(Pad(Id(Txt(RankingStudy.Reason(comparison,best),13,Ink,false,true),"rankingReason"),t:9));
        if (comparison.Pending is { } pendingRow)
            head.Children.Add(Pad(Box(Id(Txt($"承認候補　{Title(pendingRow)}　納期超過 {P(pendingRow.Risk.LatePercent)}　希望日超過 {P(pendingRow.Risk.RequestLatePercent)}",
                13,Ochre,true,true),"rankingPending"),Sand,6,10,7),t:9));

        var rows = RankingStudy.DisplayRows(comparison);
        var table = Col();
        var grid = new ScrollViewer { Content=table,MaxHeight=252,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
        var details = Col();
        panel.Children.Add(Pad(Card(grid,0,0),b:12));
        panel.Children.Add(details);
        void Select(RiskRow selected)
        {
            table.Children.Clear();
            details.Children.Clear();
            const string cols = "87 * 64 70 70 60 63 65 73";
            table.Children.Add(Heading(cols,"判定","配置・勤務の変更","完了","納期超過","希望超過","信頼度","準備","追加勤務","最大負荷"));
            int i=0;
            foreach (var row in rows)
            {
                var r = row.Risk;
                bool chosen = ReferenceEquals(row,selected);
                var flag = row.Hold != null ? Chip(Label(row),Coral,Rose) : row.Pending ? Chip(Label(row),Ochre,Sand) :
                    ReferenceEquals(row,best) ? Chip(Label(row),Teal,Wash) : Chip(Label(row),Muted,CanvasColor);
                var cell = Row(cols,flag,Pad(Txt(Title(row),13,Ink,chosen,true),r:8),Txt(Date(r.Baseline),13),
                    Txt(P(r.LatePercent),13,Ink,true),Txt(P(r.RequestLatePercent),13),Txt(r.Confidence,13,r.Confidence=="低" ? Ochre : Ink),
                    Txt(H(row.Preparation),13),Txt(H(row.Added),13),Txt($"{row.PeakLoad:0.#}%",13));
                table.Children.Add(Rule());
                table.Children.Add(Id(Press(cell,() => Select(row),chosen ? Wash : White,null,18,8,0),"rankingRow"+i++));
            }
            var chosenResult = selected.Result;
            var risk = selected.Risk;
            var original = InputPlan.Projects.FirstOrDefault(p => p.Id==risk.ProjectId);
            Change[] changes = chosenResult.Changes;
            if (risk.Requested is DateOnly date && original != null && original.Requested!=date)
                changes = [..changes,new RequestDate(risk.ProjectId,date)];
            bool create = changes.Length > 0;
            void Apply()
            {
                if (!create) Data.Select(Data.Scenarios[0].Name);
                else
                {
                    int number = Data.Scenarios.Count;
                    while (Data.Scenarios.Any(s => s.Name == $"リスク比較 {number}")) number++;
                    Data.AddRecommendation($"リスク比較 {number}",changes);
                    dirty = true;
                }
                Go(3);
            }
            var apply = Id(Btn(create ? "比較案に追加" : "現行案を開く",() => Execute(Apply),true,create ? "plus" : "arrow"),"applyRanking");
            apply.IsEnabled = selected.Hold == null && !selected.Pending;
            var info = Col(Row("* auto",Txt($"選択中　{Label(selected)}　{Title(selected)}",15,Ink,true,true),Pad(apply,l:10)),
                Pad(Txt(RankingStudy.Reason(comparison,selected),13,selected.Hold != null ? Coral : Ink,false,true),t:6),
                Pad(Id(Txt($"他案件の納期超過　基準 {basis.OtherLateCases}例 → 選択案 {selected.OtherLateCases}例（{risk.Samples}例中）　" +
                    $"新規超過・悪化など {selected.WorsenedCases}例",13,selected.OtherLateCases > 0 ? Ochre : Muted,false,true),"rankingOthers"),t:7),
                Pad(Txt($"計画上の他案件の完了後退 {selected.OtherDelayed}件　変更チケット {selected.ChangedTickets}件　" +
                    $"残業 {H(selected.Overtime)}　休日 {H(selected.Holiday)}　負荷の標準偏差 {selected.Imbalance:0.#}pt",13,Muted,false,true),t:7));
            if (risk.Requested == null && original?.Requested != null)
                info.Children.Add(Pad(Txt($"希望日は今回の選定から除外しています。比較画面では元の希望日 {Date(original.Requested)} が残ります。",13,Ochre,false,true),t:7));
            if (selected.Pending) info.Children.Add(Pad(Message("「能力・勤務設定」で勤務枠の承認を確認し、再選定してください。",true),t:8));
            if (!selected.IsBaseline || create)
            {
                try
                {
                    var notes = new Report(InputPlan,Data.Normal,chosenResult,Title(selected),Names).Adjustments().ToArray();
                    if (notes.Length > 0) info.Children.Add(Pad(Message(string.Join(Environment.NewLine,notes),selected.Pending),t:8));
                }
                catch (InvalidOperationException ex) { info.Children.Add(Pad(Message(ex.Message,true),t:8)); apply.IsEnabled=false; }
            }
            info.Children.Add(Pad(Txt("負荷は基準日から最長14暦日の稼働可能時間に対する割合です。比較案に追加してもRedmineは更新されません。",12,Muted,false,true),t:8));
            details.Children.Add(Pad(Card(info,16,13),b:12));
            var evidence = Col();
            var expand = Id(new Expander { Header="選択案の納期リスクと工程別の根拠を表示",Content=evidence,
                FontSize=14,Foreground=ColorOf(Ink) },"rankingEvidence");
            expand.Expanded += (_,_) =>
            {
                if (evidence.Children.Count==0) DrawRisk(evidence,selected.Risk,Title(selected),current);
            };
            details.Children.Add(expand);
        }
        Select(best);
    }
}
