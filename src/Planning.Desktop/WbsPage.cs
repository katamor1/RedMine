using System.Globalization;
using System.Windows.Automation;
using Microsoft.Win32;
using Planning.Redmine;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private WbsDraft? wbsDraft;
    private WbsResult? wbsPreview;
    private Result? wbsSource;
    private WbsReceipt? wbsReceipt;
    private bool wbsConfirm;
    private const string WbsFilter = "工程テンプレート (*.wbs.json)|*.wbs.json";

    private void ResetWbs()
    {
        intakeOpen = loadFirst = false;
        previousDraft = null;
        projectReceipt = null;
        calibrationOpen = false;
        calibrationSince = calibrationProjects = "";
        wbsDraft = null;
        wbsReceipt = null;
        wbsSource = null;
        wbsPreview = null;
        wbsConfirm = false;
    }

    private StackPanel WbsPage()
    {
        if (writing)
            return Col(TitleLine("Redmineでチケットと先行関係を作成しています。"),
                Card(Col(Txt("作成前後のデータを照合中です。",15,Ink,true),
                    Pad(new ProgressBar { IsIndeterminate = true,Height = 5 },t: 12,b: 14),
                    Row("* auto",Txt("中止すると作成済みのチケットと関連は残ります。",13,Muted,false,true),
                        Btn("中止",() => pending?.Cancel())))));
        if (wbsReceipt != null) return WbsFinished(wbsReceipt);
        if (Data.Stale) return MissingData("最新の状態を再同期してからWBSを作成してください。");
        if (!ReferenceEquals(wbsSource,Data.Normal))
        {
            wbsSource = Data.Normal;
            wbsPreview = null;
            wbsConfirm = false;
        }
        var draft = wbsDraft ??= WbsDraft.Create(Data);
        if (calibrationOpen) return CalibrationPage(draft);
        if (wbsPreview != null) return WbsReview(wbsPreview);
        var plan = WbsDraft.Input(Data);
        var targetList = plan.Projects;
        var screen = Col(TitleLine("標準見積と担当者の勤務枠から、既存案件を含めて日程を組みます。",
            Flow(Id(Btn("実績から補正",() => { CancelSearch(); calibrationOpen=true; Refresh(true); },false,"bars"),"openCalibration"),
                Pad(Btn("能力・勤務設定",() => Go(8),false,"people"),l: 8))));
        var form = Col();
        var message = Id(Txt("",13,Coral,true,true),"wbsMessage");
        var total = Id(Txt("",13,Teal,true,true),"wbsTotal");
        var due = Txt("",13,Muted,false,true);
        var percent = Id(Txt("",13,Teal,true),"wbsPercent");
        void Totals()
        {
            message.Text = "";
            try { total.Text = $"標準 {draft.Hours():0.##} 人時"; }
            catch (ArgumentException) { total.Text = "標準見積を確認"; }
            var ok = true;
            decimal sum = 0;
            foreach (var r in draft.Rows)
                if (decimal.TryParse(r.Percent.Trim(),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var n)
                    && n is > 0 and <= 100) sum += n;
                else ok = false;
            percent.Text = ok ? $"配分 {sum:0.####}%" : "配分を確認";
            percent.Foreground = ColorOf(ok && sum == 100 ? Teal : Coral);
        }
        TextBox Field(string id,string text,Action<string> set,double width = double.NaN)
        {
            var editor = Id(Input(text,width),id);
            editor.TextChanged += (_,_) => { set(editor.Text); Totals(); };
            return editor;
        }
        static StackPanel Labeled(string name,FrameworkElement item) => Col(Txt(name,12,Muted,true),Pad(item,t: 6));
        void SetDeadline()
        {
            var date = targetList.Single(p => p.Id == draft.ProjectId).Deadline;
            due.Text = date == null ? "合意納期 未設定" : $"合意納期 {date:yyyy-MM-dd}";
        }
        var project = Id(Choice(targetList.Select(p => p.Id == Names.Project(p.Id) ? p.Id : $"{p.Id}　{Names.Project(p.Id)}"),
            Array.FindIndex(targetList,p => p.Id == draft.ProjectId),
            i => { draft.ProjectId = targetList[i].Id; SetDeadline(); Totals(); }),"wbsProject");
        var title = Field("wbsSubject",draft.Subject,s => draft.Subject=s);
        var start = Field("wbsStart",draft.Start,s => draft.Start=s);
        var amount = Field("wbsAmount",draft.Amount,s => draft.Amount=s,86);
        var month = Field("wbsMonthHours",draft.MonthHours,s => draft.MonthHours=s,74);
        month.IsEnabled = draft.Months;
        var units = Id(Choice(["人時","人月"],draft.Months ? 1 : 0,i =>
            { month.IsEnabled = draft.Months = i==1; Totals(); }),"wbsUnit");
        units.Width=80;
        if (!draft.Intake) SetDeadline();
        var inputs = Col(Row("1.2* 1.3* 120",Pad(Labeled("対象プロジェクト",project),r: 15),
            Pad(Labeled("親チケットの件名",title),r: 15),Labeled("着手可能日",start)),
            Pad(Row("205 127 *",Labeled("標準見積",Flow(amount,Pad(units,l: 7))),Labeled("人時 / 人月",month),
                Col(total,Pad(due,t: 6))),t: 12));
        if (draft.Intake)
        {
            form.Children.Add(Pad(Card(Col(IntakeFields(draft,false),
                Pad(Row("* auto",Txt("横断ガントに戻ると、下の工程設定を使って仮配置できます。",12,Muted,false,true),
                    Id(Btn("ガントへ戻る",() => Go(10),false,"bars"),"intakeBack")),t:10)),16,13),b:12));
        }
        else form.Children.Add(Pad(Card(inputs,17,14),b: 12));

        void Template(bool save)
        {
            try
            {
                if (save)
                {
                    var dialog = new SaveFileDialog { Filter=WbsFilter,FileName="工程配分.wbs.json",DefaultExt=".wbs.json" };
                    if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                    draft.SaveTemplate(dialog.FileName);
                    Tell("工程テンプレートを保存しました。担当者・係数・案件名・標準見積は含みません。");
                }
                else
                {
                    var dialog = new OpenFileDialog { Filter=WbsFilter,Title="工程の配分と先行関係を読み込む" };
                    if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                    draft.LoadTemplate(dialog.FileName);
                    if (draft.Rows.Count != 1) draft.Single=false;
                    Tell("工程を読み込みました。担当は自動です。工程コードとトラッカーIDを確認してください。");
                }
            }
            catch (Exception ex) { Tell("工程テンプレートを処理できません。 " + ex.Message,true); }
        }
        var grid = Col(Pad(Row("* auto",Flow(Txt("工程の配分",16,Ink,true),Pad(percent,l: 14)),
            Flow(Btn("テンプレート読込",() => Template(false),false,"open"),
                Pad(Btn("保存",() => Template(true),false,"save"),l: 7))),16,10,16,10));
        var members = plan.Workers.OrderBy(w => w.Id).ToArray();
        string[] people = ["自動",..members.Select(w => $"#{w.Id}　{Names.Worker(w.Id)}")];
        const string widths = "34 1.65* .85* 1.32* .85* 1.8* .88* .9*";
        grid.Children.Add(Heading(widths,"No.","工程名","配分 %","工程コード","種別ID","担当者","係数","先行"));
        int no = 0;
        foreach (var row in draft.Rows)
        {
            int n = ++no;
            var name = Field("wbsName"+n,row.Name,s => row.Name=s);
            var ratio = Field("wbsRatio"+n,row.Percent,s => row.Percent=s);
            var skill = Field("wbsSkill"+n,draft.TrackerSkill ? row.Tracker : row.Skill,s => row.Skill=s);
            var tracker = Field("wbsTracker"+n,row.Tracker,s =>
            {
                row.Tracker = s;
                if (draft.TrackerSkill) skill.Text = s;
            });
            tracker.ToolTip = "RedmineのトラッカーID。親には第1工程と同じIDを使います。";
            skill.IsEnabled = !draft.TrackerSkill;
            var factor = Field("wbsFactor"+n,row.Factor,s => row.Factor=s);
            factor.ToolTip = "手動指定時に入力。空欄は能力・勤務設定に登録した係数を使用。";
            factor.IsEnabled = row.Worker.HasValue;
            int owner = row.Worker == null ? 0 : Array.FindIndex(members,w => w.Id == row.Worker) + 1;
            var person = Id(Choice(people,owner,i =>
            {
                row.Worker = i == 0 ? null : members[i-1].Id;
                factor.IsEnabled = i > 0;
                factor.Text = "";
                Totals();
            }),"wbsWorker"+n);
            var previous = Field("wbsPrevious"+n,row.Previous,s => row.Previous=s);
            previous.ToolTip = "先行する工程番号。複数はカンマ区切り、空欄なら依存なし。";
            foreach (var (field,label) in new (FrameworkElement,string)[] { (name,"工程名"),(ratio,"配分率"),
                (skill,"工程コード"),(tracker,"トラッカーID"),(person,"担当者"),(factor,"係数"),(previous,"先行番号") })
                AutomationProperties.SetName(field,$"工程 {n} {label}");
            grid.Children.Add(Rule());
            grid.Children.Add(Strip(Row(widths,Txt(n.ToString(),13,Muted,true),Pad(name,r: 6),Pad(ratio,r: 6),
                Pad(skill,r: 6),Pad(tracker,r: 6),Pad(person,r: 6),Pad(factor,r: 6),previous),White,6));
        }
        var add = Id(Btn("工程を追加",() =>
        {
            draft.Single=false;
            draft.Rows.Add(new WbsDraft.Row { Previous=draft.Rows.Count.ToString(),Tracker=draft.Rows[^1].Tracker });
            Refresh();
        },false,"plus"),"wbsAdd");
        var remove = Id(ActionText("末尾を削除",() => { draft.Rows.RemoveAt(draft.Rows.Count-1); Refresh(); }),"wbsRemove");
        add.IsEnabled = no < 30;
        remove.IsEnabled = no > 1;
        grid.Children.Add(Rule());
        grid.Children.Add(Pad(Row("* auto",Txt("先行は前の行の番号です。複数はカンマ区切り、並行して進められる工程は空欄にします。",12,Muted,false,true),
            Flow(add,Pad(remove,l: 9))),16,9,16,9));
        form.Children.Add(Pad(Card(grid,0,0),b: 10));
        string fields = draft.TrackerSkill ? "工程コードは種別ID（トラッカーID）を使用します。"
            : "種別IDはRedmineのトラッカーIDです。";
        form.Children.Add(Txt(fields + " 自動配員には担当可能な工程と係数が必要です。手動で係数を入力すると、その工程に限り担当可能として扱います。",12,Muted,false,true));
        if (!IsRemote) form.Children.Add(Pad(Message("サンプルの試算です。既存案件と一緒に計算します。送信はできません。"),t: 8));
        else if (Data.Remote!.Warnings.Any(d => d.Code == "NoTasks"))
            form.Children.Add(Pad(Message("チケットのない案件を選ぶ場合は、閲覧権限があり実際に空であることを確認してください。",true),t: 8));
        screen.Children.Add(form);
        var generate = Id(Btn("WBSを生成",() => { },true,"bars"),"generateWbs");
        var cancel = Btn("中止",CancelSearch);
        cancel.Visibility = Visibility.Collapsed;
        screen.Children.Add(Pad(Row("* auto",Pad(message,r: 12),Flow(generate,cancel)),t: 12));
        Totals();
        async Task Calculate()
        {
            CancelSearch();
            using var cts = new CancellationTokenSource();
            search = cts;
            var source = Data.Normal;
            try
            {
                if (WbsOutput.Hold(Data,draft.ProjectId) is { } hold) throw new InvalidOperationException(hold);
                var request = draft.Read();
                form.IsEnabled = false;
                generate.Visibility = Visibility.Collapsed;
                cancel.Visibility = Visibility.Visible;
                message.Foreground = ColorOf(Teal);
                message.Text = "各工程の担当と先行関係を確認し、勤務枠に配置しています…";
                var input = draft.TargetPlan(Data);
                var built = await Task.Run(() => Wbs.Generate(input,request,cts.Token),cts.Token);
                if (search != cts || cts.IsCancellationRequested) throw new OperationCanceledException();
                if (Data.Normal != source || WbsOutput.Hold(Data,draft.ProjectId) != null)
                    throw new InvalidOperationException("条件が変わりました。生成し直してください。");
                wbsPreview = built;
                wbsConfirm = false;
                Refresh(true);
            }
            catch (OperationCanceledException) { message.Text = "WBSの生成を中止しました。"; }
            catch (Exception ex) { message.Foreground = ColorOf(Coral); message.Text = ex.Message; }
            finally
            {
                if (search == cts) search = null;
                form.IsEnabled = true;
                generate.Visibility = Visibility.Visible;
                cancel.Visibility = Visibility.Collapsed;
            }
        }
        generate.Click += (_,_) => SearchTask = Calculate();
        return screen;
    }
}
