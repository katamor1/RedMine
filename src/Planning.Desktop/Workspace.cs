using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Planning.Examples;

namespace Planning.Desktop;

public sealed record Scenario(string Name, Result Result, bool Preset, bool FromSearch = false);

// Only sample inputs and operations may be persisted. Redmine data stays in memory.
public sealed partial class Workspace
{
    private const string DefaultName = "通常勤務";
    private const int Format = 1;
    private sealed record Draft(string Name, Change[] Changes, bool FromSearch = false);
    private sealed record Document(int Version, bool Urgent, Plan Plan, Plan? Previous,
        Draft[] Custom, string Selected, Draft? PriorChoice = null);
    private sealed record View(bool Urgent, Plan Input, Plan? Prior, Result? Previous,
        PlanSession Session, List<Scenario> Scenarios, Scenario Selected, Scenario? PriorChoice);
    private View view;

    public Workspace(bool urgent = false) => view = Example(urgent);
    private Workspace(Document data)
    {
        view = Build(data);
        Names.SetLocalTitles(view.Input);
    }

    public bool Urgent => view.Urgent;
    // Editors receive their own arrays. In-place edits must not change the
    // baseline or its reservations until Revise succeeds.
    public Plan Plan => view.Input with
    {
        Projects = [.. view.Input.Projects],
        Links = [.. view.Input.Links],
        Bookings = [.. view.Input.Bookings],
        Holidays = view.Input.Holidays?.ToArray(),
        Workers = view.Input.Workers.Select(w => w with
        {
            Hours = [.. w.Hours],
            Skills = [.. w.Skills],
            Factors = w.Factors?.ToDictionary(),
            Offers = w.Offers?.Select(e => e with { Hours = [.. e.Hours] }).ToArray(),
            Unavailable = w.Unavailable?.ToArray(),
            Reserve = w.Reserve?.ToArray()
        }).ToArray(),
        Works = view.Input.Works.Select(w => w with
        {
            Estimate = w.Estimate with
            {
                Entries = w.Estimate.Entries?.ToArray(),
                Support = w.Estimate.Support?.ToArray(),
                Confirmation = w.Estimate.Confirmation is { } c
                    ? c with { Snapshot = c.Snapshot?.ToArray(), AfterById = c.AfterById?.ToDictionary() }
                    : null
            }
        }).ToArray()
    };
    public Result Normal => view.Scenarios[0].Result;
    public Result? Previous => view.Previous;
    public Scenario? PreviousSelection => view.PriorChoice;
    public IReadOnlyList<Scenario> Scenarios => view.Scenarios.AsReadOnly();
    public Scenario Selected => view.Selected;

    public void Reset(bool urgent)
    {
        if (Remote != null) throw new InvalidOperationException("実データをサンプルに置き換えられません。");
        view = Example(urgent);
        Names.SetLocalTitles(view.Input);
    }

    public void Select(string name) => view = view with { Selected = Find(view.Scenarios, name) };

    public void Add(string name, params Change[] changes) => AddDraft(name, changes, false);

    internal void AddRecommendation(string name, Change[] changes) => AddDraft(name,
        changes.Select(c => c is Extra e ? e with { FromOffer = true } : c).ToArray(), true);

    private void AddDraft(string name, Change[] changes, bool fromSearch)
    {
        RequireCurrent();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(changes);
        var added = Calculate(view.Session, view.Scenarios, new(name.Trim(), changes, fromSearch), false);
        view = view with { Selected = added };
    }

    public void Remove(string name)
    {
        RequireCurrent();
        var item = Find(view.Scenarios, name);
        if (item.Preset) throw new InvalidOperationException("標準の比較案は削除できません。");
        view.Scenarios.Remove(item);
        if (Selected == item) Select(DefaultName);
    }

    public void Revise(Plan plan)
    {
        RequireCurrent();
        var basis = Normal.Basis;
        if (plan.Basis != basis || !basis.AsOf.EqualsExact(plan.Basis.AsOf))
            throw new InvalidOperationException("最新の基準から編集し直してください。");
        var next = basis with
        {
            Local = checked(basis.Local + 1),
            Reservations = plan.Bookings.SequenceEqual(view.Input.Bookings)
                ? basis.Reservations : checked(basis.Reservations + 1)
        };
        // Build in isolation so a failure cannot publish a mix of old and new scenarios.
        if (Remote != null)
        {
            view = Imported(plan with { Basis = next }, this, next.Snapshot, true);
            return;
        }
        view = Build(new(Format, Urgent, plan with { Basis = next }, view.Input, Custom(), Selected.Name),
            Normal, Selected.Result == Normal ? null : Selected);
        Names.SetLocalTitles(view.Input);
    }

    public Comparison Compare()
    {
        RequireCurrent();
        if (Remote?.Warnings.Length > 0) throw new InvalidOperationException("Redmine連携の確認事項を解消して再同期してください。");
        if (!Normal.Feasible) throw new InvalidOperationException("通常勤務の未解決の条件を確認してください。");
        return Planner.Compare(view.Input,
            view.Session.CurrentForOutput(Normal), view.Session.CurrentForOutput(Selected.Result));
    }

    private Draft[] Custom() => view.Scenarios.Where(s => !s.Preset)
        .Select(s => new Draft(s.Name, s.Result.Changes, s.FromSearch)).ToArray();

    private static View Example(bool urgent)
    {
        var plan = urgent ? Samples.Urgent() : Samples.Standard();
        var previous = urgent ? null : plan with
        {
            Basis = plan.Basis with { Local = 0 },
            Works = plan.Works.Select(w => w.Id != 101 ? w : w with
            {
                Estimate = w.Estimate with { Confirmation = w.Estimate.Confirmation! with { Hours = 20 } }
            }).ToArray()
        };
        return Build(new(Format, urgent, plan, previous, [], DefaultName));
    }

    private static Draft[] Presets(bool urgent)
    {
        if (urgent) return
        [
            new("割り込み受入", [Samples.Rush()]),
            new("レビュー代行", [Samples.Rush(), new Reassign(302, 4, 6)])
        ];
        var saturday = new Extra(1, [Samples.Slot(6, 9, 12), Samples.Slot(6, 13, 14)]);
        return
        [
            new("Bの作業を移動", [Samples.MoveB()]),
            new("平日残業", [new Extra(1, [Samples.Slot(3, 16, 18), Samples.Slot(5, 16, 18)])]),
            new("休日勤務", [saturday]),
            new("休日勤務＋振替", [saturday with { DayOff = Samples.Day(8) }]),
            new("途中交代", [new Handover(101, 2, 18, 1, 2, 3, Authorized: true)]),
            new("レビュー前倒し", [new SetRemaining(101, 14), new Advance(102, Samples.Day(8))])
        ];
    }

    private static View Build(Document data, Result? previous = null, Scenario? priorChoice = null)
    {
        if (data.Version != Format) throw new InvalidDataException("保存形式のバージョンが異なります。");
        Validate(data.Plan, data.Urgent);
        if (data.Previous is { } prior)
        {
            Validate(prior, data.Urgent);
            if (data.PriorChoice is { } old)
            {
                // Replay the old selection in its own session. It can never be
                // offered by the current session for export.
                var archived = new PlanSession();
                previous = archived.Sync(() => prior, prior.Basis.AsOf);
                priorChoice = Calculate(archived, [], old, false);
            }
            else previous ??= Planner.Calculate(prior);
        }
        var session = new PlanSession();
        var normal = session.Sync(() => data.Plan, data.Plan.Basis.AsOf);
        var input = session.History[0].Input;
        var scenarios = new List<Scenario> { new(DefaultName, normal, true) };
        foreach (var item in Presets(data.Urgent)) Calculate(session, scenarios, item, true);
        foreach (var item in data.Custom) Calculate(session, scenarios, item, false);
        return new(data.Urgent, input, data.Previous, previous, session, scenarios, Find(scenarios, data.Selected), priorChoice);
    }

    private static Scenario Find(List<Scenario> items, string name) =>
        items.Find(s => s.Name == name) ?? throw new ArgumentException("指定した案がありません。");

    private static Scenario Calculate(PlanSession session, List<Scenario> items, Draft draft, bool preset)
    {
        if (draft is null || string.IsNullOrWhiteSpace(draft.Name) || draft.Name != draft.Name.Trim()
            || draft.Name.Any(char.IsControl) || items.Any(s => s.Name.Equals(draft.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("空欄・改行・重複のない案名を入力してください。");
        foreach (var change in draft.Changes)
        {
            if (change is null || change is Move move && !Valid(move.To) ||
                change is Extra extra && !Valid(extra.Hours) ||
                change is Insert insert && !Valid(insert.Task))
                throw new ArgumentException("案の操作または指定した時間帯が不正です。");
        }
        var scenario = new Scenario(draft.Name, session.Calculate(draft.Name, draft.Changes), preset, draft.FromSearch);
        items.Add(scenario);
        return scenario;
    }

    private static bool Valid(Period[] periods) => periods.All(p => p.End > p.Start);

    private static bool Valid(Work work) => work is { Estimate: { Progress: >= 0 and <= 100 } }
        && !string.IsNullOrWhiteSpace(work.Skill) && !string.IsNullOrWhiteSpace(work.ProjectId)
        && Enum.IsDefined(work.Estimate.Meaning)
        && work.Estimate.Entries?.Any(e => e is null || e.Hours < 0) != true
        && work.Estimate.Support?.Any(e => e is null || e.Hours < 0) != true
        && work.Estimate.Confirmation?.Snapshot?.Any(e => e is null || e.Hours < 0) != true;

    private static void Validate(Plan plan, bool urgent)
    {
        var example = urgent ? Samples.Urgent() : Samples.Standard();
        if (plan.Basis.Rules != example.Basis.Rules || plan.Basis.Snapshot != example.Basis.Snapshot ||
            plan.Basis.Local < 0 || plan.Basis.Reservations < 0 || plan.Basis.Settings < 0)
            throw new InvalidDataException("例題の取得番号または計算の版が不正です。");
        if (plan.Projects.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id)) ||
            plan.Workers.Any(w => w is null || w.Id <= 0 || w.ExtraLimit < 0 || !Valid(w.Hours)
                || !Valid(w.Unavailable ?? []) || !Valid(w.Reserve ?? []) || w.Skills.Any(string.IsNullOrWhiteSpace)
                || w.Offers?.Any(o => o == null || o.WorkerId != w.Id || o.Hours is not { Length: > 0 } || !Valid(o.Hours)) == true) ||
            plan.Works.Any(w => !Valid(w)) || plan.Links.Any(l => l is null || l.Delay is < 0 or > 3660))
            throw new InvalidDataException("案件・勤務枠・作業・関連の入力を確認してください。");
        var projects = plan.Projects.Select(p => p.Id).ToHashSet();
        var workers = plan.Workers.Select(w => w.Id).ToHashSet();
        var works = plan.Works.Select(w => w.Id).ToHashSet();
        if (projects.Count != plan.Projects.Length || workers.Count != plan.Workers.Length ||
            works.Count != plan.Works.Length || example.Projects.Any(p => !projects.Contains(p.Id)) ||
            example.Workers.Any(w => !workers.Contains(w.Id)) ||
            example.Works.Any(w => !plan.Works.Any(task => task.Id == w.Id && task.ProjectId == w.ProjectId)) ||
            plan.Works.Any(w => !projects.Contains(w.ProjectId) || w.WorkerId != 0 && !workers.Contains(w.WorkerId)) ||
            projects.Except(plan.Works.Select(w => w.ProjectId)).Any() ||
            plan.Bookings.Any(b => b is null || !works.Contains(b.WorkId) ||
                !Enum.IsDefined(b.Kind) || b.Period.End <= b.Period.Start))
            throw new InvalidDataException("案件・担当者・作業のIDまたは予約先を確認してください。");
    }

    // The discriminator is an explicit allow-list. No assembly-qualified type names are read.
    private static readonly JsonSerializerOptions Json = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    if (info.Type != typeof(Change)) return;
                    info.PolymorphismOptions = new()
                    {
                        DerivedTypes =
                        {
                            new(typeof(Move), "move"), new(typeof(Advance), "advance"),
                            new(typeof(Extra), "extra"), new(typeof(Reassign), "reassign"),
                            new(typeof(Handover), "handover"), new(typeof(Reprioritize), "priority"),
                            new(typeof(RequestDate), "target"), new(typeof(SetRemaining), "remaining"),
                            new(typeof(Insert), "insert")
                        }
                    };
                }
            }
        }
    };

    public void Save(string path)
    {
        if (Remote != null) throw new InvalidOperationException("Redmineのデータは計画ファイルに保存できません。");
        var target = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        var data = new Document(Format, Urgent, view.Input, view.Prior, Custom(), Selected.Name,
            PreviousSelection is { } old ? new Draft(old.Name, old.Result.Changes, old.FromSearch) : null);
        Validate(data.Plan, data.Urgent);
        // The temporary file is on the same volume as the target. Only replace
        // the existing document after serialization and flushing have succeeded.
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, data, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static Workspace Load(string path)
    {
        using var file = File.OpenRead(path);
        try
        {
            var data = JsonSerializer.Deserialize<Document>(file, Json)
                ?? throw new InvalidDataException("保存データが空です。");
            return new Workspace(data);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("保存データの形式・条件を確認してください。", e);
        }
    }
}
