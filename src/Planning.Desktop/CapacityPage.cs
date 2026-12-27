using System.Globalization;
using System.Windows.Automation;

namespace Planning.Desktop;

public sealed partial class Shell
{
    private StackPanel CapacityPage()
    {
        var plan = Data.Plan;
        var screen = Col(TitleLine("担当者ごとに条件を適用すると、通常勤務と変更案を再計算します。Redmineへの書き込みはありません。"));
        if (plan.Workers.Length == 0)
        {
            screen.Children.Add(Message("担当者がいません。Redmine 連携で個人のユーザーIDと勤務枠を確認してください。", true));
            return screen;
        }
        int index = Math.Max(0, Array.FindIndex(plan.Workers, w => w.Id == selectedWorker));
        var person = plan.Workers[index];
        var first = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var last = first.AddDays(plan.Days - 1);
        var selector = Id(Choice(plan.Workers.Select(w => $"#{w.Id}　{Names.Worker(w.Id)}"), index,
            i => { selectedWorker = plan.Workers[i].Id; Go(8); }), "capacityWorker");
        AutomationProperties.SetName(selector, "編集する担当者");
        var undo = Id(ActionText("入力を戻す", () => Go(8)), "resetCapacity");
        var pendingText = Txt("", 12, Ochre, true);
        var error = Id(Txt("", 13, Coral, true, true), "capacityError");
        void Edited(object? sender, RoutedEventArgs args)
        {
            selector.IsEnabled = false;
            pendingText.Text = "未適用の入力あり";
            error.Text = "";
        }
        var details = Col();
        var status = person.Complete ? Chip("勤務確認済") : Chip("勤務未確認", Ochre, Sand);
        screen.Children.Add(Pad(Card(Row("70 * auto auto auto", Txt("担当者", 14, Ink, true), selector,
            Pad(status, l: 12), Pad(pendingText, l: 12), Pad(undo, l: 10)), 18, 12), b: 12));
        screen.Children.Add(details);
        details.IsEnabled = !Data.Stale;
        undo.IsEnabled = !Data.Stale;

        var skillGrid = new WrapPanel();
        var codes = person.Skills.Concat(plan.Workers.SelectMany(w => w.Skills)).Concat(plan.Works.Select(w => w.Skill))
            .Concat(Data.OriginalWorkers.SelectMany(w => w.Skills))
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal);
        var fields = codes.Select((code, i) =>
        {
            var title = IsRemote ? code : Skill(code);
            var enabled = Id(new CheckBox
            {
                IsChecked = person.Skills.Contains(code),
                Content = Txt(title, 13, Ink, true),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = code
            }, "capacitySkill" + i);
            var value = person.Factors?.TryGetValue(code, out var f) == true ? f.ToString(CultureInfo.InvariantCulture) : "";
            var factor = Id(Input(value, 74), "capacityFactor" + i);
            AutomationProperties.SetName(enabled, $"{title}を担当可");
            AutomationProperties.SetName(factor, $"{title}の能力係数");
            factor.IsEnabled = enabled.IsChecked == true;
            enabled.Checked += (_, _) => factor.IsEnabled = true;
            enabled.Unchecked += (_, _) => factor.IsEnabled = false;
            var field = Box(Row("* auto", enabled, factor), CanvasColor, 6, 10, 6);
            field.Width = 200;
            skillGrid.Children.Add(Pad(field, t: 8, r: 8));
            return (Code: code, Enabled: enabled, Factor: factor);
        }).ToArray();
        if (fields.Length == 0) skillGrid.Children.Add(Pad(Txt("登録された工程がありません。", 13, Muted), t: 8));
        var codeInput = Id(Input("",160),"newSkillCode");
        var factorInput = Id(Input("",72),"newSkillFactor");
        var more = new WrapPanel();
        more.Children.Add(Pad(Txt("工程コードを追加",13,Ink,true),r: 9));
        more.Children.Add(codeInput);
        more.Children.Add(Pad(Txt("係数",13,Muted),l: 14,r: 8));
        more.Children.Add(factorInput);
        more.Children.Add(Pad(Txt(IsRemote && Data.Remote!.SkillFieldId == null ?
            "工程コードはトラッカーIDです。" : "WBSの工程コードと同じ値を指定します。",12,Muted,false,true),l: 10));
        details.Children.Add(Pad(Card(Col(Txt("担当できる工程と能力係数", 16, Ink, true),
            Pad(Txt("担当できる工程にチェックします。WBSの初回見積と未着手の代行で標準工数に係数を掛けます。空欄は未設定です。", 13, Muted, wrap: true), t: 5),
            skillGrid,Pad(more,t: 10)), 18, 14), b: 12));

        var hours = CalendarBox("capacityHours", "通常勤務", CapacityRules.CalendarText(person.Hours, first), 116);
        var leave = CalendarBox("capacityLeave", "休暇・不在", CapacityRules.CalendarText(person.Unavailable ?? [], first, true), 116);
        var holidays = (plan.Holidays ?? []).Where(d => d >= first && d <= last).Order().Select(d => d.ToString("M/d")).ToArray();
        var calendar = Col(Row("* auto", Txt("勤務カレンダー", 16, Ink, true), Chip($"{first:yyyy/MM/dd} ～ {last:yyyy/MM/dd}　{plan.Minutes}分単位", Blue, Sky)),
            Pad(Txt("日付ごとに1行で入力します。通常勤務から休暇・不在を差し引きます。会社休日は土日" +
                (holidays.Length == 0 ? "です。" : $"と {string.Join("、", holidays)} です。"), 13, Muted, wrap: true), t: 6, b: 10),
            Row("1.1* *",
                Pad(Col(Txt("通常勤務", 14, Ink, true), Pad(Txt($"{first:yyyy-MM-dd} 09:00-12:00 13:00-16:00", 12, Muted), t: 4, b: 6), hours), r: 8),
                Pad(Col(Txt("休暇・不在", 14, Ink, true), Pad(Txt("日付だけで終日休暇。時間帯の指定も可能です。", 12, Muted, wrap: true), t: 4, b: 6), leave), l: 8)));
        calendar.Children.Add(Pad(WeekdayEntry(plan, person, hours), t: 9));
        details.Children.Add(Pad(Card(calendar, 18, 14), b: 12));

        var limit = Id(Input(person.ExtraLimit.ToString(CultureInfo.InvariantCulture), 84), "capacityLimit");
        AutomationProperties.SetName(limit, "残業・休日勤務の期間合計上限（時間）");
        var offers = CalendarBox("capacityOffers", "追加勤務候補", CapacityRules.OfferText(person.Offers ?? []), 84);
        var entry = OfferEntry(first, last, offers, out var pendingOffer);
        var extra = Col(Row("* auto auto auto", Txt("残業・休日勤務の候補", 16, Ink, true),
                Txt("期間の合計上限", 13, Muted), Pad(limit, l: 8, r: 6), Txt("時間", 13, Muted)),
            Pad(Txt("平日は残業、土日と会社休日は休日勤務です。承認済みの枠も通常勤務には含めません。上限が0の間は使えません。", 13, Muted, wrap: true), t: 6, b: 10),
            entry,
            Pad(Txt("1行に日付、時間帯、承認済または未承認、必要なら振替日を入力します。行を削除すると候補から外れます。", 12, Muted, wrap: true), t: 9, b: 5),
            offers);
        details.Children.Add(Card(extra, 18, 14));

        void Apply()
        {
            try
            {
                if (pendingOffer()) throw new ArgumentException("追加勤務の入力中です。「行を追加」を押すか、入力中の項目を空にしてください。");
                var skills = fields.Where(x => x.Enabled.IsChecked == true).Select(x => (x.Code, x.Factor.Text)).ToList();
                var code = codeInput.Text.Trim();
                if (code.Length > 0 || !string.IsNullOrWhiteSpace(factorInput.Text))
                {
                    if (code.Length == 0 || code.Any(char.IsControl) || fields.Any(f => f.Code == code))
                        throw new ArgumentException("追加する工程コードの空欄・重複を確認してください。既存の工程は上のチェック欄で選びます。");
                    if (IsRemote && Data.Remote!.SkillFieldId == null && (!int.TryParse(code,out int tracker) ||
                        tracker <= 0 || tracker.ToString(CultureInfo.InvariantCulture) != code))
                        throw new ArgumentException("工程コードに正の整数のトラッカーIDを入力してください。");
                    skills.Add((code,factorInput.Text));
                }
                var next = CapacityRules.Read(plan, person, skills, limit.Text, hours.Text, leave.Text, offers.Text);
                plan.Workers[index] = next;
                selectedWorker = person.Id;
                Revise(plan, $"{Names.Worker(person.Id)}の勤務条件を適用し、通常勤務と変更案を再計算しました。");
            }
            catch (ArgumentException ex) { error.Text = ex.Message; }
        }
        details.Children.Add(Pad(Row("* auto", Pad(error, r: 12),
            Id(Btn("適用して再計算", Apply, true, "check"), "applyCapacity")), t: 12));
        foreach (var field in fields)
        {
            field.Enabled.Checked += Edited;
            field.Enabled.Unchecked += Edited;
            field.Factor.TextChanged += Edited;
        }
        foreach (var editor in new[] { hours, leave, offers, limit, codeInput, factorInput }) editor.TextChanged += Edited;
        return screen;
    }

    private static TextBox CalendarBox(string id, string title, string text, int height)
    {
        var box = Id(Input(text, double.NaN), id);
        box.Height = height;
        box.AcceptsReturn = true;
        box.VerticalContentAlignment = VerticalAlignment.Top;
        box.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        box.FontFamily = new FontFamily("Consolas, Yu Gothic UI");
        box.FontSize = 13;
        AutomationProperties.SetName(box, title);
        return box;
    }

    private static Expander WeekdayEntry(Plan plan, Worker person, TextBox hours)
    {
        var weekday = Id(Choice(["月曜日", "火曜日", "水曜日", "木曜日", "金曜日"], 0, _ => { }), "capacityWeekday");
        var ranges = Id(Input("", double.NaN), "capacityTemplate");
        AutomationProperties.SetName(weekday, "一括変更する曜日");
        AutomationProperties.SetName(ranges, "通常勤務の時間帯");
        var closed = Id(new CheckBox { Content = "休業", VerticalAlignment = VerticalAlignment.Center }, "capacityTemplateOff");
        closed.Checked += (_, _) => ranges.IsEnabled = false;
        closed.Unchecked += (_, _) => ranges.IsEnabled = true;
        var feedback = Txt("", 13, Coral, wrap: true);
        var update = Id(Btn("通常勤務欄に反映", () =>
        {
            try
            {
                hours.Text = CapacityRules.Weekday(plan, person, hours.Text, (DayOfWeek)(weekday.SelectedIndex + 1),
                    closed.IsChecked == true ? null : ranges.Text);
                feedback.Text = "";
            }
            catch (ArgumentException ex) { feedback.Text = ex.Message; }
        }), "setCapacityWeekday");
        return new Expander
        {
            Header = Txt("曜日を指定して通常勤務を一括変更", 13, Teal, true),
            Content = Col(Pad(Txt("選んだ曜日の通常勤務を、個別に編集した日も含めて期間内すべて置き換えます。会社休日は除きます。", 12, Muted, wrap: true), t: 6, b: 6),
                Row("120 * auto auto", Pad(weekday, r: 8), ranges, Pad(closed, l: 12, r: 12), update), feedback)
        };
    }

    private static Grid OfferEntry(DateOnly first, DateOnly last, TextBox offers, out Func<bool> pending)
    {
        DatePicker Picker(string name, string id)
        {
            var picker = Id(new DatePicker
            {
                DisplayDateStart = first.ToDateTime(TimeOnly.MinValue), DisplayDateEnd = last.ToDateTime(TimeOnly.MinValue),
                DisplayDate = first.ToDateTime(TimeOnly.MinValue), Language = System.Windows.Markup.XmlLanguage.GetLanguage("ja-JP"),
                VerticalAlignment = VerticalAlignment.Center, FontSize = 13
            }, id);
            AutomationProperties.SetName(picker, name);
            return picker;
        }
        var date = Picker("追加勤務日", "offerDate");
        var off = Picker("振替日", "offerDayOff");
        var ranges = Id(Input("", double.NaN), "offerHours");
        AutomationProperties.SetName(ranges, "追加勤務の時間帯");
        var approved = Id(new CheckBox { Content = "承認済", VerticalAlignment = VerticalAlignment.Center }, "offerApproved");
        pending = () => date.SelectedDate != null || off.SelectedDate != null || approved.IsChecked == true ||
            !string.IsNullOrWhiteSpace(ranges.Text);
        var add = Id(Btn("行を追加", () =>
        {
            if (date.SelectedDate is not DateTime day || string.IsNullOrWhiteSpace(ranges.Text)) return;
            var line = $"{day:yyyy-MM-dd} {ranges.Text.Trim()} {(approved.IsChecked == true ? "承認済" : "未承認")}";
            if (off.SelectedDate is DateTime replacement) line += $" {replacement:yyyy-MM-dd}";
            offers.AppendText((offers.Text.Length == 0 || offers.Text.EndsWith('\n') ? "" : Environment.NewLine) + line);
            offers.ScrollToEnd();
            date.SelectedDate = off.SelectedDate = null;
            ranges.Clear();
            approved.IsChecked = false;
        }), "addOffer");
        void Changed(object? sender, RoutedEventArgs args) =>
            add.IsEnabled = date.SelectedDate != null && !string.IsNullOrWhiteSpace(ranges.Text);
        add.IsEnabled = false;
        date.SelectedDateChanged += Changed;
        ranges.TextChanged += Changed;
        return Row("135 * 90 135 auto", Pad(Col(Txt("勤務日", 12, Muted), Pad(date, t: 6)), r: 8),
            Col(Txt("時間帯　例 16:00-18:00", 12, Muted), Pad(ranges, t: 4)),
            Pad(approved, 10, 18), Pad(Col(Txt("振替日（任意）", 12, Muted), Pad(off, t: 6)), r: 8), Pad(add, t: 16));
    }
}
