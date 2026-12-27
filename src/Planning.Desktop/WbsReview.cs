using System.IO;
using System.Windows.Automation;
using Microsoft.Win32;
using Planning.Redmine;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private ProjectReceipt? projectReceipt;
    private bool CurrentWbs(WbsResult result) => wbsPreview == result && ReferenceEquals(wbsSource,Data.Normal)
        && WbsOutput.Hold(Data,result.Request.ProjectId) == null && pending == null;

    private StackPanel WbsReview(WbsResult result)
    {
        var request = result.Request;
        var rows = result.Lines;
        var plan = result.ScheduledPlan!;
        var target = plan.Projects.Single(p => p.Id == request.ProjectId);
        var name = request.NewProjectName ?? Names.Project(target.Id);
        var before = result.Before;
        var after = result.After;
        int relations = rows.Sum(l => l.Phase.Predecessors.Length);
        string ticketCount = request.Single ? "単票 1件" : $"親 1件　子 {rows.Length}件　先行関係 {relations}件";
        DateOnly first = rows.Min(l => l.Start), last = rows.Max(l => l.Due);
        int span = last.DayNumber-first.DayNumber+1;
        void Edit() { wbsPreview = null; wbsConfirm = false; Refresh(true); }
        void Export()
        {
            var dialog = new SaveFileDialog { FileName="WBS.csv",DefaultExt=".csv",Filter="CSV (*.csv)|*.csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                if (!CurrentWbs(result)) throw new InvalidOperationException("一覧を生成し直してください。");
                WriteCsv(dialog.FileName,WbsOutput.Csv(result,Names));
                Tell("親と工程別のチケット案をCSVに保存しました。");
            }
            catch (Exception ex) { Tell("出力できません。 " + ex.Message,true); }
        }
        var tools = Flow(Id(Btn("入力に戻る",Edit),"editWbs"),
            Pad(Id(Btn("WBS CSV",Export,false,"download"),"wbsCsv"),l: 8));
        if (!wbsConfirm)
            tools.Children.Add(Pad(Id(Btn("横断ガント",() => ShowInPortfolio(result),false,"bars"),"wbsPortfolio"),l:8));
        if (!wbsConfirm && result.ScheduledPlan is { } staged)
            tools.Children.Add(Pad(Id(Btn("納期リスク",() =>
            {
                if (CurrentWbs(result)) InspectRisk(staged,target.Id,"WBS追加後",[],target.Requested,14);
            },false,"bars"),"wbsRisk"),l:8));
        var screen = Col(TitleLine(wbsConfirm ? "登録先とチケットの内容を最終確認してください。" : "生成したチケット案と、既存案件への影響を確認します。",tools));
        var summary = Col(Row("* auto",Txt(request.Subject,17,Ink,true,true),
            Chip((request.Urgent ? "割り込み　" : "")+ticketCount,Blue,Sky)),
            Pad(Txt($"対象　{name}　　{first:yyyy/MM/dd} ～ {last:yyyy/MM/dd}（{span}暦日）",13,Muted,false,true),t: 6));
        static UIElement Value(string title,string value,string color=Ink) => Col(Txt(title,12,Muted,true),Pad(Txt(value,18,color,true,true),t: 3));
        decimal total = rows.Sum(l => l.Planned);
        decimal delta = total-request.StandardHours;
        summary.Children.Add(Pad(Row("* * * *",Value("標準見積",H(request.StandardHours)),
            Id(Col(Value("補正後の予定",H(total),Teal)),"wbsPlanned"),
            Value("標準との差",(delta > 0 ? "+" : "")+H(delta),delta>0 ? Ochre : Ink),
            Value("新規工程の完了",last.ToString("yyyy/MM/dd"),last>target.Deadline ? Coral : Teal)),t: 13));
        screen.Children.Add(Pad(Card(summary,16,13),b: 11));

        var chart = Col(Pad(Row("* auto",Txt("工程別のチケット",16,Ink,true),
            Txt($"日程　{first:M/d} ～ {last:M/d}",12,Muted)),16,11,16,10));
        const string widths = "31 1.47* .74* 1.62* .81* .72* .83* .72* .72* 1.32*";
        chart.Children.Add(Heading(widths,"No.","工程","先行","担当者","標準","係数","予定","開始","期日","日程"));
        foreach (var r in rows)
        {
            var bar = new Grid { Height=9, Background=ColorOf("#ECF1F5") };
            int gap = r.Start.DayNumber-first.DayNumber;
            int days = r.Due.DayNumber-r.Start.DayNumber+1;
            foreach (var count in new[] {gap,days,span-gap-days})
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(count,GridUnitType.Star) });
            Put(bar,Box(null,r.Phase.WorkerId == null ? Teal : Blue,3),1);
            var title = request.Single ? request.Subject : WbsOutput.ChildSubject(request.Subject,r.Number,r.Phase.Name);
            string person = Names.Worker(r.WorkerId);
            var row = Strip(Row(widths, Txt($"{r.Number}",13,Muted,true),
                Col(Txt(r.Phase.Name,13,Ink,true,true),Txt($"{r.Phase.Percent:0.##}%",12,Muted)),
                Txt(r.Phase.Predecessors.Length == 0 ? "—" : string.Join(",",r.Phase.Predecessors),12,Muted,false,true),
                Col(Txt(person,13,Ink,true,true),Txt($"#{r.WorkerId}　{(r.Phase.WorkerId == null ? "自動" : "指定")}",12,Muted)),
                Txt(H(r.Standard),13),Txt($"{r.Factor:0.####}",13,Muted),Txt(H(r.Planned),13,Teal,true),
                Txt(DateText(r.Start),13),Txt(DateText(r.Due),13),bar),White,7);
            row.ToolTip = $"{title}　種別 #{r.Phase.TrackerId}　工程 {r.Phase.Skill}　{r.Start:yyyy-MM-dd} ～ {r.Due:yyyy-MM-dd}";
            chart.Children.Add(Rule());
            chart.Children.Add(Id(row,"wbsLine"+r.Number));
        }
        chart.Children.Add(Rule());
        chart.Children.Add(Pad(Txt("予定時間は標準人時 × 係数を15分単位で切り上げ。" +
            (request.Single ? "親チケットは作成しません。" : "親に工数は登録しません。") +
            "日程の帯は開始から期日までの暦日です。",12,Muted,false,true),16,9,16,9));
        screen.Children.Add(Pad(Card(chart,0,0),b: 10));
        var impact = Col(Pad(Txt("案件別の完了見込み",15,Ink,true),16,10,16,10));
        const string cols = "2.2* * * * 1.2*";
        impact.Children.Add(Heading(cols,"案件","追加前","追加後","合意納期","判定"));
        var changed = plan.Projects.Where(p => p.Id == target.Id || before.Projects[p.Id].Finish != after.Projects[p.Id].Finish ||
            after.Projects[p.Id].Finish > p.Deadline).OrderByDescending(p => p.Id == target.Id).ToArray();
        foreach (var p in changed)
        {
            var current = after.Projects[p.Id];
            impact.Children.Add(Rule());
            impact.Children.Add(Strip(Row(cols,Txt(p.Id == target.Id ? name : Names.Project(p.Id),13,Ink,true,true),
                Txt(DateText(before.Projects[p.Id].Finish),13,Muted),Txt(DateText(current.Finish),13,current.Finish > p.Deadline ? Coral : Teal,true),
                Txt(DateText(p.Deadline),13),Status(p,current)),White,6));
        }
        int moved = before.Works.Values.Count(w => after.Works[w.Work.Id].Finish != w.Finish || after.Works[w.Work.Id].Start != w.Start);
        impact.Children.Add(Pad(Txt($"対象・完了日が動く案件・超過案件を表示。既存工程の予測変更 {moved}件。既存チケットの登録値は変更しません。",12,
            moved > 0 ? Ochre : Muted,false,true),16,9,16,9));
        screen.Children.Add(Pad(Card(impact,0,0),b: 12));
        if (!IsRemote)
        {
            screen.Children.Add(Message("サンプルのため、CSV出力まで確認できます。実際の登録にはRedmineを同期してください。"));
            return screen;
        }

        var remote = Data.Remote!;
        if (request.Urgent && remote.UrgentPriorityId == null)
        {
            screen.Children.Add(Id(Message("割り込みの登録には「Redmine 連携」で緊急の優先度IDを指定して再同期してください。",true),"urgentBlocked"));
            return screen;
        }
        var batch = WbsOutput.Batch(result,remote.StandardFieldId,remote.SkillFieldId,remote.UrgentPriorityId);
        var destination = request.NewProjectName == null ? $"#{batch.ProjectId}　{name}" :
            $"新規・非公開　{name}（{wbsDraft!.ProjectSpec.Identifier}）";
        var subjects = batch.Issues.Select(i => i.Subject).Append(batch.Subject).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (remote.Data.Issues.Any(i => i.ProjectId == batch.ProjectId && subjects.Contains(i.Subject.Trim())))
        {
            screen.Children.Add(Id(Message("作成先に同じ件名のチケットがあります。登録済みの内容を確認してください。",true),"wbsDuplicate"));
            return screen;
        }
        if (!wbsConfirm)
        {
            screen.Children.Add(Row("* auto",Txt($"作成先　{destination}",14,Ink,true,true),
                Id(Btn("登録内容を確認",() => { wbsConfirm=true; Refresh(true); body.ScrollToEnd(); },true,"check"),"reviewWbs")));
            return screen;
        }
        var confirmation = WbsConfirmation(result,batch,destination,ticketCount);
        screen.Children.Add(confirmation);
        return screen;
    }

    private Border WbsConfirmation(WbsResult result,WbsBatch batch,string destination,string count)
    {
        var project = result.Request.NewProjectName == null ? null : wbsDraft!.ProjectSpec;
        var key = Id(new PasswordBox { Height=34,Padding=new(8,4,8,4),VerticalContentAlignment=VerticalAlignment.Center },"wbsKey");
        AutomationProperties.SetName(key,"チケット作成用APIキー");
        var apply = Id(Btn("Redmineに新規作成",() => { },true,"check"),"publishWbs");
        string action = project == null ? count : $"非公開プロジェクト1件と{count}";
        var consent = Id(new CheckBox { Content=Txt($"作成先・登録権限・担当・納期を確認しました。{action}を作成します。",
            13,Ink,true,true) },"wbsConsent");
        void Enable()
        {
            using var secret = key.SecurePassword;
            apply.IsEnabled = consent.IsChecked == true && secret.Length > 0 && CurrentWbs(result);
        }
        key.PasswordChanged += (_,_) => Enable();
        consent.Checked += (_,_) => Enable();
        consent.Unchecked += (_,_) => Enable();
        Enable();
        var options = Col(Row("* auto",Id(Txt($"登録先　{Data.Remote!.Server}　{destination}",14,Ink,true,true),"wbsDestination"),
            Btn("確認を戻す",() => { wbsConfirm=false; Refresh(); })));
        if (project != null)
        {
            string inheritance = project.ParentId is int parent ?
                $"親プロジェクト #{parent}「{Names.Project(parent.ToString())}」のメンバーを継承します。" :
                "独立した案件として作成します。担当者が割り当てられないときはプロジェクト作成後に停止する場合があります。";
            options.Children.Add(Pad(Message(inheritance+" 合意納期はReplanの同期設定に引き継ぎます。",true),t:8));
        }
        if (!batch.Single) options.Children.Add(Pad(Txt($"親の件名　{batch.Subject}　／　種別 #{batch.TrackerId}",13,Ink,true,true),t:9));
        if (batch.UrgentPriorityId is int priority)
            options.Children.Add(Pad(Txt($"割り込みとして作成　工程の優先度ID #{priority}",13,Ochre,true,true),t:8));
        foreach (var task in batch.Issues)
            options.Children.Add(Pad(Txt($"{task.Subject}　種別 #{task.TrackerId}　担当 #{task.WorkerId}　工程 {task.Skill}　{task.Start:yyyy-MM-dd} ～ {task.Due:yyyy-MM-dd}　{H(task.Planned)}",
                12,Muted,false,true),t: 4));
        string standard = batch.StandardFieldId is int s ? $"標準工数の保存先は項目 #{s}。" : "標準工数の保存先は未指定です。標準工数はCSVに残せます。";
        string skill = batch.SkillFieldId is int f ? $"工程の保存先は項目 #{f}。" : "工程はトラッカーIDで識別します。";
        options.Children.Add(Pad(Txt(standard + skill,12,Muted,false,true),t: 8));
        options.Children.Add(Pad(Message("通知や日程の自動調整が発生することがあります。途中で停止しても作成済みの内容は残ります。自動削除や一括復旧はできません。",true),t: 10,b: 12));
        options.Children.Add(consent);
        options.Children.Add(Pad(Row("auto * auto",Txt("作成用APIキー",13,Ink,true),Pad(key,l: 10,r: 10),apply),t: 10));
        apply.Click += (_,_) =>
        {
            if (!apply.IsEnabled || !wbsConfirm || !CurrentWbs(result) || writing || Data.Remote?.Scope == null) return;
            var password = key.Password;
            key.Clear();
            consent.IsChecked = false;
            WriteTask = PublishWbs(password,batch,project);
        };
        return Card(options,16,14);
    }

    private async Task PublishWbs(string key,WbsBatch batch,NewProject? project)
    {
        var remote = Data.Remote!;
        using var cancel = new CancellationTokenSource();
        pending = cancel;
        writing = true;
        wbsConfirm = false;
        banner = null;
        Refresh(true);
        try
        {
            var folder = JournalFolder;
            var destination = Path.Combine(folder,"Wbs");
            Directory.CreateDirectory(destination);
            using var gate = new FileStream(Path.Combine(folder,"active.lock"),FileMode.OpenOrCreate,
                FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
            if (project == null)
                wbsReceipt = await WbsPublisher.PublishAsync(new Uri(remote.Server),key,remote.Scope!,remote.Data,batch,cancel.Token,WriteTestHandler);
            else
            {
                projectReceipt = await ProjectPublisher.PublishAsync(new Uri(remote.Server),key,remote.Scope!,remote.Data,project,batch,cancel.Token,WriteTestHandler);
                var tickets = projectReceipt.Tickets;
                wbsReceipt = new(projectReceipt.Success,projectReceipt.Attempted,tickets?.ParentId,tickets?.IssueIds ?? [],
                    tickets?.Relations ?? 0,projectReceipt.Message);
                if (projectReceipt is { ProjectId: int id, Tickets: not null })
                {
                    var deadline = wbsPreview!.ScheduledPlan!.Projects.Single(p => p.Id==wbsPreview.Request.ProjectId).Deadline;
                    connection=connection.WithCreatedProject(remote.Server,id,deadline);
                }
            }
            if (wbsReceipt.Attempted)
                WbsOutput.SaveReceipt(Path.Combine(destination,$"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json"),
                    projectReceipt?.ProjectId ?? batch.ProjectId,wbsReceipt);
        }
        catch (Exception)
        {
            banner = wbsReceipt == null ? "登録処理を完了できませんでした。別の処理の実行状況とRedmineの登録状況を確認してください。" :
                "作成結果のファイルを保存できません。画面のIDを控えてください。";
            warning = true;
        }
        finally
        {
            pending = null;
            writing = false;
            Data.Invalidate();
            Refresh(true);
        }
    }

    private StackPanel WbsFinished(WbsReceipt receipt)
    {
        var screen = Col(TitleLine("作成結果を確認してから最新のデータを再同期してください。",Btn("同期設定",() => Go(6),true,"sync")));
        var list = Col(Id(Txt(receipt.Success ? "作成後の照合が完了しました" : "登録を停止しました",17,
            receipt.Success ? Teal : Coral,true,true),"wbsResult"),Pad(Txt(receipt.Message,13,Ink,false,true),t: 8));
        if (projectReceipt?.ProjectId is int projectId)
            list.Children.Add(Pad(Id(Txt($"新規プロジェクトID　#{projectId}　再同期の前に対象IDと合意納期を確認してください。",14,Ink,true,true),"createdProject"),t:10));
        if (wbsPreview?.Request.Single != true)
            list.Children.Add(Pad(Txt($"応答を確認した親ID　{receipt.ParentId?.ToString() ?? "—"}　　子 {receipt.IssueIds.Count}件　　先行関係 {receipt.Relations}件",14,Ink,true,true),t: 13));
        foreach (var row in receipt.IssueIds.OrderBy(pair => pair.Key))
            list.Children.Add(Pad(Txt($"{row.Key:00}　{wbsPreview!.Lines[row.Key-1].Phase.Name}　→　#{row.Value}",14),t: 6));
        if (receipt.Attempted)
            list.Children.Add(Pad(Txt(@"ローカルの作成記録　%LOCALAPPDATA%\Replan\History\接続先の照合値\Wbs",12,Muted,false,true),t: 14));
        screen.Children.Add(Card(list));
        return screen;
    }
}
