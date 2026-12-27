using System.Net.Http;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private RemoteSync sync = new();
    private ConnectionSettings connection = new();
    private CancellationTokenSource? pending;
    internal void CancelSync() { pending?.Cancel(); CancelSearch(); }

    private UIElement ConnectionHeader()
    {
        var status = writing ? "処理中" : pending != null ? "同期中" : NoData ? "結果なし" :
            Data.Stale ? "参照専用" : IsRemote ? "同期済み" : "接続設定";
        var text = IsRemote ? $"{Data.Remote!.Finished:yyyy/MM/dd HH:mm}  取得 #{Data.Normal.Basis.Snapshot}" : "Redmine REST API";
        var action = page == 6 ? (UIElement)Txt("APIキーは保存されません", 13, Muted) :
            Btn("同期設定", () => Go(6), false, "sync");
        return Box(Row("* auto", Flow(Pad(Icon("sync", Teal), r: 10), Txt(text, 14, Ink, true),
            Pad(Chip(status, Data.Stale ? Ochre : Teal, Data.Stale ? Sand : Wash), l: 12)), action), White, 0, 26, 14);
    }

    private StackPanel ConnectionPage()
    {
        var screen = Col(TitleLine("同期は読み取り専用です。既存チケットの変更は「反映・復旧」、新規作成は「WBS作成」で確認後に実行します。"));
        if (pending != null)
        {
            screen.Children.Add(Card(Col(Txt("取得と再計算を実行中です", 18, Ink, true),
                Pad(new ProgressBar { IsIndeterminate = true, Height = 5, Foreground = ColorOf(Teal) }, t: 16, b: 18),
                Row("* auto", Txt("すべての取得が完了するまで出力は保留します。", 13, Muted), Btn("中止", CancelSync)))));
            return screen;
        }
        if (sync.Failure != null)
        {
            string state = IsRemote ? $"前回成功 {Data.Remote!.Finished:yyyy/MM/dd HH:mm:ss} の結果は参照専用です。" : "現在の取得結果はありません。";
            screen.Children.Add(Pad(Id(Message($"{sync.Started:HH:mm:ss} ～ {sync.Finished:HH:mm:ss}　{sync.Failure}　{state}", true), "syncFailure"), b: 12));
        }
        if (IsRemote)
        {
            var remote = Data.Remote!;
            screen.Children.Add(Pad(Card(Row("* auto", Col(Txt(remote.Server, 14, Ink, true, true),
                Txt($"直近の成功  {remote.Started:yyyy/MM/dd HH:mm:ss} ～ {remote.Finished:HH:mm:ss}   ／   {remote.Data.Projects.Length}案件   {remote.Data.Issues.Length}チケット   実績{remote.Data.Entries.Length}件", 13, Muted, false, true)),
                ActionText("取得内容を確認", () => Go(5))), 16, 12), b: 12));
        }
        TextBox Field(string id, string initial, Action<string> set)
        {
            var box = Id(Input(initial, double.NaN), id);
            box.TextChanged += (_, _) => set(box.Text);
            return box;
        }
        var address = Field("server", connection.Address, v => connection = connection with { Address = v });
        var secret = Id(new PasswordBox
        {
            Padding = new(9, 6, 9, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderBrush = ColorOf("#C6D4DC"),
            BorderThickness = new(1)
        }, "apiKey");
        var projects = Field("projectIds", connection.Projects, v => connection = connection with { Projects = v });
        var members = Field("members", connection.Members, v => connection = connection with { Members = v });
        var dates = Field("deadlines", connection.Deadlines, v => connection = connection with { Deadlines = v });
        var holidays = Field("holidays", connection.Holidays, v => connection = connection with { Holidays = v });
        var hours = Field("hoursPerDay", connection.DailyHours, v => connection = connection with { DailyHours = v });
        var started = Field("started", connection.Started, v => connection = connection with { Started = v });
        var cancelled = Field("cancelled", connection.Cancelled, v => connection = connection with { Cancelled = v });
        var standard = Field("standardField", connection.Standard, v => connection = connection with { Standard = v });
        var skill = Field("skillField", connection.SkillField, v => connection = connection with { SkillField = v });
        var urgent = Field("urgentPriority", connection.UrgentPriority, v => connection = connection with { UrgentPriority = v });

        const string filter = "接続設定 (*.connection.json)|*.connection.json";
        var profileNote = Txt("接続設定にはURLと各種IDを含みます。APIキーと確認状態は保存しません。", 12, Muted, false, true);
        void ProfileMessage(string message, bool error)
        {
            profileNote.Text = message;
            profileNote.Foreground = ColorOf(error ? Coral : Teal);
        }
        void SaveConnection()
        {
            var dialog = new SaveFileDialog
            {
                Title = "接続設定を保存", FileName = "Redmine.connection.json",
                DefaultExt = ".connection.json", Filter = filter
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                connection.SaveProfile(dialog.FileName);
                ProfileMessage("接続設定を保存しました。APIキーと確認状態は含まれていません。", false);
            }
            catch (Exception ex) { ProfileMessage("接続設定を保存できませんでした。 " + ex.Message, true); }
        }
        void LoadConnection()
        {
            var dialog = new OpenFileDialog { Title = "接続設定を読込", Filter = filter };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                connection = ConnectionSettings.LoadProfile(dialog.FileName);
                secret.Clear();
                Tell("接続設定を読み込みました。同期前に接続先・対象案件・勤務枠を確認し、APIキーを入力してください。");
            }
            catch (Exception ex) { ProfileMessage("接続設定を読み込めませんでした。 " + ex.Message, true); }
        }
        var controls = Flow(Id(Btn("接続設定を読込", LoadConnection, false, "open"), "loadConnection"),
            Pad(Id(Btn("接続設定を保存", SaveConnection, false, "save"), "saveConnection"), l: 8));
        static StackPanel Entry(string label, FrameworkElement field, string example) =>
            Col(Pad(Txt(label, 13, Ink, true), b: 5), field, Pad(Txt(example, 12, Muted, false, true), t: 4));
        var server = Col(Row("* auto", Flow(Txt("接続先と取得対象", 16, Ink, true), Pad(Chip("GET のみ"), l: 10)), controls),
            Pad(profileNote, t: 6),
            Pad(Row("1.55* 20 *", Entry("Redmine のURL", address, "例  https://redmine.example.jp/redmine/"),
                new Border(), Entry("個人のAPIキー", secret, "同期のたびに入力します。")), t: 13),
            Pad(Row("* 20 *", Entry("プロジェクトID", projects, "数字をカンマ区切りで指定。例  12, 26"),
                new Border(), Entry("合意納期・バージョン（任意）", dates, "例  12=2027-03-31, 26=v17")), t: 13));
        screen.Children.Add(Pad(Card(server), b: 14));
        var confirmed = Id(new CheckBox
        {
            IsChecked = connection.Confirmed,
            Content = Txt(
            "対象案件・個人ID・勤務枠を確認済みです。未チェック時は診断だけを行い、納期回答を保留します。", 13, Ink, false, true)
        }, "confirmed");
        confirmed.Click += (_, _) => connection = connection with { Confirmed = confirmed.IsChecked == true };
        foreach (var field in new[] { address, projects, members, holidays, hours, started, cancelled, standard, skill, urgent })
            field.TextChanged += (_, _) =>
            {
                confirmed.IsChecked = false;
                connection = connection with { Confirmed = false };
            };
        address.TextChanged += (_, _) => secret.Clear();
        var advanced = new Expander
        {
            Header = Txt("優先度・ステータス・カスタムフィールドの対応（任意）", 13, Teal, true),
            Content = Pad(Row("* 14 * 14 * 14 * 14 *",
                Entry("緊急の優先度ID", urgent, "一致した作業を割り込み扱い"), new Border(),
                Entry("作業中の状態ID", started, "複数はカンマ区切り"), new Border(),
                Entry("取消の状態ID", cancelled, "例  6, 9"), new Border(),
                Entry("標準工数の項目ID", standard, "単位は時間"), new Border(),
                Entry("工程の項目ID", skill, "空欄ならトラッカーID")), t: 10)
        };
        var rules = Col(Txt("勤務枠と工程", 16, Ink, true),
            Pad(Row("1.2* 14 100 14 1.3*",
                Entry("個人のユーザーID", members, "初回は空欄で担当IDを確認できます。"), new Border(),
                Entry("時間／日", hours, "1 ～ 8 時間"), new Border(),
                Entry("休業日（任意）", holidays, "例  2027-01-01, 2027-01-11")), t: 13),
            Pad(Txt("日本時間・平日9時開始、12～13時休憩で180日分を作成します。同期後に「能力・勤務設定」で個別に変更できます。", 13, Muted, false, true), t: 10, b: 12),
            Id(advanced,"connectionAdvanced"), Pad(Rule(), t: 14, b: 12), confirmed);
        screen.Children.Add(Pad(Card(rules), b: 14));
        var error = Txt("", 13, Coral, true, true);
        var start = Id(Btn("読み取り同期", () => { }, true, "sync"), "sync");
        start.Click += async (_, _) =>
        {
            try
            {
                connection = connection with { Confirmed = confirmed.IsChecked == true };
                connection.Parse(RemoteSync.Now());
                using (var password = secret.SecurePassword)
                    if (password.Length == 0) throw new ArgumentException("APIキーを入力してください。");
                if (!CanDiscard()) return;
                var key = secret.Password;
                secret.Clear();
                await SynchronizeAsync(key);
            }
            catch (ArgumentException ex) { error.Text = ex.Message; }
        };
        var back = ActionText("サンプルに戻る", () => { if (CanDiscard()) SwitchTo(new Workspace()); });
        screen.Children.Add(Row("auto * auto", back, Pad(error, 14, 0, 12), start));
        screen.Children.Add(Pad(Txt("取得データと変更案は終了時に破棄します。再同期時は前回の変更案を参照専用にします。", 12, Muted, false, true), t: 9));
        return screen;
    }

    internal async Task SynchronizeAsync(string key, HttpMessageHandler? handler = null, DateTimeOffset? clock = null)
    {
        if (pending != null) return;
        using var cts = new CancellationTokenSource();
        pending = cts;
        banner = null;
        page = 6;
        Refresh(true);
        var success = await Task.Run(() => sync.RefreshAsync(connection, key, cts.Token, handler, clock));
        pending = null;
        if (success)
        {
            SwitchTo(sync.Current!);
            if (Data.Remote!.Warnings.Length > 0 || !Data.Normal.Feasible) Go(5);
            else Tell($"同期完了　{Data.Remote.Data.Projects.Length}案件、{Data.Remote.Data.Issues.Length}チケット、作業時間{Data.Remote.Data.Entries.Length}件を取得しました。");
        }
        else
        {
            if (sync.Current == null && IsRemote)
            {
                Data = new Workspace();
                dirty = false;
            }
            Go(6);
        }
    }

    private StackPanel MissingData(string message) => Col(TitleLine(message), Btn("連携設定を開く", () => Go(6)));

    private StackPanel RemoteSettings()
    {
        var remote = Data.Remote!;
        var screen = Col(TitleLine("取得範囲と不足している情報を確認します。", Btn("連携設定を開く", () => Go(6), true, "sync")));
        var head = Col(Txt(remote.Server, 15, Ink, true, true),
            Pad(Txt($"取得 #{InputPlan.Basis.Snapshot}　{remote.Started:yyyy/MM/dd HH:mm:ss} ～ {remote.Finished:yyyy/MM/dd HH:mm:ss} JST", 13, Muted), t: 5, b: 14),
            Row("* * * *", Value("案件", remote.Data.Projects.Length + "件"), Value("チケット", remote.Data.Issues.Length + "件"),
            Value("作業時間明細", remote.Data.Entries.Length + "件"), Value("関連", remote.Data.Relations.Length + "件")));
        screen.Children.Add(Pad(Card(head), b: 14));
        if (remote.Warnings.Any(d => d.Code == "NoTasks"))
            screen.Children.Add(Pad(Row("* auto", Txt("新規案件では、取得範囲と勤務枠を確認後に初期WBSを作成できます。",13,Ink,false,true),
                Id(Btn("WBSを作成", () => Go(14),true,"plus"),"newProjectWbs")),b: 12));
        var issues = remote.Warnings.Concat(Data.Normal.Diagnostics).Select(DiagnosticText).Distinct().ToArray();
        var review = Col(Txt($"確認事項   {issues.Length}件", 16, Ink, true));
        foreach (var text in issues) review.Children.Add(Pad(Message(text, true), t: 7));
        if (issues.Length == 0) review.Children.Add(Pad(Message("取得した範囲で計算できました。権限で見えない作業や兼務は別途ご確認ください。"), t: 10));
        screen.Children.Add(Pad(Card(review), b: 14));
        const string widths = "2.3* * * * *";
        var rows = Col(Heading(widths, "案件", "合意納期", "取得件数", "実績合計", "工程外実績"));
        foreach (var p in remote.Data.Projects)
        {
            var id = p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            rows.Children.Add(Strip(Row(widths, Txt($"{id}   {Names.Project(id)}", 14, Ink, true),
                Txt(DateText(InputPlan.Projects.Single(x => x.Id == id).Deadline)), Txt(remote.Data.Issues.Count(i => i.ProjectId == p.Id) + "件"),
                Txt(H(remote.ActualByProject[p.Id])), Txt(H(Names.OtherActual[id])))));
        }
        screen.Children.Add(Pad(Card(rows, 0, 0), b: 14));
        var people = remote.Data.Issues.Select(i => i.WorkerId).OfType<int>().Distinct().Order().Select(id => $"{id}  {Names.Worker(id)}").ToArray();
        var ids = remote.Data.Statuses.Select(s => $"{s.Id}  {s.Name}" + (s.Closed ? "（終了）" : ""));
        screen.Children.Add(Card(Col(Txt("チケット上の担当ID（グループを含む場合があります）", 14, Ink, true, true),
            Pad(Txt(people.Length == 0 ? "該当なし" : string.Join("　／　", people), 13, Muted, false, true), t: 7, b: 16),
            Txt("ステータスID", 14, Ink, true), Pad(Txt(string.Join("　／　", ids), 13, Muted, false, true), t: 7))));
        return screen;
    }

    private UIElement RangeButtons(DateOnly first)
    {
        var back = Btn("前の2週", () => { ganttOffset -= 14; Refresh(); });
        var next = Btn("次の2週", () => { ganttOffset += 14; Refresh(); });
        back.IsEnabled = ganttOffset > -168;
        next.IsEnabled = ganttOffset + 14 < InputPlan.Days;
        return Pad(Flow(back, Pad(Btn("基準日", () => { ganttOffset = 0; Refresh(); }), l: 7),
            Pad(next, l: 7), Pad(Txt($"{first:yyyy/MM/dd} ～ {first.AddDays(13):yyyy/MM/dd}", 13, Muted), l: 16)), 14, 8, 14, 10);
    }
}
