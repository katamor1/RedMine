using System.Globalization;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private sealed record RiskSource(Plan Plan,string ProjectId,string Label,Change[] Changes,
        DateOnly? Requested,int Origin,Result Revision);
    private RiskSource? riskSource;

    private void InspectRisk(Plan plan,string id,string title,Change[] changes,DateOnly? date,int origin)
    {
        riskSource = new(plan,id,title,changes,date,origin,Data.Normal);
        Go(15);
    }

    private StackPanel RiskPage()
    {
        var normal = Data.Normal;
        var source = riskSource;
        int origin = source?.Origin ?? 0;
        var screen = Col(TitleLine("過去の予定と実績の差を、現在の担当と勤務枠で再現します。",
            source == null ? Btn("納期の試算",() => Go(13),false,"calendar") :
            Id(Btn(origin == 14 ? "WBSに戻る" : "試算に戻る",() => Go(origin)),"riskBack")));
        string? Hold() => source == null ? Data.Hold :
            !ReferenceEquals(source.Revision,Data.Normal) ? "計画が変わりました。元の画面から再試算してください。" :
            origin == 14 ? WbsOutput.Hold(Data,source.ProjectId) : Data.Hold;
        if (Hold() is { } hold)
        {
            screen.Children.Add(Id(Message(hold,true),"riskBlocked"));
            return screen;
        }
        var plan = source?.Plan ?? InputPlan;
        var active = plan.Works.Where(w => w.Required && !w.Estimate.Completed).Select(w => w.ProjectId).ToHashSet();
        var changes = source?.Changes ?? [];
        var projects = plan.Projects.Concat(changes.OfType<Insert>().Select(x => x.Project))
            .Where(p => source == null ? active.Contains(p.Id) : p.Id == source.ProjectId).ToArray();
        if (projects.Length == 0)
        {
            screen.Children.Add(Message("未完了の必須工程がある案件はありません。"));
            return screen;
        }
        var today = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        static string ISO(DateOnly? d) => d?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) ?? "";
        int index = 0;
        string mode = source?.Label ?? "通常勤務";
        var shown = Col();
        var status = Id(Txt("",13,Muted,true,true),"riskStatus");
        var deadline = Txt("",14,Ink,true);
        var request = Id(Input(ISO(source?.Requested ?? projects[0].Requested),123),"riskRequested");
        var since = Id(Input(ISO(today.AddYears(-1)),123),"riskSince");
        var history = Id(Input("",double.NaN),"riskHistory");
        history.ToolTip = "例　12,15,19　　空欄なら対象外の全案件から抽出";
        var run = Id(Btn("再計算",() => { },true,"bars"),"runRisk");
        var cancel = Id(Btn("中止",CancelSearch),"cancelRisk");
        cancel.Visibility = Visibility.Collapsed;
        void Reset()
        {
            shown.Children.Clear();
            status.Text = "条件を変更しました。「再計算」で更新してください。";
            status.Foreground = ColorOf(Ochre);
        }
        void UpdateDeadline() => deadline.Text = projects[index].Deadline == null ? "未設定" : ISO(projects[index].Deadline);
        UpdateDeadline();
        var selector = Id(Choice(projects.Select(p => $"{p.Id}　{Names.Project(p.Id)}"),index,i =>
        {
            index = i;
            request.Text = ISO(projects[i].Requested);
            UpdateDeadline();
            Reset();
        }),"riskProject");
        selector.IsEnabled = source == null;
        request.TextChanged += (_,_) => Reset();
        since.TextChanged += (_,_) => Reset();
        history.TextChanged += (_,_) => Reset();
        static StackPanel Field(string title,FrameworkElement field)
        {
            AutomationProperties.SetName(field,title);
            return Col(Txt(title,12,Muted,true),Pad(field,t:6));
        }
        var fields = Row("1.4* 116 133 133 1*",Pad(Field("対象案件",selector),r:11),
            Field("合意納期",Pad(deadline,t:7)),Field("希望日",request),Field("履歴の完了日以降",since),Field("過去案件ID（任意）",history));
        var form = Col(Row("* auto",fields,Pad(Flow(run,cancel),l:12,t:20)));
        form.Children.Add(Pad(Flow(Pad(Chip(mode,Blue,Sky),r:10),
            Txt("日付は yyyy-MM-dd。過去案件IDはカンマ区切り。空欄は取得済みの他案件から抽出します。",12,Muted)),t:11));
        form.Children.Add(status);
        screen.Children.Add(Pad(Card(form,16,13),b:12));
        screen.Children.Add(shown);
        async Task Calculate()
        {
            CancelSearch();
            using var cts = new CancellationTokenSource();
            search = cts;
            shown.Children.Clear();
            try
            {
                var first = ConnectionSettings.ParseDate(since.Text.Trim());
                DateOnly? wish = string.IsNullOrWhiteSpace(request.Text) ? null : ConnectionSettings.ParseDate(request.Text.Trim());
                string[] ids = history.Text.Split([',','、','，',' ','　'],StringSplitOptions.RemoveEmptyEntries);
                var target = projects[index];
                // A cleared requested date must not silently restore the original value.
                var input = plan with { Projects = plan.Projects.Select(p => p.Id == target.Id ? p with { Requested=wish } : p).ToArray() };
                var ops = changes.Select(c => c is Insert ins && ins.Project.Id == target.Id
                    ? ins with { Project=ins.Project with { Requested=wish } } : c).ToArray();
                fields.IsEnabled = false;
                run.Visibility = Visibility.Collapsed;
                cancel.Visibility = Visibility.Visible;
                status.Foreground = ColorOf(Teal);
                status.Text = "過去案件ごとに勤務枠と先行関係を再計算しています…";
                var r = await Task.Run(() => DeliveryRisk.Calculate(input,target.Id,first,ops,wish,
                    ids.Length == 0 ? null : ids,cts.Token),cts.Token);
                bool Current() => page == 15 && ReferenceEquals(normal,Data.Normal) && Hold() == null;
                if (cts.IsCancellationRequested || search != cts || !Current()) throw new OperationCanceledException();
                status.Text = "";
                DrawRisk(shown,r,mode,Current,source == null ?
                    () => OpenRanking(null,target.Id,first,wish,string.Join(",",ids)) : null);
            }
            catch (OperationCanceledException) { status.Text = "計算を中止しました。"; }
            catch (Exception ex) { status.Text = ex.Message; status.Foreground = ColorOf(Coral); }
            finally
            {
                if (search == cts) search = null;
                run.Visibility = Visibility.Visible;
                cancel.Visibility = Visibility.Collapsed;
                fields.IsEnabled = true;
            }
        }
        run.Click += (_,_) => SearchTask = Calculate();
        SearchTask = Calculate();
        return screen;
    }

    private void DrawRisk(StackPanel panel,RiskResult r,string mode,Func<bool> current,Action? rank = null)
    {
        static string D(DateOnly? d) => d?.ToString("yyyy/MM/dd",CultureInfo.InvariantCulture) ?? "—";
        static string P(decimal? p) => p == null ? "—" : $"{p:0.#}%";
        var feedback = Txt("",12,Muted,true,true);
        void Execute(Action action)
        {
            try
            {
                if (!current()) throw new InvalidOperationException("条件が変わりました。再計算してください。");
                action();
                feedback.Foreground = ColorOf(Teal);
            }
            catch (Exception ex) { feedback.Text = ex.Message; feedback.Foreground = ColorOf(Coral); }
        }
        void Export()
        {
            var dialog = new SaveFileDialog { FileName = "納期リスク.csv",Filter="CSV (*.csv)|*.csv",DefaultExt=".csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            Execute(() => { WriteCsv(dialog.FileName,RiskStudy.Export(r,Names,mode)); feedback.Text = "再現結果と根拠を保存しました。"; });
        }
        string certainty = r.Confidence;
        var label = Id(Chip($"信頼度　{certainty}",certainty is "低" or "保留" ? Ochre : Teal,
            certainty is "低" or "保留" ? Sand : Wash),"riskConfidence");
        var title = Flow(Txt("完了日の見通し",17,Ink,true),Pad(label,l:12,r:12),
            Id(Txt($"比較 {r.Samples}案件　除外 {r.Excluded}案件",13,Muted),"riskCount"));
        var actions = Flow(Id(Btn("根拠 CSV",Export,false,"download"),"riskCsv"));
        if (rank != null) actions.Children.Add(Pad(Id(Btn("再計画案を選定",rank,false,"compare"),"rankFromRisk"),l:8));
        var head = Col(Row("* auto",title,actions),feedback);
        if (r.Conditional) head.Children.Add(Pad(Message("この案は追加勤務の承認が必要です。未承認のまま納期を確約しないでください。",true),t:8));
        if (r.Hold != null)
        {
            head.Children.Add(Pad(Id(Message(r.Hold,true),"riskHold"),t:9));
            head.Children.Add(Pad(Txt($"基準完了 {D(r.Baseline)}　　必要な工程コード　" +
                string.Join("、",r.Factors.Select(f => f.Skill).Distinct()),14,Ink,true,true),t:13));
            head.Children.Add(Pad(Txt("完了日、担当者本人の作業時間と予定時間を確認し、同じ工程を含む過去案件を読み取り同期に追加してください。配置できない例はCSVで確認できます。",13,Muted,false,true),t:9));
            panel.Children.Add(Card(head,17,14));
            return;
        }

        static Border Metric(string key,string label,string value,string detail,string color,string bg) =>
            Box(Col(Txt(label,12,Muted,true,true),Pad(Id(Txt(value,20,color,true),key),t:5),
                Pad(Txt(detail,12,Muted,false,true),t:4)),bg,8,12,10);
        string Count(DateOnly? date,int? n) => date == null ? "日付未設定" : $"{date:M/d} 超過 {n} / {r.Samples}件";
        var tiles = Row("* * * * *",
            Pad(Metric("riskLate","合意納期の超過率",P(r.LatePercent),Count(r.Deadline,r.LateCases),
                r.LatePercent > 0 ? Coral : Ink,r.LatePercent > 0 ? Rose : CanvasColor),r:7),
            Pad(Metric("riskRequestLate","希望日の超過率",P(r.RequestLatePercent),Count(r.Requested,r.RequestLateCases),
                r.RequestLatePercent > 0 ? Ochre : Ink,r.RequestLatePercent > 0 ? Sand : CanvasColor),r:7),
            Pad(Metric("riskMedian","中央値  P50",D(r.P50),$"基準完了 {r.Baseline:M/d}",Ink,CanvasColor),r:7),
            Pad(Metric("riskAnswer","回答候補  P80",D(r.P80),$"基準比 {r.BufferDays:+0;-0;±0} 暦日",Teal,Wash),r:7),
            Metric("riskUpper","余裕をみた日  P90",D(r.P90),"9割の例が完了",Ink,CanvasColor));
        head.Children.Add(Pad(tiles,t:11));
        string match = $"各工程の本人実績は最少 {r.Factors.Min(f => f.Personal)} / {r.Samples}案件。";
        head.Children.Add(Pad(Txt(match+"信頼度は履歴の量・本人との一致・ばらつきなどの目安です。各日付は納期を保証しません。",
            12,Muted,false,true),t:10));
        panel.Children.Add(Pad(Card(head,16,13),b:12));

        var chart = Col(Pad(Row("* auto",Txt("完了日の分布",16,Ink,true),
            Flow(Legend(Teal,"納期内"),Legend(Coral,"納期超過"),Legend(Blue,"納期未定"))),16,10,16,10));
        const string columns = "124 * 78 95 95";
        chart.Children.Add(Heading(columns,"完了日","その日に完了する割合","件数","当日","累積完了"));
        int cumulative = 0;
        foreach (var group in r.Cases.GroupBy(c => c.Finish!.Value).OrderBy(g => g.Key))
        {
            int count = group.Count();
            cumulative += count;
            string color = r.Deadline == null ? Blue : group.Key > r.Deadline ? Coral : Teal;
            var bar = new Grid();
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(count,GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(r.Samples-count,GridUnitType.Star) });
            bar.Children.Add(Box(null,color,4));
            var track = Box(bar,"#EAF0F4",4); track.Height=10;
            chart.Children.Add(Strip(Row(columns,Txt(D(group.Key),13,Ink,true),
                Pad(track,r:18),Txt($"{count}件",13),Txt(P(100m*count/r.Samples),13,color,true),
                Txt(P(100m*cumulative/r.Samples),13,Ink,true)),White,7));
        }
        chart.Children.Add(Pad(Txt($"P80 は過去の例の8割以上が完了する最初の日です。他案件の完了が基準より後退した例は {r.Cases.Count(c => c.OtherDelayed>0)}件です。",
            12,Muted,false,true),16,7,16,10));
        panel.Children.Add(Pad(Card(chart,0,0),b:12));

        var factors = Col(Pad(Txt("工程ごとの見積差",16,Ink,true),16,11,16,10));
        const string cols = "1.4* 1.4* 1* 1.1* 1* 1*";
        factors.Children.Add(Heading(cols,"工程コード","担当者","残工数","本人の案件数","倍率 P50","倍率 P80"));
        foreach (var f in r.Factors)
        {
            var line = Strip(Row(cols,Txt($"{f.Skill}　#{f.WorkId}",13,Ink,true,true),
                Txt(Names.Worker(f.WorkerId),13,Ink,false,true),Txt(H(f.Remaining),13),
                Txt($"{f.Personal} / {r.Samples}",13,f.Personal < r.Samples ? Ochre : Ink),
                Txt($"× {f.MedianRatio:0.##}",13),Txt($"× {f.UpperRatio:0.##}",13,Ink,true)),White,7);
            factors.Children.Add(line);
        }
        factors.Children.Add(Pad(Txt("倍率は実績人時 ÷ 補正済み予定人時。本人の記録がない場合は同じ工程の他担当者を参照します。対象の残工数だけを変動させ、他案件と一緒に配置します。",
            12,Muted,false,true),16,6,16,10));
        panel.Children.Add(Pad(Card(factors,0,0),b:12));
        var reply = RiskStudy.Reply(r,Names,mode);
        var copy = Id(Btn("回答案をコピー",() => Execute(() =>
        {
            Clipboard.SetText(reply);
            feedback.Text = "社内向けの回答案をコピーしました。";
        })),"riskCopy");
        panel.Children.Add(Card(Col(Row("* auto",Txt("社内向け回答案",16,Ink,true),copy),
            Pad(Id(Txt(reply,13,Ink,false,true),"riskReply"),t:9)),16,12));
    }
}
