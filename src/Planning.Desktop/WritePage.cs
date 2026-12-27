using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows.Automation;
using Planning.Redmine;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private bool historyMode, writing;
    private string? historyPath;
    private sealed record History(string File, BatchReceipt Record);

    // Only the offline verification runner supplies an in-memory HTTP handler.
    internal Func<HttpMessageHandler>? WriteTestHandler { get; init; }
    internal string? WriteTestFolder { get; init; }
    internal Task WriteTask { get; private set; } = Task.CompletedTask;
    private string JournalFolder => Path.Combine(WriteTestFolder ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Replan", "History"),
        WriteBack.ServerId(new Uri(Data.Remote!.Server)));

    private StackPanel WritePage()
    {
        if (writing)
            return Col(TitleLine("選択した内容の照合と更新を行っています。"),
                Card(Col(Txt("処理中はこの画面を開いたままにしてください。", 16, Ink, true),
                    Pad(new ProgressBar { IsIndeterminate = true, Height = 5 }, t: 12, b: 16),
                    Row("* auto", Txt("中止しても反映済みの内容は残ります。処理後に履歴を確認できます。", 13, Muted, false, true),
                        Btn("中止", () => pending?.Cancel())))));
        var pagePanel = Col(TitleLine("項目を選び、更新前後の値を確認します。選択や確認だけで送信されることはありません。",
            Btn("変更案の比較", () => Go(3), false, "compare")));
        var actual = Data.Remote;
        var tabs = Flow(Id(Btn("変更を反映", () => { historyMode = false; Refresh(true); }, !historyMode), "writeTab"));
        if (actual != null)
            tabs.Children.Add(Pad(Id(Btn("履歴・復旧", () => { historyMode = true; Refresh(true); }, historyMode), "historyTab"), l: 8));
        pagePanel.Children.Add(Pad(Row("auto *", tabs, Pad(Txt(actual?.Server ?? "サンプル　送信なし", 13,
            actual == null ? Ochre : Muted, true, true), l: 16)), b: 14));
        var content = Col();
        pagePanel.Children.Add(content);
        if (actual != null && historyMode)
        {
            ShowHistory(content);
            return pagePanel;
        }
        content.Children.Add(Pad(Row("* auto", Txt("選択中の案", 14, Ink, true), ScenarioChoice()), b: 12));
        if (Data.Hold != null || !Chosen.Feasible || !Data.Normal.Feasible)
        {
            content.Children.Add(Message("同期結果と計算条件を確認してください。未解決の案は反映できません。", true));
            return pagePanel;
        }
        if (Chosen.Works.Values.Any(w => w.State == State.Conditional))
        {
            content.Children.Add(Message("追加勤務の承認が必要です。勤務条件を確認し、候補を計算し直してください。", true));
            return pagePanel;
        }
        TicketChange[] changes;
        try
        {
            if (actual == null)
            {
                // Example project identifiers are letters. Their rows never enter the HTTP path.
                changes = Data.Compare().Transfers.Select(t =>
                {
                    var state = new TicketState(t.WorkId, 1, 1, null, t.FromWorker, t.OldStart, t.OldDue, t.OldHours, InputPlan.Basis.AsOf);
                    return new TicketChange(state, state with { WorkerId = t.ToWorker, Start = t.Start,
                        Due = t.Due, Planned = t.Hours ?? t.OldHours });
                }).ToArray();
            }
            else changes = TransferSelection.Preview(InputPlan, Data.Normal, Chosen, actual.Data);
        }
        catch (InvalidOperationException ex) { content.Children.Add(Message(ex.Message, true)); return pagePanel; }
        if (changes.Length == 0)
        {
            content.Children.Add(Card(Col(Txt("反映する差分がありません", 17, Ink, true),
                Pad(Txt("担当者・開始日・期日・予定時間に変更のある案を選んでください。仮チケットは作成しません。", 13, Muted, false, true), t: 8, b: 12),
                Flow(CompareButton(), Pad(Btn("候補を計算する", () => Go(9)), l: 10)))));
            return pagePanel;
        }
        if (Chosen.Changes.OfType<Insert>().Any())
            content.Children.Add(Pad(Message("仮案件を含む試算です。仮チケットの作成は行いません。実在するチケットへの影響を確認してください。", true), b: 10));
        var pick = Col();
        var review = Col();
        content.Children.Add(pick);
        content.Children.Add(review);
        var counter = Id(Txt("", 13, Teal, true), "writeCount");
        var controls = new List<(int Id, int Field, CheckBox Box)>();
        var issueBoxes = new Dictionary<int,CheckBox>();
        var error = Id(Txt("", 13, Coral, false, true), "writeError");
        var next = Id(Btn("反映内容を確認", () => { }, true, "arrow"), "reviewWrite");
        var rows = Col();
        void Count()
        {
            var checkedItems = controls.Where(c => c.Box.IsChecked == true).ToArray();
            counter.Text = $"{checkedItems.Select(c => c.Id).Distinct().Count()} / {changes.Length} 件　{checkedItems.Length} 項目を選択";
            next.IsEnabled = checkedItems.Length > 0;
            error.Text = "";
            foreach (var (id, box) in issueBoxes)
            {
                var group = controls.Where(c => c.Id == id).ToArray();
                int count = group.Count(c => c.Box.IsChecked == true);
                box.IsChecked = count == 0 ? false : count == group.Length ? true : null;
            }
        }
        void Set(int? id, bool value)
        {
            foreach (var item in controls.Where(c => id == null || c.Id == id)) item.Box.IsChecked = value;
            Count();
        }
        rows.Children.Add(Pad(Row("* auto", counter, Flow(Id(ActionText("すべて選択", () => Set(null, true)), "writeAll"),
            Pad(ActionText("解除", () => Set(null, false)), l: 8))), 16, 10, 16, 10));
        const string widths = "42 1.1* 2* 40 2*";
        rows.Children.Add(Heading(widths, "", "反映項目", "現在の登録値", "", "変更後"));
        foreach (var change in changes)
        {
            int id = change.Before.Id;
            var issueBox = Id(new CheckBox { Content = $"#{id}　{Names.Work(id)}", FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center }, "issuePick" + id);
            issueBox.Click += (_, _) => Set(id, issueBox.IsChecked == true);
            issueBoxes.Add(id, issueBox);
            string project = actual == null ? Names.Project(Data.Normal.Works[id].Work.ProjectId) :
                Names.Project(change.Before.ProjectId.ToString(CultureInfo.InvariantCulture));
            rows.Children.Add(Box(Row("2* *", issueBox, Txt(project, 12, Muted, true)), "#EFF4F7", 0, 18, 9));
            foreach (var (field, label, from, to) in Fields(change))
            {
                var box = Id(new CheckBox { VerticalAlignment = VerticalAlignment.Center }, $"pick{id}_{field}");
                AutomationProperties.SetName(box, $"#{id} {label}");
                controls.Add((id, field, box));
                box.Click += (_, _) =>
                {
                    if (field is 0 or 3)
                        foreach (var peer in controls.Where(c => c.Id == id && c.Field is 0 or 3)) peer.Box.IsChecked = box.IsChecked;
                    Count();
                };
                rows.Children.Add(Strip(Row(widths, box, Txt(label, 13, Ink), Txt(from, 13, Muted, false, true),
                    Txt("→", 14, Muted), Txt(to, 14, Teal, true, true)), White, 10));
                rows.Children.Add(Rule());
            }
        }
        Count();
        pick.Children.Add(Card(rows, 0, 0));
        pick.Children.Add(Pad(Row("* auto", Txt("補正後の予定時間と担当者は一緒に選択します。選択した日程の先行・後続関係も確認します。",
            13, Muted, false, true), next), t: 14));
        pick.Children.Add(Pad(error, t: 8));
        next.Click += (_, _) =>
        {
            var chosen = changes.Select(c =>
            {
                bool Has(int field) => controls.Any(s => s.Id == c.Before.Id && s.Field == field && s.Box.IsChecked == true);
                var a = c.Before;
                var b = c.After;
                return new TicketChange(a, a with
                {
                    WorkerId = Has(0) ? b.WorkerId : a.WorkerId, Start = Has(1) ? b.Start : a.Start,
                    Due = Has(2) ? b.Due : a.Due, Planned = Has(3) ? b.Planned : a.Planned
                });
            }).Where(c => c.Before != c.After).ToArray();
            try
            {
                if (actual != null) chosen = TransferSelection.Validate(InputPlan, Data.Normal, Chosen, actual.Data, chosen);
                else if (chosen.Any(c => c.After.Start > c.After.Due)) throw new InvalidOperationException("開始日が期日を超えています。");
                pick.Visibility = Visibility.Collapsed;
                review.Children.Clear();
                review.Children.Add(ReviewChanges(chosen, null, () =>
                {
                    review.Children.Clear();
                    pick.Visibility = Visibility.Visible;
                }));
                body.ScrollToTop();
            }
            catch (InvalidOperationException ex) { error.Text = ex.Message; }
        };
        return pagePanel;
    }

    private IEnumerable<(int Field, string Label, string From, string To)> Fields(TicketChange change)
    {
        var a = change.Before;
        var b = change.After;
        string WorkerLabel(int? id) => id is int n ? $"{Names.Worker(n)}  #{n}" : "未設定";
        static string DayText(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "未設定";
        static string Hours(decimal? h) => h is decimal value ? H(value) : "未設定";
        if (a.WorkerId != b.WorkerId) yield return (0, "担当者", WorkerLabel(a.WorkerId), WorkerLabel(b.WorkerId));
        if (a.Start != b.Start) yield return (1, "開始日", DayText(a.Start), DayText(b.Start));
        if (a.Due != b.Due) yield return (2, "期日", DayText(a.Due), DayText(b.Due));
        if (a.Planned != b.Planned) yield return (3, "予定時間", Hours(a.Planned), Hours(b.Planned));
    }

    private StackPanel ReviewChanges(TicketChange[] changes, History? undo, Action back)
    {
        string action = undo == null ? "反映" : "復旧";
        var view = Col(Pad(Row("* auto", Txt($"{action}内容の最終確認　{changes.Length} 件", 17, Ink, true),
            Id(Btn("戻る", back), "backFromReview")), b: 10));
        var list = Col(Heading("1.6* 1* 1.2* 1.2*", "対象チケット", "項目", "現在", action + "後"));
        foreach (var change in changes)
        {
            int id = change.Before.Id;
            foreach (var (_, label, from, to) in Fields(change))
                list.Children.Add(Strip(Row("1.6* 1* 1.2* 1.2*", Txt($"#{id}　{Names.Work(id)}", 13, Ink, true, true),
                    Txt(label, 13), Txt(from, 13, Muted, false, true), Txt(to, 13, Teal, true, true))));
        }
        view.Children.Add(Pad(Card(list, 0, 0), b: 14));
        if (!IsRemote || Data.Hold != null || Data.Remote!.Scope == null)
        {
            view.Children.Add(Message("サンプルでは内容の確認まで試せます。Redmineには送信しません。"));
            return view;
        }
        var original = Data.Normal;
        var selection = Chosen;
        var password = Id(new PasswordBox { Height = 34, Padding = new(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center }, "writeKey");
        AutomationProperties.SetName(password, "反映用APIキー");
        var consent = Id(new CheckBox { Content = $"接続先と変更内容を確認しました。上記の {changes.Length} 件を{action}します。" }, "writeConsent");
        var run = Id(Btn($"Redmineに{action}する", () => { }, true, "check"), "submitWrite");
        var error = Txt("", 13, Coral, false, true);
        void Enable()
        {
            using var value = password.SecurePassword;
            run.IsEnabled = consent.IsChecked == true && value.Length > 0;
        }
        password.PasswordChanged += (_, _) => Enable();
        consent.Checked += (_, _) => Enable();
        consent.Unchecked += (_, _) => Enable();
        Enable();
        view.Children.Add(Card(Col(
            Txt($"接続先　{Data.Remote.Server}", 14, Ink, true, true),
            Pad(Txt("更新時にRedmineの通知や関連日程の自動調整が発生する場合があります。途中で停止しても、それまでの更新は残ります。", 13, Ochre, false, true), t: 8, b: 13),
            Pad(consent, b: 14),
            Row("auto * auto", Txt("編集用APIキー", 13, Ink, true), Pad(password, l: 12, r: 12), run),
            Pad(Txt("キーは保存しません。更新履歴はこの端末の利用者別フォルダーに保存します。", 12, Muted, false, true), t: 9), error)));
        run.Click += (_, _) =>
        {
            if (!run.IsEnabled || writing || pending != null || original != Data.Normal || selection != Chosen || Data.Hold != null)
            {
                error.Text = "条件が変わりました。選択をやり直してください。";
                return;
            }
            string key = password.Password;
            password.Clear();
            consent.IsChecked = false;
            WriteTask = ExecuteWriteAsync(key, changes, undo);
        };
        return view;
    }

    private void ShowHistory(StackPanel screen)
    {
        var history = new List<History>();
        int damaged = 0;
        try
        {
            if (Directory.Exists(JournalFolder))
                foreach (var path in Directory.EnumerateFiles(JournalFolder, "*.json").OrderDescending())
                {
                    try
                    {
                        var record = WriteBack.Read(path);
                        if (record.Source == WriteBack.ServerId(new Uri(Data.Remote!.Server)) &&
                            record.Entries.All(e => Data.Remote.Data.Projects.Any(p => p.Id == e.Change.Before.ProjectId)))
                            history.Add(new(path, record));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { damaged++; }
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { screen.Children.Add(Message("履歴フォルダーを確認できません。アクセス権限を確認してください。", true)); return; }
        if (damaged > 0) screen.Children.Add(Message($"{damaged} 件の履歴を読み取れませんでした。ファイルを確認してください。", true));
        if (history.Count == 0)
        {
            screen.Children.Add(Message("この接続先と取得案件に対応する更新履歴はありません。"));
            return;
        }
        int index = Math.Max(0, history.FindIndex(h => h.File == historyPath));
        var current = history[index];
        var batch = current.Record;
        var picker = Id(Choice(history.Select(h => $"{h.Record.Started.ToOffset(TimeSpan.FromHours(9)):yyyy/MM/dd HH:mm:ss}　{h.Record.Entries.Length} 件　{Path.GetFileNameWithoutExtension(h.File)[^Math.Min(6,Path.GetFileNameWithoutExtension(h.File).Length)..]}"),
            index, i => { historyPath = history[i].File; Refresh(true); }), "historyChoice");
        var open = Id(Btn("復旧内容を確認", () => { }, true, "arrow"), "reviewUndo");
        open.IsEnabled = Data.Hold == null && batch.CanUndo && Data.Remote?.Scope != null;
        screen.Children.Add(Pad(Row("* auto", picker, Pad(open, l: 10)), b: 14));
        screen.Children.Add(Pad(Message(batch.NeedsReview ? "処理結果が不明な更新があります。再送せずRedmineの変更履歴と照合してください。" : batch.Message,
            batch.NeedsReview || !batch.Success), b: 12));
        var rows = Col(Heading("1.6* 3* 1*", "チケット", "記録した変更", "状態"));
        foreach (var entry in batch.Entries)
        {
            string status = entry.State switch
            {
                WriteState.Applied => "反映済み", WriteState.Unchanged => "変更なし",
                WriteState.Pending => "未送信", WriteState.Restored => "復旧済み", _ => "要確認"
            };
            int id = entry.Change.Before.Id;
            rows.Children.Add(Strip(Row("1.6* 3* 1*", Txt($"#{id}　{Names.Work(id)}", 13, Ink, true, true),
                Txt(string.Join(Environment.NewLine, Fields(entry.Change).Select(f => $"{f.Label}　{f.From} → {f.To}")), 13, Ink, false, true),
                Txt(status, 13, status == "要確認" ? Coral : Teal, true))));
        }
        screen.Children.Add(Card(rows, 0, 0));
        screen.Children.Add(Pad(Txt("復旧対象は確認済みの更新です。反映後に別の変更があれば停止します。\n" +
            @"履歴の保存先　%LOCALAPPDATA%\Replan\History　　最終処理 " + batch.LastAction.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy/MM/dd HH:mm:ss"),
            12, Muted, false, true), t: 12));
        open.Click += (_, _) =>
        {
            try
            {
                var changes = batch.Entries.Where(e => e.State == WriteState.Applied).Reverse().Select(e =>
                    new TicketChange(e.Verified!, e.Change.Before with { UpdatedOn = e.Verified!.UpdatedOn })).ToArray();
                foreach (var change in changes)
                {
                    var issue = Data.Remote!.Data.Issues.FirstOrDefault(i => i.Id == change.Before.Id);
                    if (issue == null || TicketState.From(issue) != change.Before)
                        throw new InvalidOperationException($"#{change.Before.Id} の反映後に変更があるか、取得範囲外です。復旧できません。");
                }
                TransferSelection.Order(InputPlan, Data.Remote!.Data, changes.ToDictionary(c => c.Before.Id));
                screen.Children.Clear();
                screen.Children.Add(ReviewChanges(changes, current, () => Refresh(true)));
                body.ScrollToTop();
            }
            catch (InvalidOperationException ex) { Tell(ex.Message, true); }
        };
    }

    private async Task ExecuteWriteAsync(string key, TicketChange[] changes, History? undo)
    {
        var remote = Data.Remote!;
        var root = new Uri(remote.Server);
        var folder = JournalFolder;
        using var cancel = new CancellationTokenSource();
        pending = cancel;
        writing = true;
        banner = null;
        Refresh(true);
        string message;
        bool failed = true;
        try
        {
            var path = undo?.File ?? Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json");
            var result = await Task.Run(async () =>
            {
                using var reader = new RedmineReader(root, key, WriteTestHandler?.Invoke());
                using var writer = new RedmineWriter(root, key, WriteTestHandler?.Invoke());
                Directory.CreateDirectory(folder);
                using var gate = new FileStream(Path.Combine(folder, "active.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                var scope = new WriteScope(reader, remote.Scope!, remote.Data);
                return undo == null
                    ? await WriteBack.ApplyAsync(writer, changes, path, cancel.Token, scope)
                    : await WriteBack.UndoAsync(writer, path, cancel.Token, undo.Record.Revision, scope);
            });
            failed = !result.Success;
            message = result.Message;
            if (File.Exists(path)) { historyPath = path; historyMode = true; }
        }
        catch (OperationCanceledException) { message = "処理を中止しました。履歴を確認してください。"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { message = "履歴を保存できないか、別の処理が実行中です。更新状態を確認してください。"; }
        catch (Exception) { message = "反映処理が完了しませんでした。権限、同期範囲、更新履歴を確認してください。"; }
        finally { pending = null; writing = false; Data.Invalidate(); }
        Tell(message, failed);
    }
}
