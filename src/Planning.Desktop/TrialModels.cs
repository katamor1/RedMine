namespace Planning.Desktop;

// Minimized records for a before/after comparison. No API key or project names.
internal sealed record TrialTicket(int Id, DateTimeOffset? Closed);
internal sealed record TrialProject(int Id, DateOnly? Forecast, DateOnly? Registered, DateOnly? Deadline,
    decimal? ForecastHours, decimal ActualHours, TrialTicket[] Tickets, DateOnly? Manual = null);
internal sealed record TrialRun(int Version, string Source, DateTimeOffset AsOf, TrialProject[] Projects,
    decimal? ManualMinutes = null, decimal? ReplanMinutes = null, int? ManualChecks = null,
    int? ReplanChecks = null, int? ManualRevisions = null, int? ReplanRevisions = null);
internal sealed record TrialRow(TrialProject Baseline, string Status, DateOnly? Actual = null,
    decimal? Hours = null, bool DeadlineChanged = false)
{
    public int? Error => Actual?.DayNumber - Baseline.Forecast?.DayNumber;
    public int? RegisteredError => Actual?.DayNumber - Baseline.Registered?.DayNumber;
    public int? ManualError => Actual?.DayNumber - Baseline.Manual?.DayNumber;
    public decimal? HoursError => Hours - Baseline.ForecastHours;
    public bool? Missed => Actual.HasValue && Baseline.Deadline.HasValue && Baseline.Forecast.HasValue
        ? Actual > Baseline.Deadline && Baseline.Forecast <= Baseline.Deadline : null;
}
