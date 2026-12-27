using System.Globalization;

namespace Planning.Desktop;

public sealed partial class Shell
{
    // A simulation uses the selected Redmine ticket, never the IDs or assumed
    // staff skills of the bundled examples.
    private Border LiveEditor()
    {
        var changes = Chosen.Changes;
        var tasks = InputPlan.Works.Where(t => !t.Estimate.Completed).ToArray();
        var amount = changes.OfType<SetRemaining>().FirstOrDefault();
        var advance = changes.OfType<Advance>().FirstOrDefault();
        var move = changes.OfType<Move>().FirstOrDefault();
        var request = changes.OfType<RequestDate>().FirstOrDefault();
        var priority = changes.OfType<Reprioritize>().FirstOrDefault();
        var id = amount?.WorkId ?? advance?.WorkId ?? move?.WorkId ??
            tasks.FirstOrDefault(t => t.ProjectId == (request?.ProjectId ?? priority?.ProjectId))?.Id ?? selectedWork;
        int index = Math.Max(0, Array.FindIndex(tasks, w => w.Id == id));
        var title = Id(Input($"試算 {Data.Scenarios.Count}", 200), "newName");
        title.MaxLength = 32;
        var selected = Txt("", 13, Muted, false, true);
        void Select(int n)
        {
            index = n;
            var w = tasks[n];
            selected.Text = $"{Names.Project(w.ProjectId)}　／　{Names.Worker(w.WorkerId)}　／　通常の残り {H(Data.Normal.Works[w.Id].Effort.Remaining)}　／　登録開始 {DateText(w.Start)}";
        }
        var choice = Id(Choice(tasks.Select(w => $"#{w.Id}  {Names.Work(w.Id)}"), index, Select), "ticketChoice");
        Select(index);
        var remaining = Id(Input(amount?.Hours.ToString() ?? "", 145), "trialHours");
        var day = Id(Input((move?.To.FirstOrDefault().Day ?? advance?.Start)?.ToString("yyyy-MM-dd") ?? "", 145), "trialStart");
        var target = Id(Input(request?.Target.ToString("yyyy-MM-dd") ?? "", 145), "trialDeadline");
        var rank = Id(Input(priority?.Priority.ToString() ?? "", 145), "trialRank");
        var error = Txt("", 13, Coral, true, true);
        static Grid LineItem(string label, TextBox field) =>
            Pad(Row("* auto", Txt(label, 13, Ink, false, true), field), t: 10);
        void Apply()
        {
            try
            {
                var task = tasks[index];
                var worker = InputPlan.Workers.FirstOrDefault(w => w.Id == task.WorkerId);
                var plan = new List<Change>();
                var hours = Data.Normal.Works[task.Id].Effort.Remaining;
                if (!string.IsNullOrWhiteSpace(remaining.Text))
                {
                    if (!decimal.TryParse(remaining.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value <= 0 || value > 10000)
                        throw new ArgumentException("残り時間は0を超え10,000以下の数値で指定してください。");
                    plan.Add(new SetRemaining(task.Id, value)); hours = value;
                }
                if (!string.IsNullOrWhiteSpace(day.Text))
                {
                    var date = ConnectionSettings.ParseDate(day.Text);
                    if (task.Estimate.IsStarted || worker == null || hours is not > 0)
                        throw new ArgumentException("作業日の指定には、未着手のチケット、担当者の勤務枠と残り時間が必要です。");
                    if (date < DateOnly.FromDateTime(InputPlan.Basis.AsOf.DateTime))
                        throw new ArgumentException("基準日以降の作業日を指定してください。");
                    if (date < task.Start) plan.Add(new Advance(task.Id, date));
                    else
                    {
                        var slots = ReserveFrom(worker, date, hours.Value);
                        plan.Add(new Move(task.Id, slots));
                    }
                }
                if (!string.IsNullOrWhiteSpace(target.Text))
                    plan.Add(new RequestDate(task.ProjectId, ConnectionSettings.ParseDate(target.Text)));
                if (!string.IsNullOrWhiteSpace(rank.Text))
                {
                    if (!int.TryParse(rank.Text, out var number)) throw new ArgumentException("優先度は整数です。");
                    plan.Add(new Reprioritize(task.ProjectId, number, task.WorkerId));
                }
                if (plan.Count == 0 || string.IsNullOrWhiteSpace(title.Text))
                    throw new ArgumentException("案名と1件以上の変更を入力してください。");
                Data.Add(title.Text, plan.ToArray());
                selectedWork = task.Id; dirty = true; Go(3);
            }
            catch (ArgumentException ex) { error.Text = ex.Message; }
        }
        return Card(Col(Row("* auto", Txt("取得したチケットで試算", 17, Ink, true), ActionText("比較に戻る", () => Go(3))),
            Pad(Message("空欄の項目は変更しません。この試算は端末内だけで行い、Redmineへは送信しません。"), t: 12, b: 14),
            Row("90 *", Txt("案名"), title), Pad(choice, t: 12, b: 7), selected, Pad(Rule(), t: 14, b: 6),
            LineItem("本作業の残り時間（時間）", remaining),
            LineItem("未着手の作業日（yyyy-MM-dd）　前倒しは開始可能日、後ろ倒しは勤務枠を予約", day),
            LineItem("案件の希望日（yyyy-MM-dd）　合意納期を維持", target),
            LineItem("案件の優先度（大きい値を優先）", rank),
            Pad(Row("* auto", error, Id(Btn("追加して再計算", Apply, true, "plus"), "addScenario")), t: 18)));
    }

    private Period[] ReserveFrom(Worker worker, DateOnly date, decimal hours)
    {
        var calendar = new Planning.Calendar(InputPlan, []);
        int remaining = calendar.Slots(hours);
        var slots = new List<Period>();
        foreach (var (start, cap) in calendar.Open[worker.Id])
        {
            if (cap.Shift != Shift.Regular || DateOnly.FromDateTime(start) < date) continue;
            var end = start.AddMinutes(calendar.Minutes);
            if (slots.Count > 0 && slots[^1].End == start) slots[^1] = slots[^1] with { End = end };
            else slots.Add(new Period(start, end));
            if (slots[0].Day != date) break;
            if (--remaining == 0) return slots.ToArray();
        }
        throw new ArgumentException("指定日から残り作業を確保できません。勤務日と時間数を確認してください。");
    }
}
