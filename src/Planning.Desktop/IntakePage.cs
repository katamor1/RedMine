using System.Globalization;
using System.Windows.Automation;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private bool intakeOpen, loadFirst;
    private WbsDraft? previousDraft;

    private StackPanel IntakeFields(WbsDraft draft,bool quick)
    {
        var projects=InputPlan.Projects;
        string DateLabel(DateOnly? date) => date?.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture) ?? "未設定";
        static StackPanel Field(string title,FrameworkElement input)
        {
            AutomationProperties.SetName(input,title);
            return Pad(Col(Txt(title,12,Muted,true),Pad(input,t:4)),r:9);
        }
        static TextBox Edit(string key,string value,Action<string> set)
        {
            var box=Id(Input(value,double.NaN),key);
            box.TextChanged+=(_,_) => set(box.Text);
            return box;
        }
        string[] options = ["＋ 新しいプロジェクト",..projects.Select(p => $"{p.Id}　{Names.Project(p.Id)}")];
        var target=Id(Choice(options,Array.FindIndex(projects,p => p.Id==draft.ProjectId)+1,i =>
        {
            draft.ProjectId=i==0 ? WbsDraft.LocalProject : projects[i-1].Id;
            Refresh();
        }),"intakeTarget");
        var type=Id(Choice(["通常","割り込み"],draft.Urgent ? 1 : 0,i => { draft.Urgent=i==1; Refresh(); }),"intakeKind");
        var single=Id(Choice(["親子チケット","単票"],draft.Single ? 1 : 0,i =>
        {
            draft.Single=i==1;
            Refresh();
        }),"intakeType");
        single.IsEnabled=draft.Rows.Count==1;
        single.ToolTip="工程が1件なら単票を選べます。工程数は「工程・担当を編集」で変更できます。";
        var title=Edit("intakeSubject",draft.Subject,s => draft.Subject=s);
        var result=Col(Row("1.1* 115 135 1.25*",Field("作成先",target),Field("優先区分",type),Field("作成単位",single),
            Field(draft.Single ? "チケットの件名" : "親チケットの件名",title)));
        if (draft.Creating && IsRemote)
        {
            var remote=Data.Remote!;
            var parents=remote.Data.Projects;
            var parent=Id(Choice(parents.Select(p => $"#{p.Id}　{p.Name}").Prepend("なし（独立）"),
                Array.FindIndex(parents,p => p.Id==draft.ParentId)+1,
                i => draft.ParentId=i==0 ? null : parents[i-1].Id),"intakeParent");
            result.Children.Add(Pad(Row("* *",Field("識別子（英小文字・数字・ハイフン・下線）",
                Edit("intakeIdentifier",draft.Identifier,s=>draft.Identifier=s)),Field("親プロジェクト（指定するとメンバーを継承）",parent)),t:8));
        }
        var amount=Edit("intakeHours",draft.Amount,s=>draft.Amount=s);
        var unit=Id(Choice(["人時","人月"],draft.Months ? 1 : 0,i => { draft.Months=i==1; Refresh(); }),"intakeUnit");
        var hours=Edit("intakeMonth",draft.MonthHours,s=>draft.MonthHours=s);
        hours.IsEnabled=draft.Months;
        var destination = projects.FirstOrDefault(p => p.Id==draft.ProjectId);
        result.Children.Add(Pad(Row("* 137 137 95 83 104",
            draft.Creating ? Field(IsRemote ? "新規プロジェクト名（非公開）" : "新規プロジェクト名",
                Edit("intakeProject",draft.ProjectName,s=>draft.ProjectName=s)) :
                Field("追加工程",Txt($"{draft.Rows.Count}工程　{(draft.Rows.Count==1 ? draft.Rows[0].Name : "先行関係を維持")}",14,Ink,true,true)),
            draft.Creating ? Field("合意納期（任意）",Edit("intakeDeadline",draft.Deadline,s=>draft.Deadline=s)) :
                Field("合意納期",Txt(DateLabel(destination?.Deadline),14,Ink,true)),
            Field("着手可能日",Edit("intakeStart",draft.Start,s=>draft.Start=s)),Field("標準見積",amount),
            Field("単位",unit),Field("人時／人月",hours)),t:8));
        if (quick && draft.Single)
        {
            var row=draft.Rows.Single();
            var workers=InputPlan.Workers.OrderBy(w=>w.Id).ToArray();
            var person=Id(Choice(workers.Select(w => $"#{w.Id}　{Names.Worker(w.Id)}").Prepend("自動"),
                Array.FindIndex(workers,w=>w.Id==row.Worker)+1,i =>
                {
                    row.Worker=i==0 ? null : workers[i-1].Id;
                    row.Factor="";
                    Refresh();
                }),"intakeWorker");
            var factor=Edit("intakeFactor",row.Factor,s=>row.Factor=s);
            factor.IsEnabled=row.Worker!=null;
            factor.ToolTip="空欄なら能力・勤務設定の係数を使います。";
            var code=Edit("intakeSkill",draft.TrackerSkill ? row.Tracker : row.Skill,s=>row.Skill=s);
            code.IsEnabled=!draft.TrackerSkill;
            var tracker=Edit("intakeTracker",row.Tracker,s=>{ row.Tracker=s; if (draft.TrackerSkill) code.Text=s; });
            result.Children.Add(Pad(Row("* * 105 1.3* 118",Field("工程名",Edit("intakePhase",row.Name,s=>row.Name=s)),
                Field("工程コード",code),Field("種別ID",tracker),Field("担当者",person),Field("係数（任意）",factor)),t:8));
        }
        return result;
    }

    private void CloseIntake()
    {
        CancelSearch();
        if (wbsDraft?.Intake == true)
        {
            wbsDraft = previousDraft;
            previousDraft = null;
            wbsPreview = null;
        }
        wbsConfirm = intakeOpen = loadFirst = false;
        portfolioWorker=null;
        portfolioProject=null;
        portfolioPage=0;
        Refresh(true);
    }

    private void ShowInPortfolio(WbsResult preview)
    {
        if (!CurrentWbs(preview)) return;
        intakeOpen = true;
        loadFirst = wbsConfirm = false;
        portfolioWorker = null;
        portfolioProject = null;
        portfolioPage = 0;
        portfolioOffset = preview.Lines.Min(l => l.Start).DayNumber -
            DateOnly.FromDateTime(InputPlan.Basis.AsOf.DateTime).DayNumber;
        Go(10);
    }

    private Border IntakePanel(DateOnly[] days, DateOnly basis, WbsResult? preview)
    {
        if (!intakeOpen)
        {
            void Start(bool urgent,bool existing)
            {
                var target = existing ? portfolioProject ?? InputPlan.Projects.FirstOrDefault()?.Id : null;
                if (target != null && !InputPlan.Projects.Any(p => p.Id == target)) target=null;
                previousDraft = wbsDraft;
                wbsDraft = WbsDraft.IntakeForm(Data,urgent,target,days[0] < basis ? basis : days[0],existing);
                wbsSource = Data.Normal;
                wbsPreview = null;
                wbsConfirm = calibrationOpen = false;
                intakeOpen = true;
                loadFirst = urgent;
                if (wbsDraft.Single && portfolioWorker is int worker) wbsDraft.Rows[0].Worker=worker;
                portfolioWorker = null;
                portfolioProject = null;
                portfolioPage = 0;
                Refresh(true);
            }
            var now=Chosen.Feasible ? Chosen : Data.Normal;
            var active = now.Works.Values.Where(w => !w.Work.Estimate.Completed).Select(w => w.Work.ProjectId).Distinct().ToArray();
            var deadlines=InputPlan.Projects.Concat(now.Changes.OfType<Insert>().Select(i => i.Project))
                .ToDictionary(p => p.Id,p=>p.Deadline);
            int late=active.Count(id => now.Projects[id].Finish > deadlines[id]);
            var summary = Col(Flow(Txt($"進行中 {active.Length}案件",15,Ink,true),
                Pad(Chip($"納期超過 {late}件",late>0 ? Coral : Teal,late>0 ? Rose : Wash),l:12)),
                Pad(Txt("追加の試算は通常勤務を基準にします。",12,Muted,false,true),t:4));
            return Card(Row("* auto",summary,Flow(
                Id(Btn("新規案件",() => Start(false,false),true,"plus"),"addProject"),
                Pad(Id(Btn("チケット追加",() => Start(false,true),false,"plus"),"addExisting"),l:8),
                Pad(Id(Btn("割り込み",() => Start(true,portfolioProject != null),false,"time"),"addInterrupt"),l:8))),16,12);
        }
        var draft=wbsDraft!;
        if (preview != null)
        {
            var req=preview.Request;
            var affected=InputPlan.Projects.Where(p => preview.Before.Projects[p.Id].Finish != null &&
                preview.After.Projects[p.Id].Finish > preview.Before.Projects[p.Id].Finish).ToArray();
            var worsened=affected.Where(p => preview.After.Projects[p.Id].Finish > p.Deadline).ToArray();
            var before=preview.Before;
            var after=preview.After;
            int changed=before.Works.Values.Count(w => after.Works[w.Work.Id].Start!=w.Start || after.Works[w.Work.Id].Finish!=w.Finish);
            var start=preview.Lines.Min(l => l.Start);
            var last=preview.Lines.Max(l => l.Due);
            var target=preview.ScheduledPlan!.Projects.Single(p => p.Id == req.ProjectId);
            var actions=Flow(Id(Btn("入力に戻る",() =>
            {
                wbsPreview=null;
                wbsConfirm=false;
                if (draft.Intake) Refresh(true);
                else { intakeOpen=false; Go(14); }
            }),"intakeEdit"),Pad(Id(Btn(IsRemote ? "チケット確認・登録" : "チケット・CSV",() => Go(14),IsRemote,"file"),"intakeReview"),l:7));
            var summary=Col(Row("* auto",Col(
                Flow(Pad(Chip(req.Urgent ? "割り込み" : "仮配置",req.Urgent ? Ochre : Blue,req.Urgent ? Sand : Sky),r:8),
                    Id(Txt($"{(req.Single ? "単票" : preview.Lines.Length+"工程")}　{H(preview.Lines.Sum(l => l.Planned))}　{start:M/d} ～ {last:M/d}",
                        15,Ink,true),"intakeSchedule")),
                Pad(Txt($"{req.NewProjectName ?? Names.Project(req.ProjectId)}　／　{req.Subject}",13,Ink,true,true),t:5)),
                actions));
            if (!IsRemote && draft.Intake)
            {
                void Commit()
                {
                    if (!CurrentWbs(preview)) return;
                    try
                    {
                        var plan=WbsDraft.LocalAddition(Data,preview);
                        Data.Revise(plan);
                        Data.Select(Data.Scenarios[0].Name);
                        dirty=true;
                        CloseIntake();
                        Tell("サンプル計画に追加しました。次の案件を続けて試算できます。Ctrl+S で保存できます。");
                    }
                    catch (Exception ex) { Tell(ex.Message,true); }
                }
                actions.Children.Add(Pad(Id(Btn("計画に追加",Commit,true,"plus"),"intakeCommit"),l:7));
            }
            var note=$"案件納期 {DateText(target.Deadline)}　案件完了 {DateText(after.Projects[req.ProjectId].Finish)}　" +
                $"既存工程の日程変更 {changed}件　完了後退 {affected.Length}案件　超過の発生・悪化 {worsened.Length}案件";
            summary.Children.Add(Pad(Id(Txt(note,13,worsened.Length>0 || after.Projects[req.ProjectId].Finish > target.Deadline ? Coral : Teal,true,true),"intakeImpact"),t:8));
            if (affected.Length>0)
                summary.Children.Add(Pad(Txt(string.Join("　／　",affected.Take(4).Select(p =>
                    $"{Names.Project(p.Id)} {DateText(before.Projects[p.Id].Finish)} → {DateText(after.Projects[p.Id].Finish)}"))+
                    (affected.Length>4 ? $"　ほか{affected.Length-4}案件" : ""),13,Ochre,false,true),t:5));
            return Card(summary,16,13);
        }
        var fields=IntakeFields(draft,true);
        var message=Id(Txt("",13,Coral,true,true),"intakeMessage");
        var run=Id(Btn("ガントに仮配置",() => { },true,"bars"),"intakePreview");
        var edit=Id(Btn("工程・担当を編集",() => Go(14)),"intakeDetail");
        var cancel=Btn("中止",CancelSearch);
        cancel.Visibility=Visibility.Collapsed;
        var hint = !IsRemote ? "サンプルへの追加と保存ができます。Redmineには送信しません。" :
            draft.Urgent && Data.Remote!.UrgentPriorityId == null ? "仮配置のみ。登録には緊急の優先度IDを設定して再同期してください。" :
            "仮配置は端末内で計算します。登録前に宛先と変更内容を確認できます。";
        var panel=Col(fields,Pad(Row("* auto",Col(Txt(hint,12,Muted,false,true),message),Flow(Pad(edit,r:8),run,cancel)),t:10));
        async Task Calculate()
        {
            CancelSearch();
            using var cts = new CancellationTokenSource();
            search=cts;
            var revision=Data.Normal;
            try
            {
                if (WbsOutput.Hold(Data,draft.ProjectId) is { } hold) throw new InvalidOperationException(hold);
                var plan=draft.TargetPlan(Data);
                var request=draft.Read();
                fields.IsEnabled=edit.IsEnabled=false;
                run.Visibility=Visibility.Collapsed;
                cancel.Visibility=Visibility.Visible;
                message.Foreground=ColorOf(Teal);
                message.Text="全案件の予定を再計算しています…";
                var result=await Task.Run(() => Wbs.Generate(plan,request,cts.Token),cts.Token);
                if (search!=cts || cts.IsCancellationRequested || page!=10 || !ReferenceEquals(wbsDraft,draft) ||
                    !ReferenceEquals(Data.Normal,revision) || WbsOutput.Hold(Data,draft.ProjectId)!=null)
                    throw new OperationCanceledException();
                wbsPreview=result;
                ShowInPortfolio(result);
            }
            catch (OperationCanceledException) { message.Text="仮配置を中止しました。"; }
            catch (Exception ex) { message.Text=ex.Message; message.Foreground=ColorOf(Coral); }
            finally
            {
                if (search==cts) search=null;
                fields.IsEnabled=edit.IsEnabled=true;
                run.Visibility=Visibility.Visible;
                cancel.Visibility=Visibility.Collapsed;
            }
        }
        run.Click+=(_,_) => SearchTask=Calculate();
        return Card(panel,16,12);
    }
}
