using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private StackPanel ReportPage()
    {
        var page = Col(TitleLine("社内確認用です。自動更新・送信は行いません。", ScenarioChoice()));
        Report Build()
        {
            return Data.CreateReport();
        }
        Report report;
        try { report = Build(); }
        catch (InvalidOperationException ex)
        {
            var blocked = Col(Id(Txt("出力を保留しています", 17, Coral, true), "blocked"),
                Pad(Txt(ex.Message, 14, Muted, false, true), t: 7, b: 12));
            foreach (var d in Data.Normal.Diagnostics.Concat(Chosen.Diagnostics).Distinct())
                blocked.Children.Add(Pad(Message(DiagnosticText(d), true), b: 8));
            blocked.Children.Add(CompareButton());
            page.Children.Add(Card(blocked));
            return page;
        }
        void Copy()
        {
            try { Clipboard.SetText(Build().Reply); Tell("回答案をクリップボードにコピーしました。"); }
            catch (Exception ex) { Tell("コピーできませんでした。 " + ex.Message, true); }
        }
        Button Download(string label, string file, Func<Report, string> select)
        {
            var btn = Btn(label, () =>
            {
                var dlg = new SaveFileDialog { FileName = file + ".csv", DefaultExt = ".csv", Filter = "CSV (*.csv)|*.csv" };
                if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
                try
                {
                    WriteCsv(dlg.FileName, select(Build()));
                    Tell(Path.GetFileName(dlg.FileName) + " を保存しました。");
                }
                catch (Exception ex) { Tell("出力できませんでした。 " + ex.Message, true); }
            }, false, "download");
            return Id(btn, file);
        }

        var comparison = report.Comparison;
        var reply = Id(Txt(report.Reply, 14, Ink, false, true), "reply");
        reply.LineHeight = 24;
        page.Children.Add(Pad(Card(Col(Row("* auto", Flow(Txt("納期回答案", 17, Ink, true), Pad(Chip("社内用"), 12)),
            Flow(Pad(Id(Btn("納期を試算", DeliveryFromReport, false, "calendar"),
                "deliveryFromReport"),r: 8), Id(Btn("回答案をコピー", Copy, true, "copy"), "copy"))), Pad(Box(reply, CanvasColor, 7, 15, 11), t: 12))), b: 14));
        var impact = Col(Pad(Row("* auto", Txt("影響一覧    通常予測 → 選択案", 16, Ink, true),
            Download("影響 CSV", "影響一覧", r => r.ImpactCsv())), 18, 11, 18, 11));
        const string widths = "2* * * * * *";
        impact.Children.Add(Heading(widths, "案件名", "通常予測", "選択案", "合意納期", "希望日", "納期判定"));
        foreach (var item in comparison.Impacts)
        {
            var id = item.ProjectId;
            var project = InputPlan.Projects.Concat(Chosen.Changes.OfType<Insert>().Select(i => i.Project)).First(p => p.Id == id);
            var requested = Chosen.Changes.OfType<RequestDate>().LastOrDefault(r => r.ProjectId == id)?.Target ?? project.Requested;
            impact.Children.Add(Rule());
            impact.Children.Add(Strip(Row(widths, Txt($"{id}    {Names.Project(id)}", 13, Ink, true),
                Txt(DateText(item.Before)), Txt(DateText(item.After), 14, item.After > item.Before ? Ochre : Teal, true),
                Txt(DateText(item.Deadline)), Txt(DateText(requested)), Status(project, Chosen.Projects[id])), White, 9));
        }
        page.Children.Add(Pad(Card(impact, 0, 0), b: 14));

        var transfers = Col(Pad(Row("* auto", Txt($"転記一覧    現登録 → 選択案   （{comparison.Transfers.Length}件）", 16, Ink, true),
            Flow(Pad(Id(Btn("反映・復旧へ", () => Go(11), false, "check"), "openWrite"), r: 8),
                Download("転記 CSV", "転記一覧", r => r.TransferCsv()))), 18, 11, 18, 11));
        foreach (var t in comparison.Transfers)
        {
            var changes = new List<string>();
            if (t.FromWorker != t.ToWorker) changes.Add($"担当   {Names.Worker(t.FromWorker)} → {Names.Worker(t.ToWorker)}");
            if (t.OldStart != t.Start) changes.Add($"開始   {DateText(t.OldStart)} → {DateText(t.Start)}");
            if (t.OldDue != t.Due) changes.Add($"期日   {DateText(t.OldDue)} → {DateText(t.Due)}");
            if (t.FromWorker != t.ToWorker)
                changes.Add(t.Hours == null ? "予定時間は上書きせず要確認" : $"予定時間   {H(t.OldHours)} → {H(t.Hours)}");
            transfers.Children.Add(Rule());
            var line = Col(Row("200 *", Txt($"#{t.WorkId}    {Names.Work(t.WorkId)}", 13, Ink, true),
                Txt(string.Join("　／　", changes), 13, Ink, false, true)));
            if (t.Check.Length > 0) line.Children.Add(Pad(Txt(t.Check, 13, Ochre, false, true), t: 7));
            transfers.Children.Add(Strip(line));
        }
        if (comparison.Transfers.Length == 0) transfers.Children.Add(Strip(Txt("登録内容を変えるチケットはありません。", 13, Muted)));
        page.Children.Add(Card(transfers, 0, 0));
        page.Children.Add(Pad(Row("* auto", Txt($"入力版 {InputPlan.Basis.Local}    /    CSV は UTF-8。作業時間帯は別表で出力します。", 12, Muted, false, true),
            Download("時間帯 CSV", "作業時間帯", r => r.AllocationCsv())), t: 13));
        return page;
    }

    internal static void WriteCsv(string path, string content) => File.WriteAllText(path, content, new UTF8Encoding(true));

    private StackPanel Settings()
    {
        var plan = InputPlan;
        if (IsRemote) return RemoteSettings();
        var page = Col(TitleLine("サンプルの計算条件と、配置できない工程の理由を確認します。"));
        void Reset(bool urgent)
        {
            if (CanDiscard()) SwitchTo(new Workspace(urgent));
        }
        var samples = Col(Txt("サンプルの切り替え・初期化", 16, Ink, true),
            Pad(Txt("例を選ぶと、基準と変更案を初期状態に戻します。現在の計画を残す場合は先に保存してください。", 13, Muted, false, true), t: 6, b: 14),
            Flow(Id(Btn("見積もり差異   ·   15名", () => Reset(false), !Data.Urgent), "standard"),
                Pad(Id(Btn("割り込み対応   ·   4名", () => Reset(true), Data.Urgent), "urgent"), l: 12)));
        page.Children.Add(Pad(Card(samples), b: 14));

        var rules = Col(Row("* auto", Txt("基準計画の設定", 16, Ink, true), Chip("2027年2月", Blue, Sky)),
            Pad(Txt("合意納期は2月の日付、優先度は整数で指定します。大きい値を優先し、固定・指定予約は維持します。", 13, Muted, false, true), t: 6, b: 14));
        var fields = plan.Projects.Select(p => (Project: p, Due: Id(Input(p.Deadline?.Day.ToString() ?? "", 78), "deadline" + p.Id),
            Rank: Id(Input(p.Priority.ToString(), 78), "rank" + p.Id))).ToArray();
        foreach (var f in fields)
        {
            rules.Children.Add(Pad(Row("* 86 105 70 85", Txt(f.Project.Id + "    " + Names.Project(f.Project.Id), 14, Ink, true),
                Txt("合意納期", 13, Muted), f.Due, Txt("優先度", 13, Muted), f.Rank), b: 8));
        }
        var limit = Id(Input(plan.Workers.First(w => w.Id == 1).ExtraLimit.ToString(), 78), "extraLimit");
        var error = Txt("", 13, Coral, true, true);
        void Apply()
        {
            var projects = new List<Project>();
            foreach (var f in fields)
            {
                if (!int.TryParse(f.Due.Text, out var day) || day is < 1 or > 28 || !int.TryParse(f.Rank.Text, out var priority))
                { error.Text = "合意納期は1～28日、優先度は整数を指定してください。"; return; }
                projects.Add(f.Project with { Deadline = Day(day), Priority = priority });
            }
            if (!decimal.TryParse(limit.Text, out var max) || max < 0 || max > 24)
            { error.Text = "試算の追加勤務上限は0～24時間で指定してください。"; return; }
            Revise(plan with { Projects = projects.ToArray(), Workers = plan.Workers.Select(w => w.Id == 1 ? w with { ExtraLimit = max } : w).ToArray() },
                "計画を更新し、通常勤務と変更案を再計算しました。");
        }
        rules.Children.Add(Row("* 85", Txt("佐藤の追加勤務上限（試算期間の合計時間）", 13, Muted), limit));
        rules.Children.Add(Pad(Row("* auto", error, Id(Btn("設定を適用して再計算", Apply, true), "applySettings")), t: 12));
        page.Children.Add(Pad(Card(rules), b: 14));
        var b = plan.Basis;
        var diagnostics = Data.Normal.Diagnostics.Concat(Chosen.Diagnostics).Distinct().ToArray();
        var checks = Col(Row("* auto", Txt("計算の診断", 16, Ink, true), Chip("Redmine 未接続", Muted, CanvasColor)),
            Pad(Txt($"入力版 {b.Local}　予約版 {b.Reservations}　計算規則 {b.Rules}　／　{plan.Minutes}分単位・日本時間", 13, Muted), t: 9, b: 8),
            Txt($"通常勤務と「{Data.Selected.Name}」の確認事項   {diagnostics.Length}件", 14, Ink, true, true));
        foreach (var d in diagnostics) checks.Children.Add(Pad(Message(DiagnosticText(d), true), t: 8));
        checks.Children.Add(Pad(Rule(), t: 12, b: 10));
        checks.Children.Add(Txt("担当可能な工程  ／  予定時間は担当者補正済み", 13, Muted, true));
        foreach (var w in plan.Workers.Where(w => w.Skills.Length > 0))
            checks.Children.Add(Pad(Txt($"{Names.Worker(w.Id)}    {string.Join("、", w.Skills.Select(Skill))}", 13, Muted), t: 4));
        if (Data.Previous is { } previous)
        {
            checks.Children.Add(Pad(Rule(), t: 12, b: 10));
            checks.Children.Add(Txt($"前回の通常予測   ·   入力版 {previous.Basis.Local}（参照専用）", 13, Muted, true));
            foreach (var p in previous.Projects.Values)
                checks.Children.Add(Pad(Txt($"{p.Id}    {Names.Project(p.Id)}    {DateText(p.Finish)}", 13, Muted), t: 4));
        }
        page.Children.Add(Card(checks));
        return page;
    }
}
