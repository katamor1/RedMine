using System.Globalization;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private bool calibrationOpen;
    private string calibrationSince = "", calibrationProjects = "";

    private StackPanel CalibrationPage(WbsDraft draft)
    {
        var source = Data.Normal;
        var today = DateOnly.FromDateTime(source.Basis.AsOf.DateTime);
        if (calibrationSince == "") calibrationSince = today.AddYears(-1).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        void Back() { calibrationOpen = false; banner = null; Refresh(true); }
        var screen = Col(TitleLine("完了した工程の実績から、次の見積に使う係数と工程配分を求めます。",
            Id(Btn("WBS入力に戻る",Back),"closeCalibration")));
        var from = Id(Input(calibrationSince,115),"calibrationSince");
        var filter = Id(Input(calibrationProjects,double.NaN),"calibrationProjects");
        AutomationProperties.SetName(from,"集計開始日");
        AutomationProperties.SetName(filter,"対象案件ID");
        var refresh = Id(Btn("再集計",() =>
        {
            calibrationSince = from.Text.Trim();
            calibrationProjects = filter.Text.Trim();
            banner = null;
            Refresh(true);
        },false,"bars"),"recalculateCalibration");
        var panel = Col();
        var changed = Txt("",12,Ochre,true,true);
        void OnChanged(object sender,TextChangedEventArgs e)
        {
            panel.IsEnabled = false;
            changed.Text = "条件を変更しました。「再集計」で結果を更新してください。";
        }
        from.TextChanged += OnChanged;
        filter.TextChanged += OnChanged;
        screen.Children.Add(Pad(Card(Col(
            Row("* auto",Txt("実績から補正",18,Ink,true),Chip("基準日  " + today.ToString("yyyy/MM/dd"),Blue,Sky)),
            Pad(Row("auto auto auto * auto",Txt("完了日",13,Muted,true),Pad(from,l:10,r:7),
                Txt("以降　　　案件ID",13,Muted,true),Pad(filter,l:10,r:12),refresh),t:12),
            Pad(Txt("案件IDはカンマ区切り。空欄は取得済みの全案件です。同じ種類の案件を選んでください。",12,Muted,false,true),t:7),
            changed),16,13),b:12));
        screen.Children.Add(panel);
        CalibrationResult result;
        decimal[]? rates;
        WbsPhase[] stages;
        try
        {
            stages = draft.Phases();
            result = CalibrationStudy.CalculateFrom(Data,draft,ConnectionSettings.ParseDate(calibrationSince),calibrationProjects);
            rates = result.Shares.Length == 0 ? null : CalibrationStudy.Rates(draft,result);
        }
        catch (Exception ex)
        {
            panel.Children.Add(Id(Message("集計できません。 " + ex.Message,true),"calibrationError"));
            return screen;
        }

        var info = Txt("",13,Muted,true,true);
        var options = new List<(CheckBox Toggle,FactorAdvice Advice)>();
        var share = Id(new CheckBox { IsChecked = rates != null && stages.Where((s,i) => rates[i] != s.Percent).Any(),
            Content = Txt("工程配分を適用",13,Ink,true), IsEnabled = rates != null },"useRates");
        void Export()
        {
            var dialog = new SaveFileDialog { FileName = "実績補正.csv", Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            try { WriteCsv(dialog.FileName,CalibrationStudy.Csv(result,Names)); info.Text = "補正候補をCSVに保存しました。"; }
            catch (Exception) { info.Text = "CSVを保存できませんでした。保存先を確認してください。"; }
        }
        var apply = Id(Btn("選択した補正を適用",() => { },true,"check"),"applyCalibration");
        var held = WbsOutput.Hold(Data,draft.ProjectId);
        void Enable()
        {
            int n = options.Count(o => o.Toggle.IsChecked == true);
            info.Text = $"係数 {n}件　工程配分 " + (share.IsChecked == true ? "適用" : "維持");
            apply.IsEnabled = held == null && (n > 0 || share.IsChecked == true);
        }
        void Monitor(CheckBox box)
        {
            box.Checked += (_,_) => Enable();
            box.Unchecked += (_,_) => Enable();
        }
        Monitor(share);
        apply.Click += (_,_) =>
        {
            if (!apply.IsEnabled || !panel.IsEnabled || !ReferenceEquals(source,Data.Normal) || !calibrationOpen) return;
            var picked = options.Where(o => o.Toggle.IsChecked == true).Select(o => o.Advice).ToArray();
            try
            {
                CalibrationStudy.Apply(Data,draft,result,picked,share.IsChecked == true);
                if (picked.Length != 0) dirty = true;
                calibrationOpen = false;
                wbsConfirm = false;
                wbsPreview = null;
                Tell($"係数 {picked.Length}件を適用し、工程配分を" + (share.IsChecked == true ? "更新" : "維持") +
                    "しました。WBSを再生成して工数と日程を確認してください。");
            }
            catch (Exception ex) { info.Text = "適用できません。 " + ex.Message; }
        };

        static string Factor(decimal? value) => value?.ToString("0.##",CultureInfo.InvariantCulture) ?? "—";
        var names = stages.GroupBy(s => s.Skill).ToDictionary(g => g.Key,g => string.Join("・",g.Select(p => p.Name)));
        var staff = InputPlan.Workers.ToDictionary(w => w.Id);
        var factors = Col(Pad(Row("* auto",Flow(Txt("担当者別の能力係数",16,Ink,true),
            Pad(Chip($"有効実績 {result.UsedTickets}件　除外 {result.SkippedTickets}件",Blue,Sky),l:12)),
            Id(Btn("候補 CSV",Export,false,"download"),"calibrationCsv")),16,10,16,10));
        const string cols = "50 1.28* 1.22* .85* .75* .75* .68* .72* 1.25*";
        factors.Children.Add(Heading(cols,"適用","担当者","工程","件／案件","標準","実績","現在","推定","判定"));
        foreach (var a in result.Factors)
        {
            bool skilled = staff[a.WorkerId].Skills.Contains(a.Skill);
            var check = Id(new CheckBox
            {
                IsEnabled = a.Proposed != null && (a.Current != a.Proposed || !skilled),
                IsChecked = skilled && a.Proposed != null && a.Current != a.Proposed,
                VerticalAlignment = VerticalAlignment.Center
            },"useFactor" + options.Count);
            AutomationProperties.SetName(check,$"{Names.Worker(a.WorkerId)}の{a.Skill}の係数を適用");
            options.Add((check,a));
            Monitor(check);
            factors.Children.Add(Strip(Row(cols,check,Txt($"{Names.Worker(a.WorkerId)}  #{a.WorkerId}",13,Ink,true,true),
                Txt(names[a.Skill],13,Ink,false,true),Txt($"{a.Tickets} ／ {a.Projects}",13),
                Txt(H(a.Standard),13),Txt(H(a.Actual),13),Txt(Factor(a.Current),13,Muted),
                Txt(Factor(a.Proposed),14,Teal,true),Txt(a.Reason,12,a.Proposed == null || !skilled ? Ochre : Muted,true,true)),White,8));
            factors.Children.Add(Rule());
        }
        if (result.Factors.Length == 0)
            factors.Children.Add(Pad(Txt("対象の完了実績がありません。同期した案件、期間、工程コード、個人IDと実績の閲覧範囲を確認してください。",13,Ochre,false,true),16,12,16,4));
        factors.Children.Add(Pad(Txt("本人実績 ÷ 標準人時の中央値を使用。3件かつ2案件以上で、0.5～2.0を採用候補とします。件数と工数は標準がある実績のみです。",12,Muted,false,true),16,8,16,5));
        if (result.Exclusions.Count > 0)
            factors.Children.Add(Pad(Txt("除外内訳　" + string.Join("　",result.Exclusions.Select(p => $"{p.Key} {p.Value}件")),12,Muted,false,true),16,2,16,6));
        if (Data.Remote is { StandardFieldId: null } || result.Factors.Any(f => f.Tickets == 0))
            factors.Children.Add(Pad(Txt("標準工数の取得先と入力を確認してください。補正済みの予定時間は標準に転用しません。",12,Ochre,true,true),16,2,16,6));
        if (options.Any(o => o.Toggle.IsEnabled && !staff[o.Advice.WorkerId].Skills.Contains(o.Advice.Skill)))
            factors.Children.Add(Pad(Txt("「担当可否を確認」の行を選ぶと、その人を当該工程の担当候補に追加します。",12,Ochre,true,true),16,2,16,8));
        panel.Children.Add(Pad(Card(factors,0,4),b:12));

        var shares = Col(Pad(Row("* auto",Flow(Txt("工程の配分率",16,Ink,true),
            Pad(Chip($"対象 {result.CompleteProjects} / {result.ConsideredProjects} 案件"),l:12)),share),16,11,16,11));
        if (rates == null)
            shares.Children.Add(Pad(Txt("配分は維持します。異なる工程コードが2種類以上あり、工程構成が一致し、全工程の完了実績と係数がそろう案件が3件必要です。",13,Ochre,false,true),16,5,16,12));
        else
        {
            const string dist = "1.35* .8* .8* .8* 2*";
            shares.Children.Add(Heading(dist,"工程","現在","推定","差分","推定配分率"));
            for (int i=0; i<rates.Length; i++)
            {
                decimal rate = rates[i], diff = rate-stages[i].Percent;
                var bar = new Grid();
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)rate,GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)(100-rate),GridUnitType.Star) });
                bar.Children.Add(Box(null,Teal,4));
                var track = Box(bar,"#EBF1F5",4); track.Height = 8;
                shares.Children.Add(Strip(Row(dist,Txt(stages[i].Name,13,Ink,true,true),
                    Txt($"{stages[i].Percent:0.##}%",13,Muted),Txt($"{rate:0.##}%",14,Teal,true),
                    Txt($"{diff:+0.##;-0.##;±0} pt",12,Muted),track),White,5));
            }
            shares.Children.Add(Pad(Txt("各案件の実績を推定係数で割り戻し、案件ごとの工程比率を均等に平均。推定がない場合は設定済みの係数を使用します。",12,Muted,false,true),16,7,16,9));
        }
        panel.Children.Add(Pad(Card(shares,0,0),b:12));
        if (held != null) panel.Children.Add(Pad(Message(held,true),b:8));
        panel.Children.Add(Pad(Txt("係数は能力・勤務設定、配分は編集中のWBSに適用します。工程ごとの手入力係数は優先されます。Redmineへの送信はありません。",12,Muted,false,true),b:9));
        panel.Children.Add(Row("* auto",info,apply));
        Enable();
        return screen;
    }
}
