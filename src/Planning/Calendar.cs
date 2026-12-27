namespace Planning;

internal readonly record struct Capacity(Shift Shift, bool Conditional = false)
{
    public bool Extra => Shift is Shift.Holiday or Shift.Overtime;
}

internal sealed class Calendar
{
    private readonly HashSet<DateOnly> holidays;
    private readonly DateTime end;
    public DateTime Now { get; }
    public int Minutes { get; }
    public decimal Unit => Minutes / 60m;
    public int Slots(decimal hours) => (int)Math.Ceiling(hours * 60m / Minutes);
    public Dictionary<int, SortedDictionary<DateTime, Capacity>> Open { get; } = [];
    public Dictionary<int, int> ExtraCaps { get; } = [];
    public DateTime[] Timeline { get; }

    public Calendar(Plan input, IEnumerable<Extra> additions)
    {
        if (input.Days is < 1 or > 3660 || input.Minutes <= 0 || 60 % input.Minutes != 0)
            throw new ArgumentException("期間または時間の刻みが不正です。");
        Minutes = input.Minutes;
        Now = input.Basis.AsOf.DateTime;
        end = Now.Date.AddDays(input.Days);
        holidays = [.. input.Holidays ?? []];
        var extra = additions.ToLookup(e => e.WorkerId);
        var timeline = new SortedSet<DateTime>();
        foreach (var w in input.Workers)
        {
            var grid = Open[w.Id] = [];
            ExtraCaps[w.Id] = (int)Math.Floor(Math.Max(0, w.ExtraLimit) * 60m / Minutes);
            foreach (var period in w.Hours)
                foreach (var t in Times(period))
                    if (Working(DateOnly.FromDateTime(t))) grid[t] = new(Shift.Regular);
            foreach (var period in w.Reserve ?? [])
                foreach (var t in Times(period))
                    if (grid.ContainsKey(t)) grid[t] = new(Shift.Reserve);
            var off = new HashSet<DateOnly>();
            foreach (var shift in extra[w.Id])
            {
                if (shift.DayOff is DateOnly d) off.Add(d);
                foreach (var period in shift.Hours)
                    foreach (var t in Times(period))
                    {
                        var kind = Working(DateOnly.FromDateTime(t)) ? Shift.Overtime : Shift.Holiday;
                        if (grid.TryGetValue(t, out var occupied))
                        {
                            if (occupied.Extra) throw new ArgumentException("追加勤務枠が重複しています。");
                            continue;
                        }
                        grid[t] = new(kind, !shift.Approved);
                    }
            }
            foreach (var blocked in w.Unavailable ?? [])
            {
                if (blocked.End <= blocked.Start) throw new ArgumentException("不在の時間帯が不正です。");
                foreach (var t in grid.Keys.Where(t => t < blocked.End && t.AddMinutes(Minutes) > blocked.Start).ToArray())
                    grid.Remove(t);
            }
            if (off.Count > 0)
                foreach (var t in grid.Keys.Where(t => off.Contains(DateOnly.FromDateTime(t))).ToArray()) grid.Remove(t);
            timeline.UnionWith(grid.Keys);
        }
        Timeline = timeline.ToArray();
    }

    public IEnumerable<DateTime> Times(Period period)
    {
        if (period.End <= period.Start) throw new ArgumentException("時間帯の終了は開始より後にしてください。");
        var from = period.Start < Now ? Now : period.Start;
        long ticks = TimeSpan.TicksPerMinute * Minutes;
        var t = new DateTime((from.Ticks + ticks - 1) / ticks * ticks);
        for (; t < end && t.AddMinutes(Minutes) <= period.End; t = t.AddMinutes(Minutes))
            yield return t;
    }

    private bool Working(DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !holidays.Contains(date);

    public DateOnly Next(DateOnly date, int delay)
    {
        do { date = date.AddDays(1); } while (!Working(date) || delay-- > 0);
        return date;
    }

    public DateOnly Previous(DateOnly date, int delay)
    {
        do { date = date.AddDays(-1); } while (!Working(date) || delay-- > 0);
        return date;
    }

    public int? Late(DateOnly? date, DateOnly? target)
    {
        if (date is null || target is null) return null;
        int count = 0;
        for (var d = target.Value; d < date.Value; )
        {
            d = d.AddDays(1);
            if (Working(d)) count++;
        }
        return count;
    }
}
