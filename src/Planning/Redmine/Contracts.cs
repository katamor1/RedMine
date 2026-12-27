namespace Planning.Redmine;

// Minimized read model. Descriptions, attachments and comments are never retained.
public sealed record RemoteProject(int Id, string Name, string Identifier);
public sealed record RemoteStatus(int Id, string Name, bool Closed);
public sealed record RemoteIssue(int Id, int ProjectId, string Subject, int StatusId, int TrackerId,
    int? WorkerId = null, string? WorkerName = null, int? ParentId = null,
    DateOnly? Start = null, DateOnly? Due = null, decimal? Planned = null, int? Progress = null,
    DateTimeOffset? ClosedOn = null, DateTimeOffset? UpdatedOn = null, int? PriorityId = null,
    IReadOnlyDictionary<int, string>? Fields = null);
public sealed record RemoteRelation(int Id, int From, int To, string Type, int Delay = 0);
public sealed record RemoteEntry(int Id, int ProjectId, int? IssueId, int UserId, DateOnly Day, decimal Hours,
    int? ActivityId = null);
public sealed record RemoteVersion(int Id, int ProjectId, DateOnly? Due);
public sealed record RedmineData(RemoteProject[] Projects, RemoteStatus[] Statuses, RemoteIssue[] Issues,
    RemoteRelation[] Relations, RemoteEntry[] Entries, RemoteVersion[] Versions);
public sealed record ReadScope(int[] ProjectIds, IReadOnlyDictionary<int, int>? VersionIds = null,
    int[]? FieldIds = null);
public sealed record ImportOptions(DateTimeOffset AsOf, Worker[] Workers,
    IReadOnlyDictionary<int, DateOnly>? Deadlines = null, int[]? CancelledStatuses = null,
    int[]? StartedStatuses = null, DateOnly[]? Holidays = null, int? StandardFieldId = null,
    int? SkillFieldId = null, int Days = 180)
{
    public int? UrgentPriorityId { get; init; }
}
public sealed record ImportResult(Plan Plan, Diagnostic[] Warnings, IReadOnlyDictionary<int, decimal> ActualByProject);
