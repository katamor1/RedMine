using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Planning.Redmine;

namespace Planning.Desktop;

// The API key lives only in the password control until synchronization.
internal sealed record ConnectionSettings(
    string Address = "", string Projects = "", string Members = "", string Deadlines = "",
    string Holidays = "", string Started = "", string Cancelled = "", string Standard = "",
    string SkillField = "", string DailyHours = "6", bool Confirmed = false, string UrgentPriority = "")
{
    // Keep the file contract independent of the form. Confirmation is session-only.
    private sealed record Profile(int Version, string Address, string Projects, string Members,
        string Deadlines, string Holidays, string Started, string Cancelled, string Standard,
        string SkillField, string DailyHours,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UrgentPriority = null);

    private static readonly JsonSerializerOptions ProfileOptions = new()
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private string ProfileAddress() => Validate().Root.AbsoluteUri.TrimEnd('/') + "/";

    internal ConnectionSettings WithCreatedProject(string server,int id,DateOnly? due)
    {
        // Only extend the current in-memory settings for the server that acknowledged the project.
        try
        {
            var current=Validate();
            if (id<=0 || current.Scope.ProjectIds.Contains(id) ||
                current.Root.GetLeftPart(UriPartial.Path).TrimEnd('/') != server.TrimEnd('/')) return this;
            return this with
            {
                Projects=Projects.TrimEnd()+", "+id,
                Deadlines=due==null ? Deadlines : (Deadlines.TrimEnd()+" "+id+"="+due.Value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)).Trim(),
                Confirmed=false
            };
        }
        catch (ArgumentException) { return this; }
    }

    internal void SaveProfile(string path)
    {
        var profile = new Profile(1, ProfileAddress(), Projects, Members, Deadlines, Holidays,
            Started, Cancelled, Standard, SkillField, DailyHours,
            string.IsNullOrWhiteSpace(UrgentPriority) ? null : UrgentPriority);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profile, ProfileOptions);
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal static ConnectionSettings LoadProfile(string path)
    {
        using var file = File.OpenRead(path);
        try
        {
            var profile = JsonSerializer.Deserialize<Profile>(file, ProfileOptions);
            if (profile is not { Version: 1 })
                throw new InvalidDataException("対応していない接続設定ファイルです。");
            var settings = new ConnectionSettings(profile.Address, profile.Projects, profile.Members,
                profile.Deadlines, profile.Holidays, profile.Started, profile.Cancelled, profile.Standard,
                profile.SkillField, profile.DailyHours, Confirmed: false, UrgentPriority: profile.UrgentPriority ?? "");
            return settings with { Address = settings.ProfileAddress() };
        }
        catch (JsonException) { throw new InvalidDataException("接続設定ファイルの形式が不正です。"); }
        catch (ArgumentException ex) { throw new InvalidDataException(ex.Message); }
    }

    private static int Positive(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new ArgumentException("IDは正の整数で入力してください。");

    private static string[] Split(string input) => input.Split(
        [',', '、', '，', ' ', '　', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

    private static int[] Ids(string input) => Split(input).Select(Positive).Distinct().Order().ToArray();

    internal static DateOnly ParseDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day : throw new ArgumentException("日付は yyyy-MM-dd 形式で指定してください。");

    private sealed record Inputs(Uri Root, ReadScope Scope, int[] Members, int Hours,
        Dictionary<int, DateOnly> Due, int[] Cancelled, int[] Started, DateOnly[] Holidays,
        int? Standard, int? Skill, int? UrgentPriorityId);

    private Inputs Validate()
    {
        if (!Uri.TryCreate(Address.Trim(), UriKind.Absolute, out var root) ||
            !root.IsWellFormedOriginalString() || root.Host.Length == 0 ||
            root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0 ||
            !(root.Scheme == Uri.UriSchemeHttps || (root.Scheme == Uri.UriSchemeHttp &&
              root.IdnHost is "localhost" or "127.0.0.1" or "::1")))
            throw new ArgumentException("認証情報・クエリ・フラグメントを含まないRedmineのHTTPSルートURLを指定してください。HTTPはローカル環境のみ利用できます。");
        var projects = Ids(Projects);
        if (projects.Length == 0) throw new ArgumentException("プロジェクトIDを1件以上指定してください。");
        var members = Ids(Members);
        if (Confirmed && members.Length == 0) throw new ArgumentException("勤務を確認した個人のユーザーIDを指定してください。");
        if (!int.TryParse(DailyHours, out var hours) || hours is < 1 or > 8)
            throw new ArgumentException("通常勤務枠は1～8の整数で指定してください。");
        var started = Ids(Started);
        var cancelled = Ids(Cancelled);
        if (started.Intersect(cancelled).Any()) throw new ArgumentException("作業中と取消に同じステータスを指定できません。");
        var due = new Dictionary<int, DateOnly>();
        var versions = new Dictionary<int, int>();
        foreach (var item in Split(Deadlines))
        {
            var kv = item.Split('=');
            if (kv.Length != 2) throw new ArgumentException("合意納期は「案件ID=yyyy-MM-dd」または「案件ID=v版ID」で入力してください。");
            int id = Positive(kv[0]);
            if (!projects.Contains(id) || due.ContainsKey(id) || versions.ContainsKey(id))
                throw new ArgumentException("合意納期の案件IDが対象外または重複しています。");
            if (kv[1].StartsWith('v')) versions.Add(id, Positive(kv[1][1..]));
            else due.Add(id, ParseDate(kv[1]));
        }

        int? standard = string.IsNullOrWhiteSpace(Standard) ? null : Positive(Standard.Trim());
        int? skill = string.IsNullOrWhiteSpace(SkillField) ? null : Positive(SkillField.Trim());
        int? urgent = null;
        if (!string.IsNullOrWhiteSpace(UrgentPriority))
        {
            if (!int.TryParse(UrgentPriority.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
                throw new ArgumentException("緊急の優先度IDは正の整数を1件指定してください。");
            urgent = id;
        }
        if (standard != null && standard == skill) throw new ArgumentException("標準工数と工程のカスタムフィールドは別のIDを指定してください。");
        var fields = new[] { standard, skill }.OfType<int>().ToArray();
        var holidays = Split(Holidays).Select(ParseDate).Distinct().ToArray();
        return new(root, new ReadScope(projects, versions, fields), members, hours,
            due, cancelled, started, holidays, standard, skill, urgent);
    }

    internal (Uri Root, ReadScope Scope, ImportOptions Options) Parse(DateTimeOffset asOf)
    {
        var input = Validate();
        var hours = input.Hours;
        var first = DateOnly.FromDateTime(asOf.DateTime);
        var shifts = new List<Period>();
        const int horizon = 180;
        for (int i = 0; i < horizon; i++)
        {
            var day = first.AddDays(i);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || input.Holidays.Contains(day)) continue;
            shifts.Add(Period.On(day, 9, 9 + Math.Min(3, hours)));
            if (hours > 3) shifts.Add(Period.On(day, 13, 13 + hours - 3));
        }
        // Exclude elapsed time from both the capacity display and the plan.
        var now = asOf.DateTime;
        var next = new DateTime((now.Ticks + TimeSpan.TicksPerMinute * 15 - 1) /
            (TimeSpan.TicksPerMinute * 15) * (TimeSpan.TicksPerMinute * 15));
        var remaining = shifts.Where(p => p.End > next).Select(p => p.Start < next ? p with { Start = next } : p).ToArray();
        var workers = input.Members.Select(id => new Worker(id, remaining.ToArray(), [], Complete: Confirmed)).ToArray();
        return (input.Root, input.Scope, new ImportOptions(asOf, workers, input.Due, input.Cancelled,
            input.Started, input.Holidays, input.Standard, input.Skill, horizon)
            { UrgentPriorityId = input.UrgentPriorityId });
    }
}
