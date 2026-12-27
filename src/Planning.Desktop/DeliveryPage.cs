using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private Result? deliverySource;
    private Insert? deliveryInsert;
    private DeliveryStudy? deliveryStudy;
    private string? deliveryTarget;
    private string deliveryRequest = "";
    private int deliveryIndex;
    private readonly Dictionary<DeliveryOption, Scenario> deliveryScenarios = new(ReferenceEqualityComparer.Instance);

    private void ResetDelivery()
    {
        deliverySource = null;
        deliveryInsert = null;
        deliveryTarget = null;
        deliveryRequest = "";
        DiscardDelivery();
    }

    private void DiscardDelivery()
    {
        deliveryIndex = 0;
        deliveryStudy = null;
        deliveryScenarios.Clear();
    }

    private void OpenDelivery(Insert? insert)
    {
        ResetDelivery();
        deliverySource = Data.Normal;
        deliveryInsert = insert;
        Go(13);
    }

    private void DeliveryFromReport()
    {
        var inserts = Chosen.Changes.OfType<Insert>().ToArray();
        if (inserts.Length > 1)
        {
            Tell("納期の試算では割り込みを1件ずつ指定してください。",true);
            return;
        }
        ResetDelivery();
        deliverySource = Data.Normal;
        deliveryInsert = inserts.SingleOrDefault();
        if (Chosen.Changes.OfType<RequestDate>().LastOrDefault() is { } request)
        {
            deliveryTarget = request.ProjectId;
            deliveryRequest = request.Target.ToString("yyyy-MM-dd");
        }
        Go(13);
    }

    private StackPanel DeliveryPage()
    {
        var screen = Col(TitleLine("対象案件の完了を早められる条件と、他案件への影響を比較します。",
            Btn("能力・勤務設定", () => Go(8),false,"calendar")));
        var normal = Data.Normal;
        if (!ReferenceEquals(deliverySource,normal)) ResetDelivery();
        deliverySource = normal;
        if (Data.Hold != null || !normal.Feasible)
        {
            DiscardDelivery();
            screen.Children.Add(Id(Message("納期の試算を保留しています。同期状態と通常勤務の未解決の条件を確認してください。",true),"deliveryHold"));
            screen.Children.Add(Pad(Btn("設定・診断へ", () => Go(5)),t: 12));
            return screen;
        }
        var plan = InputPlan;
        var names = Names;
        var insert = deliveryInsert;
        var active = plan.Works.Where(w => w.Required && !w.Estimate.Completed).Select(w => w.ProjectId).ToHashSet();
        var projects = plan.Projects.Where(p => active.Contains(p.Id))
            .OrderByDescending(p => normal.Projects[p.Id].Finish > p.Deadline).ThenBy(p => p.Deadline).ToList();
        if (insert != null) projects.Add(insert.Project);
        if (projects.Count == 0)
        {
            screen.Children.Add(Message("未完了の必須工程がある案件はありません。"));
            return screen;
        }

        int index = projects.FindIndex(p => p.Id == deliveryTarget);
        if (index < 0)
        {
            index = 0;
            deliveryTarget = projects[0].Id;
            deliveryRequest = projects[0].Requested?.ToString("yyyy-MM-dd") ?? "";
        }
        var result = Col();
        var notice = Id(Txt("",13,Coral,true,true),"deliveryMessage");
        void SetNote(string text, bool error = true)
        {
            notice.Text = text;
            notice.Foreground = ColorOf(error ? Coral : Teal);
        }
        var requested = Id(Input(deliveryRequest,127),"deliveryRequested");
        var deadline = Txt("",14,Ink,true);
        void SetDeadline() => deadline.Text = projects[index].Deadline?.ToString("yyyy-MM-dd") ?? "未設定";
        SetDeadline();
        void Clear()
        {
            result.Children.Clear();
            DiscardDelivery();
            SetNote("");
        }
        requested.TextChanged += (_,_) => { deliveryRequest = requested.Text; Clear(); };
        var target = Id(Choice(projects.Select(p => insert?.Project.Id == p.Id ? p.Id : $"{p.Id}　{names.Project(p.Id)}"), index, i =>
        {
            index = i;
            deliveryTarget = projects[i].Id;
            requested.Text = projects[i].Requested?.ToString("yyyy-MM-dd") ?? "";
            SetDeadline();
            Clear();
        }),"deliveryProject");
        var run = Id(Btn("完了日を試算", () => { },true,"compare"),"runDelivery");
        var cancel = Id(Btn("中止", CancelSearch),"cancelDelivery");
        cancel.Visibility = Visibility.Collapsed;
        static StackPanel Field(string label, FrameworkElement value) =>
            Col(Txt(label,12,Muted),Pad(value,t: 6));
        var fields = Row("* 128 152",Pad(Field("対象案件",target),r: 20),Field("合意納期",deadline),
            Field("希望日（任意）",requested));
        var main = Col(Row("* auto",fields,Pad(Flow(run,cancel),t: 21)));
        var clearInsert = Id(ActionText("割り込みを外す",() => OpenDelivery(null)),"deliveryRemoveRush");
        if (insert != null)
        {
            main.Children.Add(Pad(Row("* auto", Txt($"割り込みを含む　{insert.Project.Id}　{H(insert.Task.Estimate.Planned)}　納期 {insert.Project.Deadline:yyyy-MM-dd}",
                13,Blue,true,true),clearInsert),t: 8));
        }
        main.Children.Add(Pad(Txt("希望日は yyyy-MM-dd。合意納期は維持します。通常勤務を起点に、未着手の代行や登録済みの追加勤務枠を検討します。",
            12,Muted,false,true), t: 10));
        main.Children.Add(notice);
        screen.Children.Add(Pad(Card(main,18,14),b: 12));
        screen.Children.Add(result);
        void Render()
        {
            result.Children.Clear();
            if (deliveryStudy is { } study) DrawDelivery(result,study,Render);
        }
        Render();
        async Task Calculate()
        {
            CancelSearch();
            Clear();
            using var cts = new CancellationTokenSource();
            search = cts;
            try
            {
                DateOnly? when = string.IsNullOrWhiteSpace(deliveryRequest) ? null : ConnectionSettings.ParseDate(deliveryRequest.Trim());
                if (when < DateOnly.FromDateTime(plan.Basis.AsOf.DateTime))
                    throw new ArgumentException("希望日は基準日以降を指定してください。");
                var id = projects[index].Id;
                fields.IsEnabled = clearInsert.IsEnabled = false;
                run.Visibility = Visibility.Collapsed;
                cancel.Visibility = Visibility.Visible;
                SetNote("担当者の勤務枠と先行関係から、全案件の完了日を計算しています…",false);
                var study = await Task.Run(() => DeliveryStudy.Calculate(plan,id,insert,when,names,cts.Token),cts.Token);
                if (cts.IsCancellationRequested || search != cts || !ReferenceEquals(normal,Data.Normal) || Data.Hold != null)
                {
                    SetNote("試算を中止しました。");
                    return;
                }
                deliveryStudy = study;
                // Selecting this row only changes the preview. A scenario is created on explicit request.
                deliveryIndex = Enumerable.Range(0,study.Rows.Length).OrderBy(i => study.Rows[i].OtherLate)
                    .ThenBy(i => study.Rows[i].Finish).ThenBy(i => study.Rows[i].Conditional)
                    .ThenBy(i => study.Rows[i].NeedsExtra).ThenBy(i => study.Rows[i].OtherDelayed)
                    .ThenBy(i => study.Rows[i].Reassignments).First();
                SetNote("");
                Render();
            }
            catch (OperationCanceledException) { SetNote("試算を中止しました。"); }
            catch (Exception ex) { Clear(); SetNote(ex.Message); }
            finally
            {
                if (search == cts) search = null;
                run.Visibility = Visibility.Visible;
                cancel.Visibility = Visibility.Collapsed;
                fields.IsEnabled = clearInsert.IsEnabled = true;
            }
        }
        run.Click += (_,_) => SearchTask = Calculate();
        return screen;
    }

    private void DrawDelivery(StackPanel panel, DeliveryStudy study, Action render)
    {
        static string Date(DateOnly? day) => day?.ToString("yyyy/MM/dd") ?? "—";
        static Border Summary(string label, DateOnly? date, string color, string bg) =>
            Box(Col(Txt(label,12,Muted,true,true),Pad(Txt(Date(date),21,color,true),t: 4)),bg,9,16,11);
        var waiting = study.Rows.Where(r => r.Conditional).Min(r => (DateOnly?)r.Finish);
        panel.Children.Add(Pad(Row("* * *",
            Pad(Summary(deliveryInsert == null ? "通常勤務" : "割り込み受入後・対策なし",study.Baseline,Ink,White),r: 8),
            Pad(Summary("勤務承認待ちを除く最短",study.WithoutPending,Teal,Wash),r: 8),
            Summary("勤務承認待ちの案の最短",waiting,Ochre,Sand)),b: 12));
        var picked = study.Rows[deliveryIndex];
        var feedback = Id(Txt("",13,Coral,true,true),"deliveryFeedback");
        void Execute(Action action)
        {
            try
            {
                if (Data.Hold != null || !ReferenceEquals(deliverySource,Data.Normal) || study != deliveryStudy ||
                    !ReferenceEquals(picked,study.Rows[deliveryIndex]) || search != null)
                    throw new InvalidOperationException("取得結果や試算条件が変わりました。再試算してください。");
                action();
            }
            catch (Exception ex) { feedback.Foreground = ColorOf(Coral); feedback.Text = ex.Message; }
        }
        void Export()
        {
            var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv",FileName = "納期試算.csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            Execute(() =>
            {
                WriteCsv(dialog.FileName,study.Csv());
                feedback.Foreground = ColorOf(Teal);
                feedback.Text = "全案と全案件の比較結果を保存しました。";
            });
        }
        var table = Col(Pad(Row("* auto",Col(Txt("条件別の完了見込み",16,Ink,true),
            Pad(Id(Txt(study.Scope,12,Muted,false,true),"deliveryScope"),t: 4)),
            Flow(Id(Btn("選択案のリスク",() => Execute(() =>
                InspectRisk(InputPlan,study.Target.Id,picked.Label,picked.Result.Changes,study.Requested,13)),
                false,"bars"),"deliveryRisk"),
                Pad(Id(Btn("比較 CSV",Export,false,"download"),"deliveryCsv"),l:8))),16,10,16,10));
        const string columns = "1.45* 1.05* 1.2* 1.05* 1.23* 1.05* 1.06*";
        table.Children.Add(Heading(columns,"対策","完了日","合意納期","希望日","残業 / 休日","追加勤務","他の超過"));
        for (int i = 0; i < study.Rows.Length; i++)
        {
            var entry = study.Rows[i];
            int n = i;
            bool selected = n == deliveryIndex;
            var shifts = entry.NeedsExtra ? $"{H(entry.Overtime)} / {H(entry.Holiday)}" : "—";
            string status = entry.DeadlineMet == null ? "未定" : entry.DeadlineMet == false ?
                $"{entry.Finish.DayNumber-study.Target.Deadline!.Value.DayNumber}日超過" : entry.Finish == study.Target.Deadline ? "当日" : "納期内";
            var line = Row(columns,Txt(entry.Label,13,Ink,selected,true),
                Txt(DateText(entry.Finish),14,entry.Finish == study.Earliest ? Teal : Ink,true),
                Txt(status,13,entry.DeadlineMet == false ? Coral : Ink,true,true),
                Txt(entry.RequestMet switch {true => "希望日内",false => "超過",_ => "—"},13,entry.RequestMet == false ? Ochre : Muted),
                Txt(shifts,13,Ink,false,true),
                Txt(entry.Approval,13,entry.Conditional ? Ochre : Muted,entry.Conditional,true),
                Txt($"{entry.OtherLate}件" + (entry.Unknown > 0 ? $"・未定{entry.Unknown}" : ""),13,entry.OtherLate > 0 ? Coral : Ink,true,true));
            var button = Id(Press(line,() => { deliveryIndex = n; render(); },selected ? Wash : White,null,18,10,0),"deliveryRow" + i);
            button.ToolTip = Recommendations.Title(entry.Result,Names.Worker,ProjectTitle);
            table.Children.Add(Rule());
            table.Children.Add(button);
        }
        panel.Children.Add(Pad(Card(table,0,0),b: 9));
        var missing = new[] { (DeliveryMode.Substitute,"代行"),(DeliveryMode.Overtime,"平日残業"),(DeliveryMode.Holiday,"休日出勤") }
            .Where(x => !study.Rows.Any(r => r.Mode == x.Item1)).Select(x => x.Item2).ToArray();
        if (missing.Length > 0)
            panel.Children.Add(Pad(Txt($"今回の探索で{string.Join("・",missing)}単独の短縮案はありません。技能・標準工数・追加勤務枠や上限を確認できます。",12,Muted,false,true),b: 9));
        void Use()
        {
            if (deliveryScenarios.TryGetValue(picked,out var saved) && Data.Scenarios.Contains(saved)) Data.Select(saved.Name);
            else
            {
                var changes = picked.Result.Changes.ToList();
                if (study.Requested is DateOnly requested && requested != study.Target.Requested)
                    changes.Add(new RequestDate(study.Target.Id,requested));
                if (changes.Count == 0) Data.Select(Data.Scenarios[0].Name);
                else
                {
                    var prefix = $"納期試算・{picked.Label}";
                    int suffix = 1;
                    while (Data.Scenarios.Any(s => s.Name == $"{prefix} {suffix}")) suffix++;
                    Data.AddRecommendation($"{prefix} {suffix}",changes.ToArray());
                    deliveryScenarios[picked] = Data.Selected;
                    dirty = true;
                }
            }
            Go(4);
        }
        var reply = study.Reply(picked);
        var copy = Id(Btn("回答案をコピー",() => Execute(() =>
        {
            Clipboard.SetText(reply);
            feedback.Text = "社内向けの回答案をコピーしました。";
            feedback.Foreground = ColorOf(Teal);
        }),false,"copy"),"deliveryCopy");
        var use = Id(Btn("選択案で出力へ",() => Execute(Use),true,"arrow"),"deliveryApply");
        use.ToolTip = "選んだ条件を比較案として再計算し、納期回答・出力を開きます。Redmineへの反映は行いません。";
        var bodyText = Id(Txt(reply,13,Ink,false,true),"deliveryReply");
        bodyText.LineHeight = 22;
        var answer = Col(Row("* auto",Flow(Txt("回答案",16,Ink,true),Pad(Chip("社内用"),l: 10)),Flow(copy,Pad(use,l: 8))),feedback);
        if (picked.Conditional || picked.OtherLate > 0 || picked.DeadlineMet == false)
        {
            var cautions = new List<string>();
            if (picked.Conditional) cautions.Add("追加勤務の承認が必要です。");
            if (picked.DeadlineMet == false) cautions.Add("対象の合意納期を超えます。");
            if (picked.OtherLate > 0) cautions.Add($"ほかに納期超過が{picked.OtherLate}件あります。");
            answer.Children.Add(Pad(Message(string.Join("　",cautions),true),t: 9));
        }
        answer.Children.Add(Pad(Box(bodyText,CanvasColor,7,14,10),t: 10));
        panel.Children.Add(Card(answer,16,13));
    }
}
