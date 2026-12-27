using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Planning.Desktop;

internal static class Trial
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = true
    };

    public static TrialRun Capture(Workspace workspace)
    {
        var info = workspace.Remote;
        if (info == null || workspace.Hold != null || !workspace.Normal.Feasible)
            throw new InvalidOperationException("確認事項を解消したRedmine同期結果が必要です。");
        var input = workspace.CurrentInput;
        var issues = info.Data.Issues.ToDictionary(i => i.Id);
        var projects = new List<TrialProject>();
        foreach (var project in input.Projects)
        {
            int id = int.Parse(project.Id, CultureInfo.InvariantCulture);
            var works = input.Works.Where(w => w.ProjectId == project.Id && w.Required).OrderBy(w => w.Id).ToArray();
            var tickets = works.Select(w => new TrialTicket(w.Id,
                w.Estimate.Completed ? issues[w.Id].ClosedOn : null)).ToArray();
            var actual = info.ActualByProject[id];
            var remaining = works.Select(w => workspace.Normal.Works[w.Id].Effort)
                .Aggregate((decimal?)0, (sum, e) => sum + e.Remaining + e.Support);
            var registered = works.All(w => w.Due.HasValue) ? works.Max(w => w.Due) : null;
            projects.Add(new(id, workspace.Normal.Projects[project.Id].Finish, registered,
                project.Deadline, actual + remaining, actual, tickets));
        }
        var source = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(info.Server.TrimEnd('/'))));
        var result = new TrialRun(1, source, info.Finished, projects.ToArray());
        Validate(result);
        return result;
    }

    private static void Validate(TrialRun run)
    {
        if (run.Version != 1 || run.Source is not { Length: 64 } || !run.Source.All(Uri.IsHexDigit) ||
            run.AsOf == default || run.Projects is not { Length: > 0 } ||
            run.ManualMinutes < 0 || run.ReplanMinutes < 0 || run.ManualChecks < 0 || run.ReplanChecks < 0 ||
            run.ManualRevisions < 0 || run.ReplanRevisions < 0)
            throw new InvalidDataException("試験記録の版、接続先、取得日時、計測値を確認してください。");
        var ids = new HashSet<int>();
        var tickets = new HashSet<int>();
        foreach (var p in run.Projects)
        {
            if (p == null || p.Id <= 0 || !ids.Add(p.Id) || p.ActualHours < 0 || p.ForecastHours < 0 ||
                p.Tickets is not { Length: > 0 } || p.Tickets.Any(t => t == null || t.Id <= 0 || !tickets.Add(t.Id) || t.Closed > run.AsOf))
                throw new InvalidDataException("案件またはチケットのID、工数、完了日時が不正です。");
        }
    }

    public static void Save(TrialRun run, string file)
    {
        Validate(run);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(run, Json);
        // Never overwrite the original observation with a later one.
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }

    public static TrialRun Load(string file)
    {
        try
        {
            using var input = File.OpenRead(file);
            var run = JsonSerializer.Deserialize<TrialRun>(input, Json) ?? throw new InvalidDataException("記録が空です。");
            Validate(run);
            return run;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Replanの試験記録を開いてください。");
        }
    }

    public static TrialRow[] Compare(TrialRun before, TrialRun after)
    {
        Validate(before);
        Validate(after);
        if (before.Source != after.Source || before.AsOf >= after.AsOf)
            throw new InvalidDataException("同じ接続先で、予測時点より後に取得した記録を指定してください。");
        var results = after.Projects.ToDictionary(p => p.Id);
        TrialRow Match(TrialProject p)
        {
            if (p.Tickets.All(t => t.Closed != null)) return new(p, "予測時点で完了済み");
            if (p.Forecast == null) return new(p, "予測なし");
            if (!results.TryGetValue(p.Id, out var latest)) return new(p, "案件未取得");
            var tickets = latest.Tickets.ToDictionary(t => t.Id);
            if (p.Tickets.Length != tickets.Count || p.Tickets.Any(t => !tickets.ContainsKey(t.Id)))
                return new(p, "工程の追加・除外");
            if (p.Tickets.Any(t => t.Closed != null && t.Closed != tickets[t.Id].Closed))
                return new(p, "再開・完了日訂正");
            if (p.Tickets.Any(t => t.Closed == null && tickets[t.Id].Closed <= before.AsOf))
                return new(p, "基準以前の完了を後日登録");
            if (latest.Tickets.Any(t => t.Closed == null)) return new(p, "未完了");
            var last = latest.Tickets.Max(t => t.Closed)!.Value.ToOffset(TimeSpan.FromHours(9));
            var date = DateOnly.FromDateTime(last.DateTime);
            bool corrected = latest.ActualHours < p.ActualHours;
            return new(p, corrected ? "工数訂正・日付のみ" : "比較済み", date,
                corrected ? null : latest.ActualHours, p.Deadline != latest.Deadline);
        }
        return before.Projects.Select(Match).ToArray();
    }

    public static decimal? MeanAbsolute(IEnumerable<int?> values)
    {
        var valid = values.OfType<int>().ToArray();
        return valid.Length == 0 ? null : valid.Average(v => Math.Abs((decimal)v));
    }

    public static string Csv(TrialRun before, TrialRun after)
    {
        var rows = Compare(before, after);
        var output = new StringBuilder("予測取得日時,実績取得日時,案件ID,区分,当時の合意納期,納期変更,登録期日,現行手順予測,通常予測,完了実績,登録差日,現行差日,予測差日,予測絶対誤差日,遅延見逃し,予測時実績人時,予測総人時,完了総人時,総人時差\r\n");
        static string Field(object? value) => value switch
        {
            null => "",
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset t => t.ToString("O", CultureInfo.InvariantCulture),
            bool flag => flag ? "有" : "無",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };
        foreach (var row in rows)
        {
            var p = row.Baseline;
            object?[] fields = [before.AsOf, after.AsOf, p.Id, row.Status, p.Deadline,
                row.Actual == null ? null : row.DeadlineChanged, p.Registered, p.Manual, p.Forecast, row.Actual,
                row.RegisteredError, row.ManualError, row.Error, row.Error.HasValue ? Math.Abs(row.Error.Value) : null,
                row.Missed, p.ActualHours, p.ForecastHours, row.Hours, row.HoursError];
            output.Append(string.Join(",", fields.Select(Field))).Append("\r\n");
        }
        return output.ToString();
    }
}
