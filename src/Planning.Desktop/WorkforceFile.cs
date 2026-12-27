using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Planning.Desktop;

// Store only local planning inputs. Changes to the underlying Redmine scope are
// deliberately not serialized as staff instructions or approvals.
internal static class WorkforceFile
{
    private sealed record Profile(int Version, string Source, Member[] Members);
    private sealed record Member(int Id, string[] Enabled, string[] Disabled, Dictionary<string, decimal> Factors,
        decimal Limit, Period[] Leave, Dictionary<DateOnly, Period[]> Shifts, Extra[] Offers);

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static string Scope(Workspace data) => data.Remote is { } remote
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remote.Server.TrimEnd('/'))))
        : data.Urgent ? "Sample-Urgent" : "Sample-Standard";

    private static Profile Capture(Workspace data)
    {
        var defaults = data.OriginalWorkers.ToDictionary(w => w.Id);
        var people = new List<Member>();
        foreach (var worker in data.CurrentInput.Workers)
        {
            if (!defaults.TryGetValue(worker.Id, out var initial))
                throw new InvalidDataException("初期設定にない担当者が含まれています。");
            var old = initial.Hours.ToLookup(p => p.Day);
            var next = worker.Hours.ToLookup(p => p.Day);
            var changes = initial.Hours.Concat(worker.Hours).Select(p => p.Day).Distinct()
                .Where(d => !next[d].SequenceEqual(old[d])).ToDictionary(d => d, d => next[d].ToArray());
            people.Add(new(worker.Id, worker.Skills.Except(initial.Skills).ToArray(),
                initial.Skills.Except(worker.Skills).ToArray(), worker.Factors?.ToDictionary() ?? [],
                worker.ExtraLimit, worker.Unavailable ?? [], changes, worker.Offers ?? []));
        }
        return new(1, Scope(data), people.ToArray());
    }

    internal static void Save(Workspace data, string path)
    {
        if (data.Stale) throw new InvalidOperationException("再同期後に設定を保存してください。");
        var snapshot = Capture(data);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal static void Load(Workspace data, string path)
    {
        if (data.Stale) throw new InvalidOperationException("再同期後に設定を読み込んでください。");
        Profile? snapshot;
        try
        {
            using var file = File.OpenRead(path);
            snapshot = JsonSerializer.Deserialize<Profile>(file, Options);
        }
        catch (JsonException) { throw new InvalidDataException("勤務設定ファイルの形式が不正です。"); }
        if (snapshot == null || snapshot.Version != 1 || snapshot.Source != Scope(data) ||
            snapshot.Members.Any(m => m == null) ||
            !snapshot.Members.Select(m => m.Id).Order().SequenceEqual(data.CurrentInput.Workers.Select(w => w.Id).Order()))
            throw new InvalidDataException("保存時と同じ接続先・担当者IDの組み合わせで読み込んでください。");
        var plan = data.CurrentInput;
        var original = data.OriginalWorkers.ToDictionary(w => w.Id);
        var restored = Restore(snapshot, plan with { Workers = plan.Workers.Select(w => original[w.Id]).ToArray() }, true);
        data.Revise(restored);
    }

    internal static Plan Carry(Workspace previous, Plan next) => Restore(Capture(previous), next, false);

    private static Plan Restore(Profile profile, Plan plan, bool fromFile)
    {
        var members = profile.Members.ToDictionary(m => m.Id);
        var now = plan.Basis.AsOf.DateTime;
        var through = now.Date.AddDays(plan.Days);
        var ticks = TimeSpan.TicksPerMinute * plan.Minutes;
        var start = new DateTime((now.Ticks + ticks - 1) / ticks * ticks);
        Worker Apply(Worker worker)
        {
            if (!members.TryGetValue(worker.Id, out var m)) return worker;
            if (m.Shifts.Any(pair => pair.Value is null || pair.Value.Any(p => p.Day != pair.Key)) ||
                m.Offers.Any(o => o == null || o.WorkerId != worker.Id || o.Hours is not { Length: > 0 }) ||
                m.Enabled.Concat(m.Disabled).Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("勤務日・担当者・工程の設定が不正です。");

            var changed = m.Shifts.Where(p => p.Key.ToDateTime(TimeOnly.MinValue) < through &&
                p.Key >= DateOnly.FromDateTime(now)).ToDictionary();
            var hours = worker.Hours.Where(p => !changed.ContainsKey(p.Day))
                .Concat(changed.Values.SelectMany(ps => ps).Where(p => p.End > start)
                    .Select(p => p.Start < start ? p with { Start = start } : p))
                .OrderBy(p => p.Start).ToArray();
            var offers = m.Offers.Where(o => o.Hours.All(p => p.Start >= start && p.End <= through)
                && (o.DayOff == null || o.DayOff > DateOnly.FromDateTime(now)))
                .Select(o => o with { Approved = !fromFile && o.Approved, Hours = [.. o.Hours] }).ToArray();
            var updated = worker with
            {
                Hours = hours, ExtraLimit = m.Limit,
                Skills = worker.Skills.Union(m.Enabled).Union(m.Factors.Keys).Except(m.Disabled).ToArray(),
                Factors = m.Factors, Offers = offers,
                Unavailable = m.Leave.Where(p => p.End > now && p.Start < through).ToArray()
            };
            CapacityRules.Validate(plan, updated);
            return updated;
        }
        return plan with { Workers = plan.Workers.Select(Apply).ToArray() };
    }
}
