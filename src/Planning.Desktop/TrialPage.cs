using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private const string TrialFilter = "Replan 試験記録 (*.trial.json)|*.trial.json";
    private StackPanel TrialPage()
    {
        var screen = Col(TitleLine("通常勤務の予測を記録し、後日取得した完了実績と比較します。", Btn("Redmine 連携", () => Go(6), false, "sync")));
        var feedback = Txt("", 13, Coral, true, true);
        var output = Id(new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch }, "trialOutput");
        void Show(TrialRun before, TrialRun after)
        {
            output.Content = null;
            feedback.Text = "";
            output.Content = TrialResults(before, after);
        }
        TrialRun? Pick(string title)
        {
            var dialog = new OpenFileDialog { Title = title, Filter = TrialFilter };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? Trial.Load(dialog.FileName) : null;
        }
        void Match(bool useCurrent)
        {
            try
            {
                feedback.Text = "";
                output.Content = null;
                var before = Pick("先に保存した予測記録を選択");
                if (before == null) return;
                var after = useCurrent ? Trial.Capture(Data) : Pick("後から保存した実績記録を選択");
                if (after != null) Show(before, after);
            }
            catch (Exception ex) { feedback.Text = ex.Message; }
        }
        bool ready = IsRemote && Data.Hold == null && Data.Normal.Feasible;
        var compare = Id(Btn("今回の実績と照合", () => Match(true), true, "compare"), "matchTrial");
        compare.IsEnabled = ready;
        screen.Children.Add(Pad(Card(Col(Row("* auto", Txt("完了実績と照合", 16, Ink, true), Chip(ready ? "同期済み" : "過去の記録を利用", Blue, Sky)),
            Pad(Txt("照合には同じ接続先で異なる時点の記録が必要です。未完了や工程の追加・除外は別に表示します。", 13, Muted, false, true), t: 8, b: 14),
            Flow(compare, Pad(Btn("保存済みの2記録を比較", () => Match(false), false, "open"), l: 12)), feedback)), b: 14));
        screen.Children.Add(output);
        if (!ready)
        {
            screen.Children.Add(Pad(Message(IsRemote ? "取得データと計算結果の確認事項を解消してください。" : "新しく記録するには、Redmine 連携で担当者と勤務枠を確認して同期してください。サンプルは記録対象外です。", true), t: 6));
            return screen;
        }

        var current = Trial.Capture(Data);
        var entry = Col(Row("* auto", Txt("今回の通常予測を記録", 17, Ink, true), Chip($"{current.AsOf:yyyy/MM/dd HH:mm} 取得")),
            Pad(Txt("比較中の仮案は含めません。現行手順の予測日と計測値は任意です。未計測なら空欄のままにします。", 13, Muted, false, true), t: 7, b: 12));
        var dates = new Dictionary<int, TextBox>();
        const string sizes = "2.2* * * * 146";
        entry.Children.Add(Heading(sizes, "案件", "登録期日", "通常予測", "総人時", "現行予測 yyyy-MM-dd"));
        foreach (var p in current.Projects)
        {
            var manual = Id(Input("", 135), "manual" + p.Id);
            dates[p.Id] = manual;
            manual.IsEnabled = p.Tickets.Any(t => t.Closed == null);
            entry.Children.Add(Strip(Row(sizes, Txt($"{p.Id}   {Names.Project(p.Id.ToString(CultureInfo.InvariantCulture))}", 13, Ink, true),
                Txt(DateText(p.Registered)), Txt(DateText(p.Forecast), 14, Teal, true), Txt(H(p.ForecastHours)), manual), White, 6));
        }
        var values = Enumerable.Range(0, 6).Select(i => Id(Input("", 90), "measure" + i)).ToArray();
        const string metrics = "1.35* * * *";
        entry.Children.Add(Pad(Heading(metrics, "対象全体", "作業時間（分）", "確認件数", "回答修正回数"), t: 12));
        for (int i = 0; i < 2; i++) entry.Children.Add(Strip(Row(metrics, Txt(i == 0 ? "現行手順" : "Replan", 13, Ink, true),
            values[3 * i], values[3 * i + 1], values[3 * i + 2]), White, 6));
        decimal? Minutes(int i) => string.IsNullOrWhiteSpace(values[i].Text) ? null :
            decimal.TryParse(values[i].Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v :
                throw new ArgumentException("時間は0以上の数値を入力してください。");
        int? Count(int i) => string.IsNullOrWhiteSpace(values[i].Text) ? null :
            int.TryParse(values[i].Text, out var v) && v >= 0 ? v : throw new ArgumentException("件数と回数は0以上の整数を入力してください。");
        var status = Txt("", 13, Coral, true, true);
        void SaveTrial()
        {
            try
            {
                var run = Trial.Capture(Data) with
                {
                    AsOf = RemoteSync.Now(),
                    Projects = current.Projects.Select(p => p with
                    {
                        Manual = string.IsNullOrWhiteSpace(dates[p.Id].Text) ? null :
                        ConnectionSettings.ParseDate(dates[p.Id].Text.Trim())
                    }).ToArray(),
                    ManualMinutes = Minutes(0),
                    ManualChecks = Count(1),
                    ManualRevisions = Count(2),
                    ReplanMinutes = Minutes(3),
                    ReplanChecks = Count(4),
                    ReplanRevisions = Count(5)
                };
                var dialog = new SaveFileDialog
                {
                    Title = "試験記録を別名で保存",
                    FileName = $"Replan-{run.AsOf:yyyyMMdd-HHmmss}.trial.json",
                    Filter = TrialFilter,
                    DefaultExt = ".trial.json"
                };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                Trial.Save(run, dialog.FileName);
                status.Foreground = ColorOf(Teal);
                status.Text = "記録を保存しました。 " + Path.GetFileName(dialog.FileName);
            }
            catch (Exception ex) { status.Foreground = ColorOf(Coral); status.Text = ex.Message; }
        }
        entry.Children.Add(Pad(Row("* auto", Txt("ID・日時・工数・計測値を平文で保存します。社内の保存先を選んでください。", 12, Muted, false, true),
            Id(Btn("試験記録を保存", SaveTrial, true, "save"), "saveTrial")), t: 13));
        entry.Children.Add(status);
        screen.Children.Add(Card(entry));
        return screen;
    }

    internal Border TrialResults(TrialRun before, TrialRun after)
    {
        var rows = Trial.Compare(before, after);
        var valid = rows.Where(r => r.Error != null).ToArray();
        var manual = valid.Where(r => r.ManualError != null).ToArray();
        var original = valid.Where(r => r.RegisteredError != null).ToArray();
        var measured = valid.Where(r => r.HoursError != null).ToArray();
        var judged = valid.Where(r => r.Missed != null).ToArray();
        static string Days(IEnumerable<int?> errors) => Trial.MeanAbsolute(errors) is decimal m ? $"{m:0.##}日" : "—";
        static string Diff(decimal? v, string suffix) => v == null ? "—" : v.Value.ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture) + suffix;
        static string Delta(decimal? a, decimal? b, string suffix) => a == null || b == null ? "未計測" : $"{a:0.##} → {b:0.##}{suffix}";
        var status = Txt("", 12, Muted, false, true);
        void Export()
        {
            var dialog = new SaveFileDialog { Title = "案件別の精度検証結果", Filter = "CSV (*.csv)|*.csv", FileName = "精度照合.csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try { WriteCsv(dialog.FileName, Trial.Csv(before, after)); status.Text = "CSVを保存しました。"; }
            catch (Exception ex) { status.Text = ex.Message; }
        }
        var content = Col(Row("* auto", Txt("予測と実績の差", 17, Ink, true), Id(Btn("案件別 CSV", Export, false, "download"), "trialCsv")),
            Pad(Txt($"予測記録  {before.AsOf:yyyy/MM/dd HH:mm}    ／    実績記録  {after.AsOf:yyyy/MM/dd HH:mm}", 13, Muted), t: 4, b: 14),
            Row("* * * *", Value("比較できた案件", $"{valid.Length} / {rows.Length}件"),
                Value("日付の平均絶対誤差", Days(valid.Select(r => r.Error))),
                Value("工数の平均絶対誤差", measured.Length == 0 ? "—" : H(measured.Average(r => Math.Abs(r.HoursError!.Value)))),
                Value("遅延見逃し／判定対象", judged.Length == 0 ? "—" : $"{judged.Count(r => r.Missed == true)} / {judged.Length}件")),
            Pad(Txt("差は実績から予測を引いた値です。プラスは遅れ・工数超過を表します。日付は暦日で集計します。", 12, Muted, false, true), t: 10, b: 8));
        const string widths = "0.7* 1.3* 1.3* 1.3* * * 2*";
        content.Children.Add(Heading(widths, "案件ID", "現行予測", "通常予測", "完了実績", "日差", "工数差", "区分"));
        foreach (var r in rows)
        {
            var p = r.Baseline;
            var label = r.Status + (r.DeadlineChanged ? "・納期変更" : "") + (r.Missed == true ? "・見逃し" : "");
            content.Children.Add(Strip(Row(widths, Txt(p.Id.ToString()), Txt(DateText(p.Manual)), Txt(DateText(p.Forecast)),
                Txt(DateText(r.Actual)), Txt(Diff(r.Error, "日"), 13, r.Error > 0 ? Coral : Ink, true),
                Txt(Diff(r.HoursError, "h"), 13), Txt(label, 12, r.Missed == true ? Coral : Muted, false, true)), White, 7));
        }
        content.Children.Add(Pad(Message(valid.Length == 0 ? "比較可能な完了案件がありません。誤差は未算定です。" :
            $"同一案件の平均絶対誤差　現行手順 {Days(manual.Select(r => r.ManualError))} ／ Replan {Days(manual.Select(r => r.Error))}（{manual.Length}件）　登録期日 {Days(original.Select(r => r.RegisteredError))} ／ Replan {Days(original.Select(r => r.Error))}（{original.Length}件）", valid.Length == 0), t: 9));
        content.Children.Add(Pad(Txt($"現行手順 → Replan　作業時間 {Delta(before.ManualMinutes, before.ReplanMinutes, "分")}　確認 {Delta(before.ManualChecks, before.ReplanChecks, "件")}　回答修正 {Delta(before.ManualRevisions, before.ReplanRevisions, "回")}", 13, Muted, false, true), t: 12));
        content.Children.Add(status);
        return Pad(Card(content), b: 14);
    }
}
