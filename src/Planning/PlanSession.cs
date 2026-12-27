namespace Planning;

public sealed record Page<T>(int Total, T[] Items);

public static class Pages
{
    // Read one logical listing. Discard the entire attempt on drift or overlap.
    public static T[] Read<T, TKey>(Func<int, Page<T>> fetch, Func<T, TKey> id)
        where TKey : notnull
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var rows = new List<T>();
            var seen = new HashSet<TKey>();
            int? total = null;
            while (true)
            {
                var page = fetch(rows.Count);
                total ??= page.Total;
                if (page.Total != total || page.Total < rows.Count ||
                    page.Items.Length > page.Total - rows.Count ||
                    page.Items.Any(row => !seen.Add(id(row)))) break;
                rows.AddRange(page.Items);
                if (rows.Count == total) return rows.ToArray();
                if (page.Items.Length == 0) break;
            }
        }
        throw new InvalidDataException("再取得後も一覧の件数またはIDが不整合です。");
    }
}

public enum Revision { Local, Settings, Reservations, Time, Rules }

public sealed record SessionEntry(string Name, long Version, DateTimeOffset SyncedAt, Plan Input, Result Result);

// One session per connection and user. Loading and calculation run outside the
// lock. A newer request invalidates its predecessor before either can publish.
public sealed class PlanSession
{
    private const string Normal = "";
    private readonly object gate = new();
    private readonly Func<Plan, Change[], Result> calculate;
    private readonly Dictionary<string, long> requests = [];
    private readonly Dictionary<string, Result> published = [];
    private readonly List<SessionEntry> history = [];
    private long version;
    private int snapshot;
    private Dictionary<int, Work> prior = [];
    private Plan? input;
    private DateTimeOffset? syncedAt;

    public PlanSession(Func<Plan, Change[], Result>? calculate = null) =>
        this.calculate = calculate ?? Planner.Calculate;

    // Stage a replacement without mutating the last published session.
    public static PlanSession StartAfter(int completedSnapshots, Plan? previous)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(completedSnapshots);
        return new PlanSession
        {
            snapshot = completedSnapshots,
            prior = previous is null ? [] : Copy(previous).Works.ToDictionary(w => w.Id)
        };
    }

    public DateTimeOffset? LastSuccessAt { get { lock (gate) return syncedAt; } }
    public Result? Baseline { get { lock (gate) return published.GetValueOrDefault(Normal); } }
    public SessionEntry[] History { get { lock (gate) return history.ToArray(); } }

    public Result Sync(Func<Plan> read, DateTimeOffset completedAt, params string[] requiredProjects)
    {
        long ticket;
        lock (gate) ticket = BeginBasis();
        var received = Copy(read());
        if (requiredProjects.Except(received.Projects.Select(p => p.Id)).Any())
            throw new InvalidDataException("対象案件をすべて取得できませんでした。");

        lock (gate)
        {
            CheckVersion(Normal, ticket);
            var works = received.Works.Select(ValidateAssignment).ToArray();
            input = received = received with { Basis = received.Basis with { Snapshot = ++snapshot }, Works = works };
            syncedAt = completedAt;
        }
        return Run(Normal, ticket, received, []);
    }

    // A change of owner alone does not confirm that Redmine's planned hours
    // belong to the new worker. Keep the guard across repeated imports.
    private Work ValidateAssignment(Work task)
    {
        if (!prior.TryGetValue(task.Id, out var old)) return task;
        var estimate = task.Estimate;
        var changed = task.WorkerId != old.WorkerId;
        var previous = old.Estimate;
        var reassess = !estimate.Completed && (previous.Completed || changed && previous.IsStarted);
        var revision = Math.Max(estimate.Revision, previous.Revision + (reassess ? 1 : 0));
        return task with
        {
            Estimate = estimate with
            {
                Initial = previous.Initial ?? previous.Planned ?? estimate.Initial,
                PlannedFor = estimate.PlannedFor ?? (changed ? 0 : previous.PlannedFor),
                Revision = revision,
                Started = estimate.Started || previous.IsStarted || reassess
            }
        };
    }

    // Pass the basis of the result being edited, even if the new time differs.
    public Result Revise(Plan edited, Revision change, DateTimeOffset? asOf = null)
    {
        long ticket;
        Plan next;
        lock (gate)
        {
            if (input is null || input.Basis != edited.Basis || !input.Basis.AsOf.EqualsExact(edited.Basis.AsOf))
                throw new InvalidOperationException("編集元の基準が現行版と一致しません。");
            var basis = input.Basis;
            var updated = change switch
            {
                Revision.Local => basis with { Local = basis.Local + 1 },
                Revision.Settings => basis with { Settings = basis.Settings + 1 },
                Revision.Reservations => basis with { Reservations = basis.Reservations + 1 },
                Revision.Rules => basis with { Rules = basis.Rules + 1 },
                Revision.Time when asOf.HasValue => basis with { AsOf = asOf.Value },
                _ => throw new ArgumentException("変更の種類または基準日時を確認してください。")
            };
            next = Copy(edited) with { Basis = updated };
            ticket = BeginBasis();
            input = next;
        }
        return Run(Normal, ticket, next, []);
    }

    public Result Calculate(string name, params Change[] changes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        long ticket;
        Plan plan;
        lock (gate)
        {
            if (input is null || !published.ContainsKey(Normal))
                throw new InvalidOperationException("現行の通常案がありません。");
            plan = input;
            ticket = requests[name] = ++version;
            published.Remove(name);
        }
        return Run(name, ticket, plan, changes.Select(Copy).ToArray());
    }

    // Guard freshness only. Project-level approvals and feasibility are
    // evaluated by the caller for the particular kind of output requested.
    public Result CurrentForOutput(Result result)
    {
        lock (gate)
        {
            if (input is null || !published.ContainsKey(Normal) || input.Basis != result.Basis ||
                !published.Values.Any(current => ReferenceEquals(current, result)))
                throw new InvalidOperationException("現行の計算済み結果のみ出力できます。");
            return result;
        }
    }

    private long BeginBasis()
    {
        input = null;
        published.Clear();
        requests.Clear();
        return requests[Normal] = ++version;
    }

    private void CheckVersion(string name, long ticket)
    {
        if (requests.GetValueOrDefault(name) != ticket)
            throw new InvalidOperationException("計算中に基準または案が更新されました。");
    }

    private Result Run(string name, long ticket, Plan plan, Change[] changes)
    {
        var result = calculate(plan, changes);
        lock (gate)
        {
            CheckVersion(name, ticket);
            if (result.Basis != plan.Basis || !result.Basis.AsOf.EqualsExact(plan.Basis.AsOf))
                throw new InvalidOperationException("計算結果の基準が一致しません。");
            history.Add(new(name, ticket, syncedAt!.Value, Copy(plan), result));
            if (name == Normal) prior = plan.Works.ToDictionary(w => w.Id);
            published[name] = result;
            return result;
        }
    }

    // Records containing arrays need a snapshot at the session boundary.
    private static Plan Copy(Plan plan) => plan with
    {
        Projects = [.. plan.Projects], Works = plan.Works.Select(Copy).ToArray(),
        Links = [.. plan.Links], Bookings = [.. plan.Bookings], Holidays = plan.Holidays?.ToArray(),
        Workers = plan.Workers.Select(w => w with
        {
            Hours = [.. w.Hours], Skills = [.. w.Skills], Reserve = w.Reserve?.ToArray(),
            Unavailable = w.Unavailable?.ToArray(), Factors = w.Factors?.ToDictionary(),
            Offers = w.Offers?.Select(e => e with { Hours = [.. e.Hours] }).ToArray()
        }).ToArray()
    };

    private static Work Copy(Work work)
    {
        var e = work.Estimate;
        return work with { Estimate = e with
        {
            Entries = e.Entries?.ToArray(), Support = e.Support?.ToArray(),
            Confirmation = e.Confirmation is { } c
                ? c with { Snapshot = c.Snapshot?.ToArray(), AfterById = c.AfterById?.ToDictionary() }
                : null
        }};
    }

    private static Change Copy(Change change) => change switch
    {
        Move move => move with { To = [.. move.To] },
        Extra extra => extra with { Hours = [.. extra.Hours] },
        Insert insert => insert with { Task = Copy(insert.Task) },
        _ => change
    };
}
