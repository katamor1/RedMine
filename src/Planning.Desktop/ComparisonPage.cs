namespace Planning.Desktop;

public sealed partial class Shell
{
    private StackPanel ComparePage()
    {
        var plan = InputPlan;
        var normal = Data.Normal;
        var output = OutputButton();
        var chosen = Data.Selected;
        var projects = plan.Projects.Select(p => p.Id).Concat(Data.Scenarios
            .SelectMany(s => s.Result.Changes.OfType<Insert>()).Select(i => i.Project.Id)).Distinct().ToArray();
        var page = Col(TitleLine($"入力版 {plan.Basis.Local}   /   通常勤務と同じ基準で全案件を再計算しています。", output));
        if (editing)
        {
            output.IsEnabled = false;
            page.Children.Add(IsRemote ? LiveEditor() : ProposalEditor());
            return page;
        }

        var remove = Id(ActionText("削除", () =>
        {
            if (MessageBox.Show(Window.GetWindow(this), $"「{chosen.Name}」を削除しますか？", "変更案の削除",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            Data.Remove(chosen.Name); dirty = true; Go(3);
        }), "removeScenario");
        if (chosen.Preset) remove.Visibility = Visibility.Collapsed;
        var duplicate = Id(Btn(chosen.FromSearch ? "再計画を開く" : chosen == Data.Scenarios[0] ? "変更案を作成" : "複製して編集",
            () =>
            {
                if (chosen.FromSearch)
                {
                    draftInterruption = chosen.Result.Changes.OfType<Insert>().SingleOrDefault();
                    if (draftInterruption != searchResult?.Baseline.Changes.OfType<Insert>().SingleOrDefault()) searchResult = null;
                    Go(9);
                    return;
                }
                editing = true; banner = null; Refresh(true);
            }, false, "plus"), "duplicate");
        duplicate.IsEnabled = !Data.Stale && (!IsRemote || plan.Works.Any(w => !w.Estimate.Completed));
        remove.IsEnabled = !Data.Stale;
        var find = Pad(ActionText("自動候補を探す", () => Go(9)), r: 9);
        if (chosen.FromSearch) find.Visibility = Visibility.Collapsed;
        var table = Col(Pad(Row("* auto", Txt("完了日と必要な調整", 16, Ink, true),
            Flow(Pad(remove, r: 12), find, duplicate)), 18, 11, 18, 11));
        string widths = "2.4* " + string.Join(" ", projects.Select(_ => "*")) + " * * * * 1.3*";
        table.Children.Add(Heading(widths, ["案名", .. projects.Select(p => p + " 完了"), "超過", "追加勤務", "交代", "転記", "成立判定"]));
        int index = 0;
        foreach (var option in Data.Scenarios)
        {
            var res = option.Result;
            var selected = option == chosen;
            var bg = selected ? Wash : White;
            var caption = option.Preset && option.Name == "レビュー前倒し" ? "残り14h＋レビュー前倒し" : option.Name;
            var row = Row(widths, Row("17 *", Dot(selected ? Teal : "#D7E0E6"), Txt(caption, 13, selected ? Teal : Ink, true)));
            var deadlines = plan.Projects.Concat(res.Changes.OfType<Insert>().Select(c => c.Project))
                .ToLookup(p => p.Id, p => p.Deadline);
            bool Late(ProjectResult p) => p.Finish > deadlines[p.Id].FirstOrDefault();
            int col = 1;
            foreach (var id in projects)
            {
                var p = Rejected(res) ? null : res.Projects.GetValueOrDefault(id);
                var improvement = p?.Finish < normal.Projects.GetValueOrDefault(id)?.Finish;
                Put(row, Txt(DateText(p?.Finish), 14, p != null && Late(p) ? Coral : improvement ? Teal : Ink, true), col++);
            }
            var late = res.Projects.Values.Count(Late);
            var switched = res.Changes.Count(c => c is Reassign or Handover);
            Comparison? comparison = null;
            string? error = null;
            if (Data.Hold == null && normal.Feasible && res.Feasible)
            {
                try { comparison = Planner.Compare(plan, normal, res); }
                catch (InvalidOperationException ex) { error = ex.Message; }
            }
            var conditional = res.Projects.Values.Any(p => p.State == State.Conditional);
            Put(row, Txt(res.Feasible ? late + "件" : "—", 13, late > 0 ? Coral : Muted), col++);
            Put(row, Txt(res.Feasible ? H(res.ExtraHours) : "—", 13, res.ExtraHours > 0 ? Ochre : Muted), col++);
            Put(row, Txt($"{switched}件", 13, Muted), col++);
            Put(row, Txt(comparison == null ? "—" : comparison.Transfers.Length + "件", 13, Muted), col++);
            Put(row, comparison == null ? Chip("要確認", Coral, Rose) : conditional ? Chip("条件付き", Ochre, Sand) : Chip("配置可", Blue, Sky), col);
            var button = Id(Press(row, () => { Data.Select(option.Name); banner = null; Refresh(); }, bg, null, 18, 10, 0), "case" + index++);
            button.ToolTip = option.Name;
            table.Children.Add(Rule()); table.Children.Add(button);
            if (!selected) continue;
            output.IsEnabled = comparison != null;
            if (error != null) page.Children.Add(Pad(Message(error, true), b: 12));
        }
        if (projects.Length > 3)
        {
            table.MinWidth = 640 + 94 * projects.Length;
            page.Children.Add(Pad(Card(new ScrollViewer { Content = table, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }, 0, 0), b: 14));
        }
        else page.Children.Add(Pad(Card(table, 0, 0), b: 14));
        var detail = Col(Row("* auto", Txt(chosen.Name, 17, Ink, true),
            Flow(ActionText("案件横断ガント", () => Go(10)), Pad(ActionText("稼働を見る", () => Go(2)), l: 14))));
        var total = Chosen.Works.Values.Sum(w => w.Effort.Total) + Names.OtherActual.Values.Sum();
        var support = Chosen.Works.Values.Sum(w => w.Effort.Support);
        var worse = Chosen.Projects.Values.Where(p => p.Finish > normal.Projects.GetValueOrDefault(p.Id)?.Finish)
            .Select(p => p.Id + " " + DateText(normal.Projects[p.Id].Finish) + " → " + DateText(p.Finish)).ToArray();
        detail.Children.Add(Pad(Row("1.6* * * *", Value("通常より遅くなる案件", worse.Length == 0 ? "なし" : string.Join("、", worse), worse.Length == 0 ? Ink : Ochre),
            Value("総工数", Chosen.Feasible ? H(total) : "—"), Value("引き継ぎ・支援", H(support)), Value("追加勤務", H(Chosen.ExtraHours))), t: 11, b: 13));
        if (output.IsEnabled)
        {
            var report = Data.CreateReport();
            var notes = report.Adjustments().ToArray();
            detail.Children.Add(Message(notes.Length == 0 ? "現行の担当と予約を維持し、通常の勤務枠で配置します。" :
                string.Join(Environment.NewLine, notes), notes.Length > 0));
        }
        else detail.Children.Add(Message("通常勤務または選択案に未解決の条件があります。解消するまで回答・転記はできません。", true));
        foreach (var d in normal.Diagnostics.Concat(Chosen.Diagnostics).Distinct())
        {
            var source = normal.Diagnostics.Contains(d) ? Chosen.Diagnostics.Contains(d) ? "共通" : "通常勤務" : "選択案";
            detail.Children.Add(Pad(Txt(source + "    " + DiagnosticText(d), 12, Ochre, false, true), t: 6));
        }
        page.Children.Add(Card(detail));
        if (Data.PreviousSelection is { } old)
        {
            var previous = old.Result;
            var dates = previous.Feasible ? string.Join("　／　", previous.Projects.Values.Select(p => p.Id + " " + DateText(p.Finish))) : "要確認";
            page.Children.Add(Pad(Box(Col(Txt($"前回選択した案    {old.Name}   ·   入力版 {previous.Basis.Local}（参照専用）", 13, Muted, true, true),
                Pad(Id(Txt($"完了予測    {dates}　　現在の回答・転記には使用できません。", 13, Muted, false, true), "history"), t: 5)),
                "#EBF0F3", 8, 16, 12), t: 14));
        }
        return page;
    }

    private static string DiagnosticText(Diagnostic d) =>
        (d.WorkId is int id ? $"#{id}  " : "") + d.Message + (d.RelatedId is int other ? $" （関連 #{other}）" : "");

    private Border ProposalEditor()
    {
        var template = Chosen.Changes;
        var name = Id(Input("試算 " + (1 + Data.Scenarios.Count(s => !s.Preset)), 220), "newName");
        name.MaxLength = 32;
        var form = Col(Row("* auto", Txt("新しい変更案", 17, Ink, true), ActionText("比較に戻る", () => Go(3))),
            Pad(Txt($"「{Data.Selected.Name}」の条件を初期値にしています。チェックした条件だけを適用します。", 13, Muted, false, true), t: 5, b: 14),
            Flow(Pad(Txt("案名", 13, Muted, true), r: 20), name));
        var reads = new List<Func<Change?>>();
        void Option(string id, string label, bool active, Func<Change> read, TextBox? field = null, string unit = "")
        {
            var check = Id(new CheckBox { Content = label, IsChecked = active, VerticalAlignment = VerticalAlignment.Center }, id);
            var row = Row("* 86 58", check);
            if (field != null)
            {
                field.Width = 80;
                Id(field, id + "Value");
                Put(row, field, 1); Put(row, Pad(Txt(unit, 13, Muted), l: 7), 2);
            }
            else row.MinHeight = 32;
            form.Children.Add(Pad(Rule(), t: 8, b: 8)); form.Children.Add(row);
            reads.Add(() => check.IsChecked == true ? read() : null);
        }
        static decimal Hours(TextBox box) => decimal.TryParse(box.Text, out var n) && n > 0 && n <= 10000 ? n :
            throw new ArgumentException("時間は0を超え10,000以下の数値を入力してください。");
        static DateOnly Date(TextBox box) => int.TryParse(box.Text, out var d) && d >= 1 && d <= 28 ? Day(d) :
            throw new ArgumentException("日付は2月の1～28日を入力してください。");
        var target = Data.Urgent ? "X" : "A";
        if (Data.Urgent)
        {
            var insert = template.OfType<Insert>().FirstOrDefault();
            var rush = Rush();
            var amount = Input((insert?.Task.Estimate.Planned ?? 12).ToString());
            Option("rush", "割り込み案件 Z を佐藤が担当", insert != null,
                () => rush with { Task = rush.Task with { Estimate = new Estimate(Hours(amount)) } }, amount, "時間");
            Option("delegate", "高橋が X のレビューを代行する（本人見積もり 6h）",
                template.Any(c => c is Reassign), () => new Reassign(302, 4, 6));
        }
        else
        {
            var remaining = template.OfType<SetRemaining>().FirstOrDefault();
            var amount = Input((remaining?.Hours ?? 14).ToString());
            Option("assume", "受注画面の実装の残り時間を仮定", remaining != null,
                () => new SetRemaining(101, Hours(amount)), amount, "時間");
            var move = template.OfType<Move>().FirstOrDefault();
            var destination = Input((move?.To.FirstOrDefault().Day.Day ?? 9).ToString());
            Option("moveB", "B の予約 4h を移動（9～12時、13～14時）", move != null, () =>
            {
                var day = Date(destination).Day;
                return new Move(201, [Slot(day, 9, 12), Slot(day, 13, 14)]);
            }, destination, "日");
            var extras = template.OfType<Extra>().ToArray();
            Option("overtime", "佐藤が 2/3・2/5 の16～18時に残業（要承認）", extras.Any(e => e.Hours.Any(h => h.Day == Day(3))),
                () => new Extra(1, [Slot(3, 16, 18), Slot(5, 16, 18)]));
            var sat = extras.FirstOrDefault(e => e.Hours.Any(h => h.Day == Day(6)));
            var holiday = Input(sat?.DayOff?.Day.ToString() ?? "");
            Option("saturday", "佐藤が 2/6 に休日勤務 4h（要承認）　振替日（任意）", sat != null,
                () => new Extra(1, [Slot(6, 9, 12), Slot(6, 13, 14)], DayOff: string.IsNullOrWhiteSpace(holiday.Text) ? null : Date(holiday)), holiday, "日");
            var hand = template.OfType<Handover>().FirstOrDefault();
            var transfer = Input((hand?.Remaining ?? 18).ToString());
            Option("handover", "田中へ途中交代を許可（準備1h・共同説明2h・習熟3h）　交代後",
                hand != null, () => new Handover(101, 2, Hours(transfer), 1, 2, 3, true), transfer, "時間");
            Option("advance", "最終レビューを 2/8 から開始可能にする", template.Any(c => c is Advance),
                () => new Advance(102, Day(8)));
        }
        Option("priority", $"佐藤の作業で {target} の優先度を 5 にする（指定予約は維持）",
            template.Any(c => c is Reprioritize), () => new Reprioritize(target, 5, 1));
        var request = template.OfType<RequestDate>().FirstOrDefault();
        var desired = Input((request?.Target.Day ?? 8).ToString());
        Option("request", $"{target} の希望日を指定（合意納期は維持）", request != null, () => new RequestDate(target, Date(desired)), desired, "日");
        var error = Txt("", 13, Coral, true, true);
        form.Children.Add(Pad(error, t: 5));
        void Create()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("案名を入力してください。");
                var changes = reads.Select(f => f()).OfType<Change>().ToArray();
                if (changes.Length == 0) throw new ArgumentException("試算する条件を選択してください。");
                if (changes.Any(c => c is SetRemaining) && changes.Any(c => c is Handover))
                    throw new ArgumentException("途中交代を試算するときは交代後の残り時間だけを指定してください。");
                foreach (var extra in changes.OfType<Extra>())
                {
                    if (extra.DayOff is not DateOnly day) continue;
                    var person = InputPlan.Workers.Single(w => w.Id == extra.WorkerId);
                    if (day < DateOnly.FromDateTime(Data.Normal.Basis.AsOf.DateTime) ||
                        !person.Hours.Any(t => t.Day == day) || person.Unavailable?.Any(t => t.Day == day) == true ||
                        changes.OfType<Extra>().Any(c => c.Hours.Any(t => t.Day == day)))
                        throw new ArgumentException("振替日には、基準日以降で追加勤務や休暇と重ならない通常の勤務日を指定してください。");
                }
                Data.Add(name.Text, changes);
                dirty = true; Go(3);
            }
            catch (Exception ex) { error.Text = ex.Message; }
        }
        form.Children.Add(Pad(Row("* auto", Txt("日付はすべて2027年2月。追加勤務の実施には承認が必要です。", 12, Muted, false, true),
            Id(Btn("追加して再計算", Create, true, "plus"), "addScenario")), t: 5));
        return Card(form);
    }
}
