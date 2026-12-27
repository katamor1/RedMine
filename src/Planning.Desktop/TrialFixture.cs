using Planning.Redmine;

namespace Planning.Desktop;

// Synthetic acceptance data only, never offered as a real observation.
internal static class TrialFixture
{
    internal static Workspace Load(bool finished)
    {
        var clock = RedmineFixture.At.AddDays(finished ? 7 : 0);
        var settings = RedmineFixture.Settings with
        {
            Projects = "31,32,33",
            Members = string.Join(",", Enumerable.Range(1, 15)),
            Deadlines = "31=2027-02-05,32=2027-02-08,33=2027-02-10"
        };
        var options = settings.Parse(clock).Options;
        var projects = new[] {new RemoteProject(31,"架空の改修","sample-a"),
            new RemoteProject(32,"架空の保守","sample-b"),new RemoteProject(33,"架空の追加開発","sample-c")};
        var issues = new List<RemoteIssue>();
        var links = new List<RemoteRelation>();
        var entries = new List<RemoteEntry>();
        DateOnly Date(int day) => new(2027, 2, day);
        foreach (var project in projects)
        {
            int n = project.Id - 31;
            for (int i = 0; i < 5; i++)
            {
                int worker = 1 + 5 * n + i;
                int id = project.Id * 10 + i;
                var due = 3 + n + (i == 4 ? 2 : 0);
                var closeDay = i == 4 ? n == 0 ? 8 : 5 : 4;
                var closed = finished && !(n == 2 && i == 4);
                var hours = i == 4 ? 4 : 12;
                issues.Add(new RemoteIssue(id, project.Id, i == 4 ? "確認" : "実装", closed ? 2 : 1, i == 4 ? 9 : 8, worker,
                    $"架空担当{worker}", Start: Date(3), Due: Date(due), Planned: hours, Progress: closed ? 100 : 0,
                    ClosedOn: closed ? new DateTimeOffset(2027, 2, closeDay, 15, 0, 0, TimeSpan.FromHours(9)) : null));
                if (i != 4) links.Add(new RemoteRelation(id, id, project.Id * 10 + 4, "precedes"));
                if (closed) entries.Add(new RemoteEntry(id, project.Id, id, worker, Date(closeDay), hours + (i == 4 ? n == 0 ? 2 : -1 : 0)));
            }
        }
        var data = new RedmineData(projects, [new(1, "未着手", false), new(2, "完了", true)],
            issues.ToArray(), links.ToArray(), entries.ToArray(), []);
        var import = RedmineMapper.Map(data, options);
        var info = new ImportInfo("https://trial.example.invalid/", clock, clock, data, import.Warnings, import.ActualByProject);
        return new Workspace(info, import, null, finished ? 2 : 1);
    }
}
