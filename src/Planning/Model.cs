namespace Planning;

// Wall clock values in the basis's fixed local offset. Ranges are half-open.
public readonly record struct Period(DateTime Start, DateTime End)
{
    public decimal Hours => (End.Ticks - Start.Ticks) / (decimal)TimeSpan.TicksPerHour;
    public DateOnly Day => DateOnly.FromDateTime(Start);
    public static Period On(DateOnly day, int from, int to) =>
        new(day.ToDateTime(TimeOnly.MinValue).AddHours(from), day.ToDateTime(TimeOnly.MinValue).AddHours(to));
}

public sealed record Basis(int Snapshot, int Local, int Settings, int Reservations,
    DateTimeOffset AsOf, int Rules = 2);

public sealed record Project(string Id, DateOnly? Deadline, int Priority = 0,
    DateOnly? Requested = null, DateOnly? Approval = null, bool FixedDeadline = false,
    bool ApprovalUnknown = false);

public sealed record Worker(int Id, Period[] Hours, string[] Skills,
    decimal ExtraLimit = 0, Period[]? Unavailable = null, bool Complete = true,
    IReadOnlyDictionary<string, decimal>? Factors = null, Period[]? Reserve = null, Extra[]? Offers = null);

public sealed record Work(int Id, string ProjectId, int WorkerId, Estimate Estimate,
    string Skill, DateOnly? Start = null, DateOnly? Due = null, DateOnly? Earliest = null,
    bool Continuous = false, DateOnly? Finished = null, bool Required = true,
    bool Urgent = false, string? ReviewReason = null)
{
    public string? LocalTitle { get; init; }
}

public sealed record Link(int Before, int After, int Delay = 0, bool FinishOnly = false);
public enum BookingKind { Tentative, Explicit, Fixed }
public sealed record Booking(int WorkId, Period Period, BookingKind Kind);

public sealed record Plan(Basis Basis, Project[] Projects, Worker[] Workers, Work[] Works,
    Link[] Links, Booking[] Bookings, DateOnly[]? Holidays = null, int Days = 180, int Minutes = 15);

public abstract record Change;
public sealed record Move(int WorkId, Period[] To) : Change;
public sealed record Advance(int WorkId, DateOnly Start) : Change;
public sealed record Extra(int WorkerId, Period[] Hours, bool Approved = false, DateOnly? DayOff = null) : Change
{
    // A comparison created from a search remains tied to its offered hours and approval.
    public bool FromOffer { get; init; }
}
public sealed record Reassign(int WorkId, int ToWorker, decimal? Quoted = null) : Change
{
    // A fixed ramp-up allowance for a substitute on an unstarted task.
    public decimal Preparation { get; init; }
}
public sealed record Handover(int WorkId, int ToWorker, decimal Remaining, decimal Preparation,
    decimal Meeting, decimal Training, bool Authorized = false) : Change;
public sealed record Reprioritize(string ProjectId, int Priority, int WorkerId) : Change;
public sealed record RequestDate(string ProjectId, DateOnly Target) : Change;
public sealed record SetRemaining(int WorkId, decimal Hours) : Change;
public sealed record Insert(Project Project, Work Task) : Change;

public enum State { Scheduled, Conditional, Review, Conflict, Unplaced }
public enum Activity { Main, Preparation, Meeting, Training, Support }
public enum Shift { Regular, Overtime, Holiday, Reserve }

public sealed record Allocation(int WorkId, int WorkerId, Period Period, Activity Activity, Shift Shift);
public sealed record Diagnostic(string Code, string Message, int? WorkId = null, int? RelatedId = null);
public sealed record Margin(DateOnly Limit, decimal Available, decimal Required)
{
    public decimal Slack => Available - Required;
    public decimal Shortage => Math.Max(0, -Slack);
}
public sealed record WorkResult(Work Work, EffortResult Effort, State State, DateOnly? Start,
    DateOnly? Finish, Margin? Agreed, Margin? Requested);
public sealed record ProjectResult(string Id, DateOnly? Finish, State State,
    int? LateDays, int? RequestedLateDays, bool ApprovalWait);
public sealed record Result(Basis Basis, IReadOnlyDictionary<int, WorkResult> Works,
    IReadOnlyDictionary<string, ProjectResult> Projects, Allocation[] Allocations,
    Diagnostic[] Diagnostics, Change[] Changes)
{
    public decimal ExtraHours => Allocations.Where(x => x.Shift is Shift.Overtime or Shift.Holiday)
        .Sum(x => x.Period.Hours);
    public bool Feasible => Projects.Values.All(p => p.State is State.Scheduled or State.Conditional)
        && Diagnostics.All(d => d.Code != "InvalidChange" && d.Code != "FixedDeadline");
}
