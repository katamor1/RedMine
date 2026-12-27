using System.IO;
using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Planning.Desktop;

// Exercises the actual WPF visual tree without opening file dialogs or using the clipboard.
internal static class UiChecks
{
    internal static async Task Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var simulated = new WriteFixture();
        var shell = new Shell
        {
            WriteTestHandler = simulated.Create,
            WriteTestFolder = Path.Combine(directory, "simulation-" + Guid.NewGuid().ToString("N"))
        };
        var log = new List<string>();
        void Layout(int width = 1280, int height = 880)
        {
            shell.Width = width; shell.Height = height;
            shell.Measure(new Size(width, height));
            shell.Arrange(new Rect(0, 0, width, height));
            shell.UpdateLayout();
        }
        void Draw(string name, int width = 1280, int height = 880)
        {
            Layout(width, height);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(shell);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(directory, name + ".png"));
            encoder.Save(file);
        }
        static IEnumerable<DependencyObject> Tree(DependencyObject item)
        {
            yield return item;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
                foreach (var child in Tree(VisualTreeHelper.GetChild(item, i))) yield return child;
        }
        T Find<T>(string id) where T : FrameworkElement =>
            Tree(shell).OfType<T>().FirstOrDefault(e => AutomationProperties.GetAutomationId(e) == id)
            ?? throw new InvalidOperationException($"Control missing: {id}");
        void Click(string id)
        {
            var button = Find<Button>(id);
            if (!button.IsEnabled) throw new InvalidOperationException($"Control disabled: {id}");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            Layout();
        }
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            log.Add("OK   " + message);
        }
        Draw("overview");
        Click("openDaily"); Draw("daily-sample",1280,910);
        Check(Find<Button>("dailyWork101").IsEnabled && !Find<Button>("saveDaily").IsEnabled,
            "例題では日次の残工数変更から工程を開けて、実記録としては保存不可");
        Click("dailyWork101");
        Check(Find<TextBox>("remaining").Text == "24", "日次の変更行から選択した実装の残工数を確認");
        Click("nav0");
        Check(shell.Data.Normal.Projects["A"].Finish == Day(10) && shell.Data.Normal.Works[101].Agreed?.Shortage == 4, "Aの遅延と4時間不足");
        Click("projectA"); Draw("gantt");
        Check(Find<TextBox>("remaining").Text == "24", "案件から残り時間を確認");
        Click("compare"); Click("case1"); Click("output");
        Check(Find<TextBlock>("reply").Text.Contains("余裕がなくなります"), "S1 → S2 → S4 → S5 で別案件の余裕消失を確認");
        Find<ComboBox>("scenario").SelectedIndex = 0;
        Layout();
        Click("nav2"); Click("person1d4"); Draw("people", 1280, 1050);
        Check(Find<Button>("person15d4").IsEnabled, "15名の稼働予定");
        Click("nav3");
        for (int i = 0; i < shell.Data.Scenarios.Count; i++)
        {
            Click("case" + i);
            Click("output");
            var content = Find<TextBlock>("reply").Text;
            Check(content.Contains("2027年2月3日") && (i is not (2 or 3 or 4) || content.Contains("承認")),
                shell.Data.Selected.Name + "の回答・承認条件");
            Click("nav3");
        }
        Click("case1"); Draw("comparison");
        Check(shell.Data.Selected.Result.Projects["A"].Finish == Day(9), "予約移動で納期を回復");
        Click("output"); Draw("report");
        var report = new Report(shell.Data.Plan, shell.Data.Normal, shell.Data.Selected.Result, shell.Data.Selected.Name);
        Check(Find<TextBlock>("reply").Text == report.Reply && report.Comparison.Transfers.Single().WorkId == 201,
            "Bだけを転記し、回答案は計算結果と一致");
        foreach (var (name, data) in new[] { ("影響一覧", report.ImpactCsv()), ("転記一覧", report.TransferCsv()), ("作業時間帯", report.AllocationCsv()) })
        {
            Find<Button>(name);
            string path = Path.Combine(directory, name + ".csv");
            Shell.WriteCsv(path, data);
            Check(File.ReadAllText(path) == data && File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 239, 187, 191 }), name + " CSV");
        }
        Click("nav2"); Click("person1d9");
        Check(Tree(shell).OfType<TextBlock>().Any(t => t.Text.Contains("移動後の指定予約")), "移動した予約の区分");
        Click("nav3"); Click("duplicate"); Draw("editor");
        Find<TextBox>("newName").Text = "予約変更の再試算";
        Find<TextBox>("moveBValue").Text = "29"; Click("addScenario");
        Check(shell.Data.Scenarios.Count == 7 && Find<TextBox>("newName").Text == "予約変更の再試算", "日付エラー時に未確定の編集内容を維持");
        Find<TextBox>("moveBValue").Text = "9";
        Find<CheckBox>("request").IsChecked = true;
        Click("addScenario");
        Check(!shell.Data.Selected.Preset && shell.Data.Compare().Transfers.Single().WorkId == 201 &&
            shell.Data.Selected.Result.Projects["A"].RequestedLateDays == 1, "仮案の複製・希望日の追加と再計算");
        var save = Path.Combine(directory, "試算.json");
        shell.Data.Save(save);
        shell.SwitchTo(Workspace.Load(save)); Layout();
        Check(shell.Data.Selected.Name == "予約変更の再試算", "試算の保存・復元");
        Click("nav1"); Draw("changed-gantt");
        Check(Tree(shell).OfType<TextBlock>().Any(t => t.Text.Contains("希望日から逆算")), "比較案の希望日別の不足を表示");
        Find<TextBox>("remaining").Text = "14"; Click("applyRemaining");
        Check(shell.Data.Normal.Works[101].Effort.Remaining == 14 && shell.Data.Previous?.Works[101].Effort.Remaining == 24 &&
            shell.Data.Scenarios.All(s => s.Result.Basis == shell.Data.Normal.Basis), "残り時間変更時の旧版分離と全案の更新");
        Click("nav3");
        Check(Find<TextBlock>("history").Text.Contains("使用できません") &&
            shell.Data.PreviousSelection?.Result.Works[101].Effort.Remaining == 24, "前回選択した変更案を参照専用で表示");
        Click("nav2"); Click("person1d3"); Click("toggleLeave");
        Check(!shell.Data.Normal.Allocations.Any(a => a.WorkerId == 1 && a.Period.Day == Day(3)), "休暇を除外");
        Click("toggleLeave");
        Click("nav5"); Draw("settings");
        Find<TextBox>("extraLimit").Text = "0"; Click("applySettings");
        Click("nav3"); Click("case2");
        Check(!Find<Button>("output").IsEnabled, "追加勤務上限超過で出力不可");
        Click("nav1");
        Check(Tree(shell).OfType<TextBlock>().Any(t => t.Text.Contains("通常勤務の予測を表示")), "無効な変更のガントを通常勤務と区別");
        Click("nav4"); Find<TextBlock>("blocked");
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "copy"), "保留時の回答コピーを抑止");
        shell.SwitchTo(new Workspace()); Layout();
        Click("nav5"); Click("urgent"); Click("compare"); Click("case1");
        Check(shell.Data.Selected.Result.Projects["X"].Finish == Day(9), "割り込みでXが2/9に遅延");
        Click("case2"); Draw("urgent");
        Check(shell.Data.Selected.Result.Projects["X"].Finish == Day(8), "レビュー代行で2/8に回復");
        Click("output"); Find<TextBlock>("reply");
        shell.SwitchTo(new Workspace()); Layout(); Draw("compact", 944, 580);
        for (int i = 1; i <= 5; i++)
        {
            Click("nav" + i);
            Layout(944, 580);
            Check(Find<Button>("nav" + i).ActualWidth > 0, "最小サイズの画面遷移 S" + (i + 1));
        }
        Click("nav6");
        var settings = RedmineFixture.Settings;
        Find<TextBox>("server").Text = settings.Address;
        Find<TextBox>("projectIds").Text = settings.Projects;
        Find<TextBox>("members").Text = settings.Members;
        Find<TextBox>("deadlines").Text = settings.Deadlines;
        var confirmed = Find<CheckBox>("confirmed");
        confirmed.IsChecked = true;
        confirmed.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, confirmed));
        Draw("redmine");
        Check(Find<Button>("loadConnection").IsEnabled && Find<Button>("saveConnection").IsEnabled, "同期設定の保存・読込を表示");
        settings.SaveProfile(Path.Combine(directory,"sample.connection.json"));
        await shell.SynchronizeAsync("test-key", new RedmineFixture(), RedmineFixture.At);
        Draw("remote-overview");
        Check(shell.Data.Remote != null && shell.Data.Normal.Projects["12"].Finish == Day(5), "Redmine形式の取得・配置・完了日");
        Click("project12");
        Check(Find<TextBox>("remaining").Text == "12" && Tree(shell).OfType<TextBlock>().Any(t => t.Text.Contains("在庫引当の実装")),
            "IDが同じサンプルを混ぜず取得した件名と残りを表示");
        Click("nav2"); Check(Find<Button>("person1d3").IsEnabled, "実担当IDの稼働予定");
        Click("nav5"); Draw("remote-diagnostics");
        Click("nav3"); Click("duplicate");
        Find<TextBox>("trialHours").Text = "6"; Click("addScenario"); Click("output");
        Check(Find<TextBlock>("reply").Text.Contains("在庫引当の改修") && shell.Data.Selected.Result.Projects["12"].Finish == Day(4),
            "実チケットの仮案を再計算し回答へ反映");
        await shell.SynchronizeAsync("test-key", new RedmineFixture(denyTime: true), RedmineFixture.At);
        Layout();
        Check(Find<Border>("syncFailure").Child is TextBlock warning && warning.Text.Contains("参照専用") && shell.Data.Stale, "権限不足で前回版を参照専用に変更");
        Click("nav4"); Find<TextBlock>("blocked");
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "転記一覧"), "失敗後の転記出力を停止");
        Click("nav13");
        Check(Find<Border>("deliveryHold").Child is TextBlock && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b) == "runDelivery"), "同期失敗後は納期試算も停止");
        await shell.SynchronizeAsync("test-key", new RedmineFixture(), RedmineFixture.At);
        Layout();
        Check(shell.Data.Normal.Basis.Snapshot == 2 && !shell.Data.Stale && shell.Data.Scenarios.Count == 1, "再取得に成功し旧案を現行から分離");
        shell.SwitchTo(TrialFixture.Load(false)); Layout(); Click("nav7");
        Check(Find<Button>("saveTrial").IsEnabled && shell.Data.Plan.Workers.Length == 15, "架空15名の試験記録を作成可能");
        Draw("trial-input");
        var before = Trial.Capture(shell.Data);
        shell.SwitchTo(TrialFixture.Load(true)); Layout(); Click("nav7");
        var after = Trial.Capture(shell.Data);
        var result = Trial.Compare(before, after);
        Check(result.Length == 3 && result.Count(r => r.Actual.HasValue) == 2 && result.Count(r => r.Missed == true) == 1,
            "架空3案件のうち完了2件を比較、未完了1件を除外、見逃し1件を検出");
        Find<ContentControl>("trialOutput").Content = Col(Message("自動検証用の架空データです。実案件の精度評価には使用できません。", true),
            shell.TrialResults(before, after));
        Draw("trial-comparison", 1280, 1050);
        Check(Find<Button>("trialCsv").IsEnabled, "照合結果から案件別CSVを出力可能");
        Shell.WriteCsv(Path.Combine(directory, "架空データ精度照合.csv"), Trial.Csv(before, after));
        shell.SwitchTo(new Workspace()); Layout(); Click("nav7");
        Check(!Find<Button>("matchTrial").IsEnabled, "サンプルは今回実績に使用不可");
        Draw("trial-compact", 944, 580);
        Click("nav8"); Draw("staffing", 1280, 1100);
        Find<TextBox>("capacityOffers").Text = "2027-02-05 09:00-10:00 承認済";
        Click("applyCapacity");
        Check(Find<TextBlock>("capacityError").Text.Length > 0 && shell.Data.Plan.Workers[0].Offers == null,
            "通常勤務と重なる候補を適用せず編集内容を維持");
        Find<TextBox>("capacityFactor0").Text = "1.1";
        Find<TextBox>("capacityLeave").Text = "2027-02-05 13:00-14:00";
        Find<TextBox>("capacityOffers").Text = "2027-02-06 09:00-12:00 13:00-14:00 未承認 2027-02-08";
        Click("applyCapacity");
        var profile = shell.Data.Plan.Workers.Single(w => w.Id == 1);
        Check(profile.Factors?["dev"] == 1.1m && profile.Offers?.Single().DayOff == Day(8) &&
            profile.Unavailable?.Single().Hours == 1, "担当係数・部分不在・土曜候補・振替日の適用");
        Draw("staffing-applied", 1280, 1150);
        Click("nav2");
        Check(Find<Button>("person1d5").ToolTip.ToString()!.Contains("通常 5h"), "部分休の1hだけ通常勤務枠から差し引く");
        Click("nav10"); Draw("portfolio", 1320, 1100);
        Click("portfolioNext"); Click("portfolioToday");
        Find<ComboBox>("portfolioProject").SelectedIndex = 1; Layout();
        Check(Find<Button>("portfolioWork101").IsEnabled, "案件横断ガントで案件・週を切り替え");
        Click("portfolioWork101"); Find<TextBox>("remaining");
        shell.SwitchTo(new Workspace()); Layout(); Click("nav9");
        Click("runSearch"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("searchSummary").Text.Contains("納期内"), "通常勤務で予約移動の候補を計算");
        Draw("replan", 1280, 1000);
        Click("applyRank");
        Check(shell.Data.Selected.Result.Projects["A"].Finish == Day(9), "選択した候補を比較案として再計算");
        Click("nav10"); Draw("portfolio-selected", 1280, 1080);
        Click("portfolioDay1_20270203");
        Check(Find<Button>("person1d3").IsEnabled, "横断ガントの負荷から日別割当を表示");
        Click("nav9");
        Find<CheckBox>("includeRush").IsChecked = true;
        Find<TextBox>("rushTitle").Text = "顧客画面の復旧";
        Find<TextBox>("rushHours").Text = "-1";
        Click("runSearch"); await shell.SearchTask;
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "applyRank"),
            "割り込みの入力不備で古い候補を使わない");
        Find<TextBox>("rushHours").Text = "2";
        Click("runSearch"); await shell.SearchTask; Layout();
        Draw("interruption", 1280, 1100);
        Click("deliveryFromSearch");
        Check(Find<ComboBox>("deliveryProject").Items.Count == 3,"割り込み受入後の3案件を納期の試算へ引き継ぎ");
        Click("runDelivery"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("deliveryReply").Text.Contains("顧客画面の復旧") &&
            Find<TextBlock>("deliveryReply").Text.Contains("割り込み前"), "割り込み前と対策なしの完了日を明記");
        Draw("delivery-rush",1280,1060);
        Click("deliveryRemoveRush");
        Check(Find<ComboBox>("deliveryProject").Items.Count == 2, "割り込み解除と同時に回答と対象を更新");
        Click("nav9");
        Click("applyRank");
        Check(shell.Data.Selected.Result.Changes.OfType<Insert>().Count() == 1 &&
            shell.Data.Normal.Projects.Count == 2, "割り込みを通常勤務から分離");
        Click("nav10"); Draw("portfolio-compact", 944, 580);
        Click("nav4");
        Check(Find<TextBlock>("reply").Text.Contains("顧客画面の復旧") &&
            !shell.Data.CreateReport().Comparison.Transfers.Any(t => t.WorkId == 1000000),
            "割り込み名を回答へ反映し転記対象から除外");
        Click("nav3"); Click("duplicate");
        Check(Find<TextBox>("rushTitle").Text == "顧客画面の復旧", "自動候補は割り込み内容を保った再計画画面で見直す");
        int initialCount = shell.Data.Scenarios.Count;
        Click("applyRank");
        Check(shell.Data.Scenarios.Count == initialCount, "同じ検索結果から比較案を重複登録しない");
        Click("nav8");
        Find<TextBox>("capacityLeave").Text = "2027-02-04 13:00-14:00";
        Click("applyCapacity"); Click("nav9");
        Check(Find<TextBox>("rushTitle").Text == "顧客画面の復旧" &&
              !Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "applyRank"),
              "勤務変更後は仮案件入力を維持し、前回の検索結果を無効化");
        shell.SwitchTo(new Workspace()); Layout(); Click("nav8");
        Find<TextBox>("capacityOffers").Text = "2027-02-03 16:00-18:00 未承認\n2027-02-05 16:00-18:00 未承認";
        Find<TextBox>("capacityLimit").Text = "4";
        Click("applyCapacity");
        WorkforceFile.Save(shell.Data, Path.Combine(directory, "sample.staff.json"));
        Click("nav9"); Click("runSearch"); await shell.SearchTask; Layout();
        Click("rank1"); Draw("replan-overtime", 1280, 1000);
        Click("applyRank");
        Check(shell.Data.Selected.FromSearch && shell.Data.Selected.Result.ExtraHours == 4 &&
              shell.Data.Compare().Conditions.Length > 0, "登録した2枠の残業案を条件付きで比較");
        shell.Data.Save(Path.Combine(directory, "sample.replan.json"));
        Click("nav8");
        Find<TextBox>("capacityOffers").Text = "";
        Click("applyCapacity"); Click("nav3");
        Check(!Find<Button>("output").IsEnabled, "候補枠を取り消した案の出力を停止");
        shell.SwitchTo(new Workspace()); Layout();
        await shell.SynchronizeAsync("test-key", new RedmineFixture(), RedmineFixture.At);
        Layout();
        Click("nav8"); Draw("staffing-remote", 1120, 1040);
        Click("nav9"); Click("runSearch"); await shell.SearchTask; Layout();
        Check(Find<Button>("applyRank").IsEnabled && shell.Data.Remote != null, "Redmine取込後の再計画と勤務設定");
        Click("nav10"); Draw("portfolio-remote", 1280, 890);
        shell.SwitchTo(new Workspace()); Layout(); Click("nav3"); Click("case1"); Click("output"); Click("openWrite");
        Click("writeAll"); Draw("write-sample", 1260, 870); Click("reviewWrite");
        Check(!Tree(shell).OfType<PasswordBox>().Any() && simulated.PutCount == 0,
            "サンプルは反映前の確認だけで送信経路なし");
        await shell.SynchronizeAsync("test-key", simulated.Create(), RedmineFixture.At); Layout();
        shell.Data.Add("テスト日程を翌週に変更", new Move(102, [Slot(8,9,12),Slot(8,13,14)]));
        Click("nav11");
        Check(!Find<Button>("reviewWrite").IsEnabled, "反映項目はすべて未選択で開始");
        var startOnly = Find<CheckBox>("pick102_1");
        startOnly.IsChecked = true;
        startOnly.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, startOnly));
        Click("reviewWrite");
        Check(Find<TextBlock>("writeError").Text.Length != 0 && simulated.PutCount == 0,
            "部分選択による開始日と期日の逆転を送信前に検出");
        Click("writeAll"); Draw("write-select", 1280, 860);
        Click("reviewWrite"); Draw("write-review", 1280, 900);
        Check(!Find<Button>("submitWrite").IsEnabled && simulated.PutCount == 0, "最終確認だけでは送信しない");
        async Task Submit()
        {
            Find<CheckBox>("writeConsent").IsChecked = true;
            Check(!Find<Button>("submitWrite").IsEnabled, "専用キーを入力するまで実行不可");
            Find<PasswordBox>("writeKey").Password = "test-key";
            Click("submitWrite"); await shell.WriteTask; Layout();
        }
        await Submit();
        Check(simulated.PutCount == 1 && shell.Data.Stale && !Find<Button>("reviewUndo").IsEnabled,
            "選択した2項目のみ模擬送信し、再同期まで復旧を禁止");
        Click("nav12");
        Check(!Find<Button>("saveDaily").IsEnabled && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b) == "dailyCsv"), "反映直後は再同期まで日次記録とCSVを停止");
        await shell.SynchronizeAsync("test-key", simulated.Create(), RedmineFixture.At.AddMinutes(1)); Layout();
        Click("nav12"); Click("matchDaily"); Draw("daily-match",1280,880);
        Check(Find<Button>("dailyWork102").IsEnabled && Tree(shell).OfType<TextBlock>().Any(t => t.Text.Contains("1 / 1 件一致")),
            "再同期後に前回の選択案と実際の開始日・期日を照合");
        Click("nav11"); Click("historyTab"); Draw("write-history", 1280, 860);
        Check(Find<Button>("reviewUndo").IsEnabled && shell.Data.Plan.Works.Single(w => w.Id == 102).Due == Day(8),
            "再同期した登録値と保存済み履歴を照合して復旧可能");
        Click("reviewUndo"); Draw("write-undo", 1040, 820);
        await Submit();
        Check(simulated.PutCount == 2 && shell.Data.Stale, "同じチケットを模擬復旧");
        await shell.SynchronizeAsync("test-key", simulated.Create(), RedmineFixture.At); Layout();
        Click("nav11"); Click("historyTab"); Draw("write-restored", 944, 580);
        Check(!Find<Button>("reviewUndo").IsEnabled && shell.Data.Plan.Works.Single(w => w.Id == 102).Due == Day(5),
            "元の期日を再取得し二重復旧を禁止");
        var early = DailyRecord.Capture(TrialFixture.Load(false));
        shell.SwitchTo(TrialFixture.Load(true)); Layout();
        Click("nav12");
        Check(Find<Button>("saveDaily").IsEnabled && Find<Button>("loadDaily").IsEnabled, "初回同期から日次記録を保存可能");
        shell.UseDailyFiles(early,null); shell.Go(12); Layout(); Draw("daily-review",1280,1060);
        Check(Find<Button>("dailyProject31").IsEnabled && Find<Button>("dailyProject32").IsEnabled &&
            Find<Button>("dailyProject33").IsEnabled, "15名・3案件の日次比較");
        Find<ComboBox>("dailyStaff").SelectedIndex = 1; Layout();
        Check(Find<Button>("dailyProject31").IsEnabled && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b) == "dailyProject32"),"担当者で案件と明細を絞り込み");
        shell.UseDailyFiles(early,DailyRecord.Capture(shell.Data)); shell.Go(12); Layout();
        Click("dailyProject32"); Draw("daily-files",944,680);
        Check(Tree(shell).OfType<TextBlock>().Any(t => t.Text == "保存済みの日次記録") &&
            !Tree(shell).OfType<TextBlock>().Any(t => t.Text == "同期設定"), "記録間の比較は同期中のデータと区別して表示");
        Check(!Find<Button>("saveDaily").IsEnabled && Find<Button>("dailyCsv").IsEnabled &&
            !Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b).StartsWith("dailyWork")),
            "ファイル比較中は別の案件のチケットを開かずCSVだけ出力可能");
        var delivery = new Workspace();
        delivery.Revise(DeliveryExample());
        var sample = Path.Combine(directory, "sample.delivery.replan.json");
        delivery.Save(sample);
        shell.SwitchTo(Workspace.Load(sample)); Layout();
        Click("nav13");
        Find<TextBox>("deliveryRequested").Text = "2027-02-09";
        Click("runDelivery"); await shell.SearchTask; Layout();
        var forecast = DeliveryStudy.Calculate(shell.Data.Plan,"A",requested:Day(9));
        Check(Find<TextBlock>("deliveryReply").Text.Contains("希望日内") &&
            Find<Button>("deliveryCsv").IsEnabled,"希望日を入力して期間内の回答を表示");
        Click("deliveryRow" + Array.FindIndex(forecast.Rows,r => r.Mode == DeliveryMode.Substitute));
        Check(Find<TextBlock>("deliveryReply").Text.Contains("5時間") && shell.Data.Selected.Result == shell.Data.Normal,
            "未着手の代行を選び、試算段階では現行案を変更しない");
        Draw("delivery",1280,1000);
        Click("deliveryRow" + Array.FindIndex(forecast.Rows,r => r.Mode == DeliveryMode.Holiday));
        Check(Find<TextBlock>("deliveryReply").Text.Contains("追加勤務の承認が必要") &&
            Find<TextBlock>("deliveryReply").Text.Contains("休日勤務"),"休日勤務の承認条件を回答に表示");
        Draw("delivery-holiday", 944,1050);
        Click("deliveryApply");
        Check(shell.Data.Selected.FromSearch && shell.Data.Selected.Result.ExtraHours == 4 &&
            shell.Data.Selected.Result.Changes.OfType<RequestDate>().Single().Target == Day(9) &&
            Find<TextBlock>("reply").Text.Contains("承認"),"希望日と追加勤務を比較案に保持して出力へ");
        var count = shell.Data.Scenarios.Count;
        Click("nav13"); Click("deliveryApply");
        Check(shell.Data.Scenarios.Count == count,"同じ試算から比較案を重複作成しない");
        Click("deliveryFromReport");
        Find<TextBox>("deliveryRequested").Text = "2027-02-01";
        Click("runDelivery"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("deliveryMessage").Text.Contains("基準日以降"), "過去の希望日では回答を保留");
        Find<ComboBox>("deliveryProject").SelectedIndex = 1;
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "deliveryCopy") &&
            Find<TextBox>("deliveryRequested").Text == "", "対象変更時は以前の希望日と回答を破棄");
        Click("runDelivery"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("deliveryReply").Text.Contains("月次帳票"),"案件を切り替えて回答を再計算");
        shell.Data.Revise(shell.Data.Plan); Click("nav13");
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b) == "deliveryCsv"),
            "入力版を変更した後は試算結果の出力を停止");
        shell.SwitchTo(new Workspace()); Layout(); Click("nav14");
        Check(Find<TextBlock>("wbsPercent").Text.Contains("100%"),"標準の5工程で配分合計100%");
        Click("wbsAdd"); Find<TextBox>("wbsName6");
        Click("wbsRemove");
        Find<TextBox>("wbsRatio1").Text="12";
        Click("generateWbs"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("wbsMessage").Text.Contains("100%"),"配分率の入力エラーを表示");
        Find<TextBox>("wbsRatio1").Text="10";
        Find<ComboBox>("wbsUnit").SelectedIndex=1;
        Find<TextBox>("wbsAmount").Text="0.5";
        Check(Find<TextBlock>("wbsTotal").Text.Contains("80"),"0.5人月と160人時の換算で80人時");
        Draw("wbs-form",1280,930);
        Click("generateWbs"); await shell.SearchTask; Layout();
        Check(Find<Button>("wbsCsv").IsEnabled && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b) == "reviewWbs"),"サンプルはWBS生成とCSVまでで作成要求を送信しない");
        Draw("wbs-preview",1280,1040);
        Click("editWbs");
        Check(Find<TextBox>("wbsAmount").Text=="0.5","入力に戻っても標準見積を維持");
        var wbsExample = new Workspace();
        wbsExample.Revise(WbsExample());
        var wbsSample = Path.Combine(directory,"sample.wbs.replan.json");
        wbsExample.Save(wbsSample);
        var template = Path.Combine(directory,"sample.wbs.json");
        var sampleDraft = WbsDraft.Create(wbsExample);
        sampleDraft.SaveTemplate(template);
        sampleDraft.LoadTemplate(template);
        var autoWbs = Wbs.Generate(WbsDraft.Input(wbsExample),sampleDraft.Read());
        Shell.WriteCsv(Path.Combine(directory,"sample-wbs.csv"),WbsOutput.Csv(autoWbs,wbsExample.Names));
        shell.SwitchTo(Workspace.Load(wbsSample)); Layout(); Click("nav14");
        Check(Find<ComboBox>("wbsWorker1").SelectedIndex==0 && Find<ComboBox>("wbsWorker5").SelectedIndex==0,
            "係数のある例題で全工程の担当を自動選択");
        Click("generateWbs"); await shell.SearchTask; Layout();
        Check(Find<Border>("wbsLine5").IsEnabled && autoWbs.Lines.Length == 5,"工程テンプレートから5工程を再生成");
        Draw("wbs-auto",1280,1020);

        var parallelTemplate = Path.Combine(directory,"parallel.wbs.json");
        sampleDraft.Rows[2].Name="画面実装";
        sampleDraft.Rows[2].Percent="20";
        sampleDraft.Rows.Insert(3,new WbsDraft.Row { Name="連携実装", Percent="20", Skill="dev", Previous="2" });
        sampleDraft.Rows[4].Previous="3,4";
        sampleDraft.Rows[5].Previous="5";
        sampleDraft.SaveTemplate(parallelTemplate);
        sampleDraft.LoadTemplate(parallelTemplate);
        sampleDraft.Months=true;
        sampleDraft.Amount="5";
        var parallel = Wbs.Generate(WbsDraft.Input(wbsExample),sampleDraft.Read());
        var phases = parallel.Lines;
        Check(phases.Sum(p => p.Standard) == 800 && phases[2].WorkerId != phases[3].WorkerId &&
            phases[2].Start == phases[3].Start && phases[4].Start > phases[2].Due && phases[4].Start > phases[3].Due,
            "5人月の実装を2人で並行し、両方の完了後にテストを開始");
        Shell.WriteCsv(Path.Combine(directory,"parallel-wbs.csv"),WbsOutput.Csv(parallel,wbsExample.Names));

        var history = new Workspace();
        history.Revise(CalibrationExample());
        var historyFile = Path.Combine(directory,"sample.calibration.replan.json");
        history.Save(historyFile);
        shell.SwitchTo(Workspace.Load(historyFile)); Layout(); Click("nav14");
        var priorNormal = shell.Data.Normal;
        var initialDraft = WbsDraft.Create(shell.Data);
        var advice = CalibrationStudy.Calculate(shell.Data,initialDraft,new DateOnly(2026,2,3));
        Shell.WriteCsv(Path.Combine(directory,"sample-calibration.csv"),CalibrationStudy.Csv(advice,shell.Data.Names));
        Click("openCalibration");
        Check(Find<Button>("applyCalibration").IsEnabled && Find<CheckBox>("useRates").IsChecked==true &&
            Find<CheckBox>("useFactor0").IsEnabled==false && Find<CheckBox>("useFactor2").IsChecked==true,
            "実績から変更のある担当者と配分を選択し、同じ係数を維持");
        Draw("calibration",1280,1100);
        Find<TextBox>("calibrationProjects").Text="H1,H2";
        Check(!Find<Button>("applyCalibration").IsEnabled,"対象案件の変更後は再集計まで適用不可");
        Click("recalculateCalibration");
        Check(!Find<Button>("applyCalibration").IsEnabled && !Find<CheckBox>("useRates").IsEnabled,
            "実績2案件・各2工程では係数と配分を保留");
        Draw("calibration-held",1280,930);
        Find<TextBox>("calibrationSince").Text="2028-01-01";
        Click("recalculateCalibration");
        Check(Find<Border>("calibrationError").IsEnabled,"集計期間の未来日は入力エラー");
        Click("closeCalibration");
        Check(ReferenceEquals(priorNormal,shell.Data.Normal) && Find<TextBox>("wbsRatio3").Text=="40",
            "集計のみで能力設定とWBS配分を変更しない");
        Click("openCalibration");
        Find<TextBox>("calibrationSince").Text="2026-02-03";
        Find<TextBox>("calibrationProjects").Text="H1,H2,H3";
        Click("recalculateCalibration");
        Find<CheckBox>("useRates").IsChecked=false;
        Find<CheckBox>("useFactor1").IsChecked=false;
        Find<CheckBox>("useFactor2").IsChecked=false;
        Find<CheckBox>("useFactor3").IsChecked=false;
        Check(!Find<Button>("applyCalibration").IsEnabled,"補正を全て外すと適用不可");
        Find<CheckBox>("useFactor1").IsChecked=true;
        Find<CheckBox>("useFactor2").IsChecked=true;
        Find<CheckBox>("useFactor3").IsChecked=true;
        Find<CheckBox>("useRates").IsChecked=true;
        Click("applyCalibration");
        Check(shell.Data.Plan.Workers[1].Factors!["dev"]==0.8m && Find<TextBox>("wbsRatio3").Text=="35" &&
            Find<TextBox>("wbsRatio2").Text=="25" && shell.Data.Plan.Works[0].Estimate.Planned==36,
            "適用で係数と工程配分を変更して既存の予定時間を維持");
        Draw("calibration-applied",1280,980);
        for (int i=0;i<initialDraft.Rows.Count;i++)
            initialDraft.Rows[i].Percent=Find<TextBox>("wbsRatio"+(i+1)).Text;
        initialDraft.SaveTemplate(Path.Combine(directory,"calibrated.wbs.json"));
        var corrected = Wbs.Generate(WbsDraft.Input(shell.Data),initialDraft.Read());
        Shell.WriteCsv(Path.Combine(directory,"calibrated-wbs.csv"),WbsOutput.Csv(corrected,shell.Data.Names));
        Click("generateWbs"); await shell.SearchTask; Layout();
        Check(Find<Button>("wbsCsv").IsEnabled && corrected.Lines.Sum(p => p.Standard)==80 &&
            corrected.Lines.Sum(p => p.Planned)==75.75m,"実績補正後に標準80人時から予定75.75人時のWBSを再生成");
        Draw("calibration-wbs",1280,1050);
        Click("editWbs"); Click("openCalibration");
        Check(!Find<Button>("applyCalibration").IsEnabled,"再集計で同じ実績を二重に反映しない");

        var riskExample = new Workspace();
        riskExample.Revise(RiskExample());
        var riskFile = Path.Combine(directory,"sample.risk.replan.json");
        riskExample.Save(riskFile);
        shell.SwitchTo(Workspace.Load(riskFile)); Layout();
        var riskNormal = shell.Data.Normal;
        Click("nav15"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("riskLate").Text=="40%" && Find<TextBlock>("riskRequestLate").Text=="20%",
            "納期リスクは10案件から合意納期40％・希望日20％を自動算出");
        Check(Find<TextBlock>("riskMedian").Text=="2027/02/05" && Find<TextBlock>("riskAnswer").Text=="2027/02/08" &&
            Find<TextBlock>("riskUpper").Text=="2027/02/09","先行関係と週末を含むP50・P80・P90を確認");
        Check(Find<TextBlock>("riskReply").Text.Contains("4/10") && Find<Button>("riskCsv").IsEnabled,
            "回答案に超過件数を記載し、根拠CSVを出力可能");
        var riskResult = DeliveryRisk.Calculate(shell.Data.Plan,"C",new(2026,2,3));
        Shell.WriteCsv(Path.Combine(directory,"sample-risk.csv"),RiskStudy.Csv(riskResult,shell.Data.Names));
        Draw("risk",1280,1080);
        Find<TextBox>("riskHistory").Text="R01,R02,R03";
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b)=="riskCsv"),
            "過去案件の変更後に前回の超過率とCSVを破棄");
        Click("runRisk"); await shell.SearchTask; Layout();
        Check(Find<Border>("riskHold").IsEnabled && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b)=="riskCopy"),"履歴3案件は確率・回答案を保留");
        Draw("risk-held",1180,810);
        Find<TextBox>("riskHistory").Text="R06,R07,R08,R09,R10";
        Find<TextBox>("riskRequested").Text="";
        Click("runRisk"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("riskLate").Text=="80%" && Find<TextBlock>("riskRequestLate").Text=="—",
            "直近5案件では合意納期超過80％、希望日を消すと未設定");
        Find<TextBox>("riskSince").Text="2030-01-01";
        Click("runRisk"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("riskStatus").Text.Contains("基準日"),"履歴の開始日が未来なら試算しない");
        Click("nav14"); Click("generateWbs"); await shell.SearchTask; Layout();
        Click("wbsRisk"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("riskCount").Text.Contains("10案件") && Find<Button>("riskCopy").IsEnabled &&
            !Find<ComboBox>("riskProject").IsEnabled,"登録前のWBSから追加後の全工程と実績で再現");
        Draw("risk-wbs",1280,1180);
        Click("riskBack");
        Check(Find<Button>("wbsCsv").IsEnabled && ReferenceEquals(riskNormal,shell.Data.Normal),
            "リスク確認後も未登録のWBSと通常計画を維持");
        Click("nav13");
        var riskProject = Find<ComboBox>("deliveryProject");
        riskProject.SelectedIndex = Enumerable.Range(0,riskProject.Items.Count)
            .First(i => riskProject.Items[i].ToString()!.Contains("注文検索"));
        Click("runDelivery"); await shell.SearchTask; Layout(); Click("deliveryRow0");
        Click("deliveryRisk"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("riskLate").Text=="40%" && Find<TextBlock>("riskAnswer").Text=="2027/02/08",
            "納期試算の選択行を対象に同じリスクを再現");
        Draw("risk-delivery",1280,1080);
        Click("riskBack");
        Check(Find<Button>("deliveryCsv").IsEnabled && ReferenceEquals(riskNormal,shell.Data.Normal),
            "納期試算の比較を保持し、リスク計算で元データを変更しない");
        shell.Data.Invalidate(); Click("nav15");
        Check(Find<Border>("riskBlocked").IsEnabled,"参照専用になった取得結果からのリスク試算を停止");

        Click("nav16");
        Check(Find<Border>("rankingBlocked").IsEnabled,"参照専用の結果から自動選定を行わない");
        var rankingExample = new Workspace();
        rankingExample.Revise(RankingExample());
        var rankingFile = Path.Combine(directory,"sample.ranking.replan.json");
        rankingExample.Save(rankingFile);
        shell.SwitchTo(Workspace.Load(rankingFile)); Layout();
        var rankingNormal = shell.Data.Normal;
        var countBefore = shell.Data.Scenarios.Count;
        Click("nav16"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("rankingLate").Text=="40% → 30%" && Find<TextBlock>("rankingTitle").Text.Contains("#601"),
            "再計画の推奨は同日完了でも超過率を40%から30%に下げる代行を選ぶ");
        Check(Find<TextBlock>("rankingPending").Text.Contains("20%") && Find<Button>("rankingCsv").IsEnabled,
            "追加勤務の承認候補と比較CSVを表示");
        Check(Find<TextBlock>("rankingOthers").Text.Contains("基準 10例 → 選択案 10例") &&
            Find<TextBlock>("rankingOthers").Text.Contains("悪化など 0例"),"既存の他案件超過と、対策による悪化を区別");
        var ranked = RiskRanking.Calculate(shell.Data.Plan,"C",new(2026,2,3));
        Shell.WriteCsv(Path.Combine(directory,"sample-ranking.csv"),RankingStudy.Csv(ranked,shell.Data.Names));
        Draw("ranking",1280,1100);
        Find<Expander>("rankingEvidence").IsExpanded=true; Layout();
        Check(Find<TextBlock>("riskLate").Text=="30%" && Find<TextBlock>("riskCount").Text.Contains("10案件"),
            "推奨案の10案件から工程別根拠を展開");
        Click("rankingRow2");
        Check(!Find<Button>("applyRanking").IsEnabled && shell.Data.Scenarios.Count==countBefore,
            "承認待ち案は直接比較案に追加できない");
        Find<TextBox>("rankingPreparation").Text="3";
        Check(!Tree(shell).OfType<Button>().Any(b => AutomationProperties.GetAutomationId(b)=="rankingCsv"),
            "準備時間の変更で古い結果とCSVを破棄");
        Click("runRanking"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("rankingDecision").Text.Contains("維持") && Find<TextBlock>("rankingLate").Text=="40% → 40%",
            "準備3時間では改善がなく現行の配置を維持");
        Draw("ranking-preparation",1180,1000);
        Find<TextBox>("rankingHistory").Text="R01,R02";
        Click("runRanking"); await shell.SearchTask; Layout();
        Check(Find<Border>("rankingHold").IsEnabled && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b)=="applyRanking"),"実績不足では推奨を保留し追加操作も不可");
        Draw("ranking-held",1180,820);
        Click("nav9");
        Find<CheckBox>("includeRush").IsChecked=true;
        Find<TextBox>("rushTitle").Text="入金画面の復旧";
        Find<TextBox>("rushHours").Text="2";
        Click("runSearch"); await shell.SearchTask; Layout();
        Click("rankingFromSearch"); await shell.SearchTask; Layout();
        Check(Find<ComboBox>("rankingProject").Items.Count==4 && Find<TextBlock>("rankingInsert").Text.Contains("割り込み"),
            "割り込み試算の仮案件と既存3案件を引き継ぐ");
        Click("nav15"); await shell.SearchTask; Layout();
        Find<TextBox>("riskRequested").Text="";
        Find<TextBox>("riskHistory").Text="R01,R02,R03";
        Click("runRisk"); await shell.SearchTask; Layout();
        Click("rankFromRisk"); await shell.SearchTask; Layout();
        Check(Find<TextBox>("rankingRequested").Text=="" && Find<TextBox>("rankingHistory").Text=="R01,R02,R03" &&
            Find<Border>("rankingHold").IsEnabled,"納期リスクの希望日クリアと過去案件の指定を引き継ぐ");
        Find<TextBox>("rankingHistory").Text="";
        Find<TextBox>("rankingPreparation").Text="0.5";
        Click("runRanking"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("rankingWish").Text=="— → —" && shell.Data.Scenarios.Count==countBefore,
            "希望日なしで選定し、表示だけで比較案を増やさない");
        Click("applyRanking");
        Check(shell.Data.Scenarios.Count==countBefore+1 && ReferenceEquals(rankingNormal,shell.Data.Normal) &&
            shell.Data.Selected.Result.Works[601].Effort.Remaining==9.5m && shell.Data.Selected.Result.Works[601].Work.WorkerId==8,
            "明示した追加操作で準備30分込みの比較案を選択し、通常計画を維持");

        var intakeSample=Path.Combine(directory,"sample.intake.replan.json");
        wbsExample.Save(intakeSample);
        shell.SwitchTo(Workspace.Load(intakeSample)); Layout();
        Click("nav10");
        var basePlan=shell.Data.Normal;
        Draw("intake-home",1280,1070);
        Click("addProject");
        Check(Find<TextBox>("intakeHours").Text=="80" && Find<Button>("portfolioWork101").IsEnabled,
            "横断ガントで既存工程を表示したまま新規案件を入力");
        Click("portfolioNext");
        Check(Find<TextBox>("intakeProject").Text=="注文検索の拡張" &&
            Find<TextBlock>("portfolioRange").Text.Contains("2月10日"),"表示週を動かしても入力を保持");
        Click("portfolioToday");
        Draw("intake",1280,1040);
        Click("intakeDetail");
        Check(Find<TextBox>("wbsRatio3").Text=="40","工程の配分と担当設定を共有");
        Click("intakeBack");
        Click("intakePreview"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("intakeSchedule").Text.Contains("73h") && ReferenceEquals(basePlan,shell.Data.Normal) &&
            Find<Button>("portfolioWork101").IsEnabled,"補正後73人時を既存案件と同時に仮配置し、通常計画を保持");
        Draw("intake-preview",1280,1360);
        Click("intakeReview");
        Check(Find<Button>("wbsCsv").IsEnabled && !Tree(shell).OfType<Button>().Any(b =>
            AutomationProperties.GetAutomationId(b)=="publishWbs"),"サンプルはCSVまでで、Redmineへ送信不可");
        Click("wbsPortfolio"); Click("intakeCommit");
        Check(shell.Data.Plan.Projects.Length==3 && shell.Data.Plan.Works.Length==8 &&
            shell.Data.Plan.Links.Length==5,"サンプルに新規案件と5工程、先行4件を追加");
        Click("addExisting");
        Find<ComboBox>("intakeTarget").SelectedIndex=2; Layout();
        Check(Find<ComboBox>("intakeTarget").SelectedIndex==2 &&
            !Tree(shell).OfType<TextBox>().Any(t => AutomationProperties.GetAutomationId(t)=="intakeProject"),
            "既存プロジェクトに追加する場合は新規作成情報を要求しない");
        Find<TextBox>("intakeSubject").Text="入力条件の確認";
        Click("intakePreview"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("intakeSchedule").Text.Contains("単票") && shell.Data.Plan.Works.Length==8,
            "チケット追加は既存案件に親のない通常の単票を仮配置");
        Click("closeIntake");
        Click("addInterrupt");
        Find<TextBox>("intakeHours").Text="6";
        Click("portfolioDay1_20270203");
        Check(Find<ComboBox>("intakeWorker").SelectedIndex==1 && Find<TextBox>("intakeStart").Text=="2027-02-03",
            "負荷表の担当者と日付を割り込み単票へ反映");
        Find<TextBox>("intakeFactor").Text="1";
        Draw("intake-rush",1280,1110);
        Click("intakePreview"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("intakeSchedule").Text.Contains("単票") && Find<TextBlock>("intakeImpact").Text.Contains("完了後退"),
            "割り込みで既存工程と案件完了日への影響を表示");
        Draw("intake-impact",1280,1210);
        Click("intakeEdit");
        Find<TextBox>("intakeProject").Text="注文検索の拡張";
        Click("intakePreview"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("intakeMessage").Text.Contains("重複") && shell.Data.Plan.Projects.Length==3,
            "同じ新規案件名を拒否し、古い仮配置を使用しない");
        Find<TextBox>("intakeProject").Text="決済障害対応";
        Click("intakePreview"); await shell.SearchTask; Layout();
        Click("intakeCommit");
        var addedFile=Path.Combine(directory,"added.intake.replan.json");
        shell.Data.Save(addedFile);
        var reopened=Workspace.Load(addedFile);
        Check(reopened.Names.Work(reopened.Plan.Works.Single(w => w.ProjectId=="決済障害対応").Id)=="決済エラーの調査と修正",
            "再読込後も他画面で追加したチケットの件名を解決");
        Check(reopened.Plan.Projects.Length==4 && reopened.Plan.Works.Length==9 &&
            reopened.Plan.Works.Single(w => w.ProjectId=="決済障害対応") is { Urgent:true,WorkerId:1,LocalTitle:"決済エラーの調査と修正" },
            "連続で追加した2案件6工程の担当・件名と割り込み区分を保存して復元");
        Click("addProject"); Click("closeIntake");
        Check(shell.Data.Plan.Projects.Length==4,"入力を閉じても追加済み案件は変更なし");

        var mock = new WbsFixture();
        var receipts = Path.Combine(directory,"mock-wbs-" + Guid.NewGuid().ToString("N"));
        shell = new Shell { WriteTestHandler=mock.Create,WriteTestFolder=receipts };
        Layout(); Click("nav6");
        Find<TextBox>("server").Text=settings.Address;
        Find<TextBox>("projectIds").Text=settings.Projects;
        Find<TextBox>("members").Text=settings.Members;
        Find<TextBox>("deadlines").Text="12=2027-03-15";
        var attendance = Find<CheckBox>("confirmed");
        attendance.IsChecked=true;
        attendance.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent,attendance));
        await shell.SynchronizeAsync("test-key",mock.Create(),RedmineFixture.At); Layout();
        Check(Find<Button>("newProjectWbs").IsEnabled && shell.Data.Plan.Works.Length==0,"空の取得先からWBS作成を案内");
        Click("nav8");
        Find<TextBox>("newSkillCode").Text="1";
        Find<TextBox>("newSkillFactor").Text="1";
        Click("applyCapacity");
        Check(shell.Data.Plan.Workers[0].Factors?["1"] == 1,"新規案件で最初の工程コードと能力係数を設定");
        void FillWbs()
        {
            Find<TextBox>("wbsSubject").Text="受注検索の追加";
            Find<TextBox>("wbsAmount").Text="80";
            for (int i=1;i<=5;i++) Find<TextBox>("wbsTracker"+i).Text="1";
        }
        Click("nav14"); FillWbs(); Click("generateWbs"); await shell.SearchTask; Layout();
        Click("reviewWbs"); Draw("wbs-confirm",1280,1460);
        Check(!Find<Button>("publishWbs").IsEnabled && mock.Posts==0,"生成・最終確認の表示では送信なし");
        Find<CheckBox>("wbsConsent").IsChecked=true;
        Check(!Find<Button>("publishWbs").IsEnabled,"確認後もキーを入力するまで作成不可");
        Find<PasswordBox>("wbsKey").Password="test-key";
        Click("publishWbs"); await shell.WriteTask; Layout();
        Check(Find<TextBlock>("wbsResult").Text.Contains("完了") && mock.Posts == 10 && shell.Data.Stale,
            "模擬作成で親子6件と先行4件を確認し、再同期まで参照専用");
        Check(Directory.GetFiles(receipts,"*.json",SearchOption.AllDirectories).Length==1,
            "チケット作成の結果を端末に1件保存");
        Draw("wbs-created",1120,820);
        await shell.SynchronizeAsync("test-key",mock.Create(),RedmineFixture.At.AddMinutes(1)); Layout();
        Check(shell.Data.Plan.Works.Length==5 && shell.Data.Plan.Links.Length==4 && shell.Data.Normal.Feasible,
            "模擬再同期でWBSの親を除く5工程と先行関係を再取得");
        Click("nav14"); FillWbs(); Click("generateWbs"); await shell.SearchTask; Layout();
        Check(Find<Border>("wbsDuplicate").Child != null && mock.Posts==10,"登録済みの同名案は再作成不可");
        Click("nav6");
        Find<Expander>("connectionAdvanced").IsExpanded=true; Layout();
        Find<TextBox>("urgentPriority").Text="4";
        var urgentAttendance=Find<CheckBox>("confirmed");
        urgentAttendance.IsChecked=true;
        urgentAttendance.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent,urgentAttendance));
        await shell.SynchronizeAsync("test-key",mock.Create(),RedmineFixture.At.AddMinutes(2)); Layout();
        Click("nav10"); Click("addInterrupt");
        Find<TextBox>("intakeProject").Text="決済障害対応";
        Find<TextBox>("intakeIdentifier").Text="incident-16";
        Find<ComboBox>("intakeParent").SelectedIndex=1;
        Find<TextBox>("intakeSubject").Text="決済障害の調査と修正";
        Find<TextBox>("intakeTracker").Text="1";
        Find<TextBox>("intakeHours").Text="2";
        Click("portfolioDay1_20270203");
        Find<TextBox>("intakeFactor").Text="1";
        Click("intakePreview"); await shell.SearchTask; Layout();
        Check(Find<TextBlock>("intakeSchedule").Text.Contains("単票") && mock.Posts==10,
            "同期済み案件のガントへ新規非公開案件と緊急単票を送信せずに仮配置");
        Click("intakeReview"); Click("reviewWbs");
        Check(Find<TextBlock>("wbsDestination").Text.Contains("incident-16") && !Find<Button>("publishWbs").IsEnabled && mock.Posts==10,
            "新規登録先と識別子を明記し、同意とキーを要求");
        Draw("intake-confirm",1280,1020);
        Find<CheckBox>("wbsConsent").IsChecked=true;
        Find<PasswordBox>("wbsKey").Password="test-key";
        Click("publishWbs"); await shell.WriteTask; Layout();
        Check(Find<TextBlock>("wbsResult").Text.Contains("完了") && Find<TextBlock>("createdProject").Text.Contains("#16") &&
            mock.Posts==12 && shell.Data.Stale,"新規非公開案件と緊急チケット各1件を模擬登録し、再同期を要求");
        Click("nav6");
        Check(Find<TextBox>("projectIds").Text.Contains("16") && Find<TextBox>("deadlines").Text.Contains("16=2027-02-04"),
            "同期設定に新規案件IDと合意納期を引き継ぐ");
        var refreshedAttendance=Find<CheckBox>("confirmed");
        refreshedAttendance.IsChecked=true;
        refreshedAttendance.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent,refreshedAttendance));
        await shell.SynchronizeAsync("test-key",mock.Create(),RedmineFixture.At.AddMinutes(3)); Layout();
        Check(shell.Data.Plan.Works.Single(w => w.ProjectId=="16").Urgent &&
            shell.Data.Plan.Works.Length==6 && shell.Data.Plan.Projects.Length==2,
            "追加後の全案件を再同期し緊急単票と既存チケットを保持");
        File.WriteAllLines(Path.Combine(directory, "checks.txt"), log);
    }
}
