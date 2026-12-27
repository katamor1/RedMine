using System.Globalization;

namespace Planning.Desktop;

// A day may have several disjoint periods (for example, before and after lunch).
// A line of additional hours is one indivisible choice of approval and day off.
internal static class CapacityRules
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    internal static string CalendarText(IEnumerable<Period> periods, DateOnly first, bool leave = false) =>
        string.Join(Environment.NewLine, periods.Where(p => p.Day >= first).OrderBy(p => p.Start)
            .GroupBy(p => p.Day).Select(g => leave && g.Count() == 1 && g.First().Hours == 24
                ? Date(g.Key) : $"{Date(g.Key)} {Ranges(g)}"));

    internal static string OfferText(IEnumerable<Extra> offers) =>
        string.Join(Environment.NewLine, offers.Select(e =>
            $"{Date(e.Hours[0].Day)} {Ranges(e.Hours)} {(e.Approved ? "承認済" : "未承認")}" +
            (e.DayOff is DateOnly day ? " " + Date(day) : "")));

    private static string Date(DateOnly day) => day.ToString("yyyy-MM-dd", Culture);
    private static string Ranges(IEnumerable<Period> periods) => string.Join(" ", periods.Select(p =>
        p.Start.ToString("HH:mm", Culture) + "-" +
        (p.End.TimeOfDay == TimeSpan.Zero ? "24:00" : p.End.ToString("HH:mm", Culture))));

    // Only stage the edited text. The regular Apply action validates the entire
    // worker, including any new conflicts with leave and approved extra hours.
    internal static string Weekday(Plan plan, Worker person, string text, DayOfWeek weekday, string? template)
    {
        var first = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var draft = Read(plan, person, [], "0", text, "", "");
        var periods = draft.Hours.Where(p => p.Day.DayOfWeek != weekday).ToList();
        if (template != null)
        {
            var spans = template.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (spans.Length == 0) throw new ArgumentException("時間帯を入力するか、休業を選択してください。");
            for (int i = 0; i < plan.Days; i++)
            {
                var day = first.AddDays(i);
                if (day.DayOfWeek == weekday && plan.Holidays?.Contains(day) != true)
                    periods.AddRange(spans.Select(span => ParseRange(day, span)));
            }
        }
        Validate(plan, draft with { Hours = periods.ToArray() });
        return CalendarText(periods, first);
    }

    internal static Worker Read(Plan plan, Worker person, IEnumerable<(string Skill, string Factor)> skills,
        string limit, string hours, string leave, string offers)
    {
        var first = DateOnly.FromDateTime(plan.Basis.AsOf.DateTime);
        var last = first.AddDays(plan.Days - 1);
        var enabled = new List<string>();
        var factors = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (skill, factor) in skills)
        {
            enabled.Add(skill);
            if (string.IsNullOrWhiteSpace(factor)) continue;
            if (!decimal.TryParse(factor.Trim(), NumberStyles.AllowDecimalPoint, Culture, out var number) || number <= 0)
                throw new ArgumentException($"工程「{skill}」の能力係数は正の数値または空欄にしてください。");
            factors.Add(skill, number);
        }
        if (!decimal.TryParse(limit.Trim(), NumberStyles.AllowDecimalPoint, Culture, out var cap))
            throw new ArgumentException("追加勤務上限は0以上の時間数で入力してください。");

        var regular = person.Hours.Where(p => p.Day < first).ToList();
        var absent = (person.Unavailable ?? []).Where(p => p.Day < first).ToList();
        var extra = new List<Extra>();
        ParseLines(hours, "通常勤務", regular);
        ParseLines(leave, "休暇・不在", absent);
        ParseLines(offers, "追加勤務", null);
        var next = person with
        {
            Skills = enabled.ToArray(), Factors = factors.Count == 0 ? null : factors,
            ExtraLimit = cap,
            Hours = regular.OrderBy(p => p.Start).ToArray(),
            Unavailable = absent.OrderBy(p => p.Start).ToArray(),
            Offers = extra.ToArray()
        };
        Validate(plan, next);
        var now = plan.Basis.AsOf.DateTime;
        long tick = TimeSpan.TicksPerMinute * plan.Minutes;
        var start = new DateTime((now.Ticks + tick - 1) / tick * tick);
        return next with { Hours = next.Hours.Where(p => p.Day < first || p.End > start)
            .Select(p => p.Day == first && p.Start < start ? p with { Start = start } : p).ToArray() };

        void ParseLines(string input, string label, List<Period>? destination)
        {
            using var reader = new System.IO.StringReader(input);
            int line = 0;
            while (reader.ReadLine() is { } value)
            {
                line++;
                if (string.IsNullOrWhiteSpace(value)) continue;
                try
                {
                    var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    var day = ConnectionSettings.ParseDate(parts[0]);
                    if (day < first || day > last)
                        throw new ArgumentException($"{Date(first)} ～ {Date(last)} の日付を入力してください。");
                    if (parts.Length == 1 && destination == absent)
                    {
                        absent.Add(Period.On(day, 0, 24));
                        continue;
                    }
                    int end = parts.Length;
                    bool approved = false;
                    DateOnly? dayOff = null;
                    if (destination == null)
                    {
                        if (end >= 4 && parts[^2] is "承認済" or "未承認")
                            dayOff = ConnectionSettings.ParseDate(parts[--end]);
                        if (end < 3 || parts[end - 1] is not ("承認済" or "未承認"))
                            throw new ArgumentException("時間帯の後に「承認済」か「未承認」、必要なら続けて振替日を指定してください。");
                        approved = parts[--end] == "承認済";
                    }
                    if (end < 2) throw new ArgumentException("日付の後に時間帯を入力してください。");
                    var periods = parts[1..end].Select(range => ParseRange(day, range)).ToArray();
                    if (destination != null) destination.AddRange(periods);
                    else extra.Add(new Extra(person.Id, periods, approved, dayOff));
                }
                catch (ArgumentException ex) { throw new ArgumentException($"{label} {line}行目　{ex.Message}"); }
            }
        }
    }

    private static Period ParseRange(DateOnly day, string value)
    {
        var times = value.Split('-');
        if (times.Length != 2 || !TimeOnly.TryParseExact(times[0], "HH:mm", Culture, DateTimeStyles.None, out var from))
            throw new ArgumentException("時間帯は 09:00-12:00 の形式で入力してください。");
        var end = times[1] == "24:00" ? day.AddDays(1).ToDateTime(TimeOnly.MinValue) :
            TimeOnly.TryParseExact(times[1], "HH:mm", Culture, DateTimeStyles.None, out var to)
                ? day.ToDateTime(to) : throw new ArgumentException("終了時刻は 00:00 ～ 24:00 で指定してください。");
        if (end <= day.ToDateTime(from)) throw new ArgumentException("終了は同日の開始より後にしてください。");
        return new(day.ToDateTime(from), end);
    }

    internal static void Validate(Plan plan, Worker worker)
    {
        var now = plan.Basis.AsOf.DateTime;
        var end = now.Date.AddDays(plan.Days);
        var tick = TimeSpan.TicksPerMinute * plan.Minutes;
        bool Closed(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            plan.Holidays?.Contains(day) == true;
        if (worker.ExtraLimit < 0 || worker.ExtraLimit > 24m * plan.Days || worker.ExtraLimit * 60 % plan.Minutes != 0)
            throw new ArgumentException($"追加勤務上限は0から{24 * plan.Days}時間まで、{plan.Minutes}分単位で指定してください。");
        var skills = worker.Skills.ToHashSet(StringComparer.Ordinal);
        if (skills.Count != worker.Skills.Length || skills.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("担当工程の空欄と重複を確認してください。");
        if (worker.Factors is { } factors)
            foreach (var (skill, value) in factors)
            {
                // Keep the converted slot count representable for unstarted work.
                var standard = plan.Works.Where(w => w.Skill == skill && !w.Estimate.IsStarted && !w.Estimate.Completed)
                    .Select(w => w.Estimate.Standard ?? 0m).DefaultIfEmpty().Max();
                if (!skills.Contains(skill) || value <= 0 || value > int.MaxValue * (plan.Minutes / 60m) / Math.Max(1, standard))
                    throw new ArgumentException($"工程「{skill}」の担当可否と能力係数を確認してください。");
            }

        var regular = Check(worker.Hours, "通常勤務");
        var absent = Check(worker.Unavailable ?? [], "休暇・不在");
        foreach (var p in regular)
            if (Closed(p.Day))
                throw new ArgumentException($"{Date(p.Day)} は土日または会社休日です。休日勤務は追加勤務に入力してください。");
        var offers = worker.Offers ?? [];
        foreach (var offer in offers)
        {
            if (offer == null || offer.WorkerId != worker.Id || offer.Hours is not { Length: > 0 } ||
                offer.Hours.Any(p => p.Day != offer.Hours[0].Day || p.Start < now))
                throw new ArgumentException("追加勤務は本人の基準時刻以降の時間帯を1日ごとに指定してください。");
            if (offer.DayOff is DateOnly day &&
                (day <= DateOnly.FromDateTime(now) || day == offer.Hours[0].Day ||
                 !regular.Any(p => p.Day == day) || absent.Any(p => p.Day == day)))
                throw new ArgumentException($"振替日 {Date(day)} は基準日の翌日以降で、勤務枠があり、不在や追加勤務のない日を指定してください。");
        }
        var additions = Check(offers.SelectMany(e => e.Hours), "追加勤務");
        var blocked = regular.Concat(absent).OrderBy(p => p.Start).ToArray();
        var off = offers.Select(e => e.DayOff).OfType<DateOnly>().ToHashSet();
        int index = 0;
        foreach (var p in additions)
        {
            while (index < blocked.Length && blocked[index].End <= p.Start) index++;
            if (off.Contains(p.Day) || index < blocked.Length && blocked[index].Start < p.End)
                throw new ArgumentException($"{Date(p.Day)} の追加勤務が通常勤務・休暇・不在・振替日のいずれかと重なっています。");
        }

        Period[] Check(IEnumerable<Period> periods, string label)
        {
            var sorted = periods.OrderBy(p => p.Start).ToArray();
            DateTime previousEnd = default;
            foreach (var p in sorted)
            {
                if (p.End <= p.Start || p.End > end || p.End > p.Start.Date.AddDays(1) ||
                    p.Start.Ticks % tick != 0 || p.End.Ticks % tick != 0)
                    throw new ArgumentException($"{Date(p.Day)} の{label}は計算期間内で、同日の{plan.Minutes}分単位で指定してください。");
                if (p.Start < previousEnd)
                    throw new ArgumentException($"{Date(p.Day)} の{label}が重複しています。");
                previousEnd = p.End;
            }
            return sorted;
        }
    }
}
