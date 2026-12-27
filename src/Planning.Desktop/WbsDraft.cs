using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Planning.Redmine;

namespace Planning.Desktop;

// Text stays editable (including incomplete numbers) until the user requests a preview.
internal sealed class WbsDraft
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    internal const string LocalProject = "仮・新規案件";
    public bool Intake, Urgent, Single;
    public string ProjectName = "", Identifier = "", Deadline = "";
    public int? ParentId { get; set; }
    public bool Creating => Intake && ProjectId == LocalProject;
    public NewProject ProjectSpec => new(ProjectName.Trim(),Identifier.Trim(),ParentId);

    public Plan TargetPlan(Workspace ws)
    {
        var input = ws.CurrentInput;
        if (!Intake) return Input(ws,ProjectId);
        if (!Creating) return input;
        var name = ProjectName.Trim();
        if (name.Length is 0 or > 255 || name.Any(char.IsControl) || name == LocalProject ||
            input.Projects.Any(p => p.Id == LocalProject || p.Id == name || ws.Names.Project(p.Id) == name))
            throw new ArgumentException("他案件と重複しないプロジェクト名を入力してください。");
        if (ws.Remote is { Scope: { } scope } remote)
        {
            if (ProjectPublisher.Invalid(ProjectSpec,scope) is { } error) throw new ArgumentException(error);
            if (remote.Data.Projects.Any(p => string.Equals(p.Identifier,ProjectSpec.Identifier,StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("同期済みの案件と識別子が重複しています。");
        }
        DateOnly? due = string.IsNullOrWhiteSpace(Deadline) ? null : ConnectionSettings.ParseDate(Deadline.Trim());
        return input with { Projects = [new(LocalProject,due),..input.Projects] };
    }

    public static WbsDraft IntakeForm(Workspace ws,bool urgent,string? existing,DateOnly start,bool single=false)
    {
        var draft=Create(ws);
        draft.Intake=true;
        draft.Urgent=urgent;
        draft.ProjectId=existing ?? LocalProject;
        draft.Start=start.ToString("yyyy-MM-dd",Culture);
        draft.Deadline=start.AddDays(urgent ? 1 : 22).ToString("yyyy-MM-dd",Culture);
        draft.Subject=ws.Remote != null ? "" : urgent ? "決済エラーの調査と修正" : "検索条件の追加";
        draft.ProjectName=ws.Remote != null ? "" : urgent ? "決済障害対応" : "注文検索の拡張";
        if (urgent || single)
        {
            draft.Single=true;
            draft.Amount=ws.Remote == null ? "2" : "";
            var row=draft.Rows[2];
            row.Previous="";
            row.Percent="100";
            draft.Rows=[row];
        }
        return draft;
    }

    public static Plan LocalAddition(Workspace ws,WbsResult result)
    {
        if (ws.Remote != null || result.ScheduledPlan is not { } plan || plan.Basis != ws.Normal.Basis)
            throw new InvalidOperationException("入力が変わりました。サンプルを再計算してください。");
        var request=result.Request;
        string target = request.NewProjectName ?? request.ProjectId;
        var lines = result.Lines.ToDictionary(l => l.WorkId);
        return plan with
        {
            Projects=plan.Projects.Select(p => p.Id == request.ProjectId ? p with { Id=target } : p).ToArray(),
            Works=plan.Works.Select(w => lines.TryGetValue(w.Id,out var line) ? w with
            {
                ProjectId=target,
                LocalTitle=request.Single ? request.Subject : WbsOutput.ChildSubject(request.Subject,line.Number,line.Phase.Name)
            } : w).ToArray()
        };
    }
    internal sealed class Row
    {
        public string Name = "", Percent = "", Skill = "", Tracker = "1", Factor = "", Previous = "";
        public int? Worker;

        public WbsPhase Read(int number,bool useTracker)
        {
            if (!int.TryParse(Tracker.Trim(),NumberStyles.None,Culture,out int tracker) || tracker <= 0)
                throw new ArgumentException($"工程 {number} のトラッカーIDは正の整数で指定してください。");
            var text = Previous.Trim().Replace('、',',').Replace('，',',');
            int[] previous = text == "" ? [] : text.Split(',').Select(value =>
                int.TryParse(value.Trim(),NumberStyles.None,Culture,out int id) && id > 0 ? id :
                    throw new ArgumentException($"工程 {number} の先行番号を確認してください。複数はカンマ区切りです。")).ToArray();
            return new(Name.Trim(),Positive(Percent,$"工程 {number} の配分率"),
                useTracker ? tracker.ToString(Culture) : Skill.Trim(),Worker,previous,tracker,
                string.IsNullOrWhiteSpace(Factor) ? null : Positive(Factor,$"工程 {number} の係数"));
        }
    }

    public string ProjectId = "", Subject = "", Start = "", Amount = "80", MonthHours = "160";
    public bool Months;
    public List<Row> Rows = [];
    public bool TrackerSkill { get; private init; }
    public static Plan Input(Workspace ws,string? target = null)
    {
        var plan = ws.CurrentInput;
        if (ws.Remote != null || target != null && target != LocalProject || plan.Projects.Any(p => p.Id == LocalProject)) return plan;
        var virtualProject = new Project(LocalProject,DateOnly.FromDateTime(plan.Basis.AsOf.DateTime).AddDays(22));
        return plan with { Projects = [virtualProject,..plan.Projects] };
    }

    public static WbsDraft Create(Workspace ws)
    {
        var plan = Input(ws);
        bool sample = ws.Remote == null;
        var project = plan.Projects.FirstOrDefault(p => !plan.Works.Any(w => w.ProjectId == p.Id)) ?? plan.Projects.First();
        var tracker = ws.Remote?.Data.Issues.FirstOrDefault(i => i.ProjectId.ToString(Culture) == project.Id)?.TrackerId
            ?? ws.Remote?.Data.Issues.FirstOrDefault()?.TrackerId;
        var draft = new WbsDraft
        {
            ProjectId = project.Id, Start = plan.Basis.AsOf.ToString("yyyy-MM-dd",Culture),
            Subject = sample ? "検索条件の追加" : "", Amount = sample ? "80" : "",
            TrackerSkill = !sample && ws.Remote!.SkillFieldId == null
        };
        string[] names = ["調査","仕様書","実装","テスト","レビュー"];
        string[] codes = ["survey","design","dev","test","review"];
        string[] percents = ["10","20","40","20","10"];
        int[] people = [4,5,2,6,7];
        string[] factors = ["1","0.75","1.25","1","1"];
        for (int i=0; i<names.Length; i++)
        {
            var code = sample ? codes[i] : names[i];
            bool manual = sample && !plan.Workers.Any(w => w.Skills.Contains(code) && w.Factors?.GetValueOrDefault(code) > 0);
            var worker = plan.Workers.FirstOrDefault(w => w.Id == people[i]) ?? plan.Workers.FirstOrDefault();
            draft.Rows.Add(new Row
            {
                Name = names[i], Percent = percents[i], Skill = code, Previous = i == 0 ? "" : i.ToString(Culture),
                Tracker = sample ? "1" : tracker?.ToString(Culture) ?? "",
                Worker = manual ? worker?.Id : null, Factor = manual ? factors[i] : ""
            });
        }
        return draft;
    }

    internal static decimal Positive(string raw,string label)
    {
        if (!decimal.TryParse(raw.Trim(),NumberStyles.AllowDecimalPoint,Culture,out decimal value) || value <= 0)
            throw new ArgumentException(label + "は正の数値で入力してください。");
        return value;
    }

    public decimal Hours()
    {
        decimal value = Positive(Amount,"標準見積");
        try
        {
            if (Months) value *= Positive(MonthHours,"1人月あたりの人時");
        }
        catch (OverflowException) { throw new ArgumentException("標準見積が大きすぎます。"); }
        if (value != decimal.Round(value,2) || value > 1000000)
            throw new ArgumentException("換算後の標準見積は小数第2位まで、100万人時以内で入力してください。");
        return value;
    }

    internal WbsPhase[] Phases() => Rows.Select((row,i) => row.Read(i+1,TrackerSkill)).ToArray();

    public WbsRequest Read()
    {
        var request = new WbsRequest(ProjectId,Subject.Trim(),ConnectionSettings.ParseDate(Start.Trim()),Hours(),Phases())
            { Urgent=Urgent,Single=Single,NewProjectName=Creating ? ProjectName.Trim() : null };
        if (request.Subject.Length == 0) throw new ArgumentException("親チケットの件名を入力してください。");
        for (int i=0;!Single && i<request.Phases.Length;i++)
            WbsOutput.ChildSubject(request.Subject,i+1,request.Phases[i].Name);
        return request;
    }

    // A template describes the process only. Never bind another project's people or skill overrides.
    private sealed record Template(int Version,Stage[] Stages);
    private sealed record Stage(string Name,decimal Percent,string Skill,int TrackerId,int[] Predecessors);
    private static readonly JsonSerializerOptions Format = new()
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false
    };

    public void SaveTemplate(string path)
    {
        var stages = Phases();
        Wbs.Distribute(10000,stages);
        var file = new Template(1,stages.Select(p => new Stage(p.Name,p.Percent,p.Skill,p.TrackerId,p.Predecessors)).ToArray());
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(file,Format));
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
    }

    public void LoadTemplate(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 512*1024) throw new InvalidDataException("工程テンプレートが大きすぎます。");
        Template? template;
        try { template = JsonSerializer.Deserialize<Template>(stream,Format); }
        catch (JsonException) { throw new InvalidDataException("正しい工程テンプレート（*.wbs.json）を選んでください。"); }
        if (template is not { Version: 1, Stages.Length: >= 1 and <= 30 } || template.Stages.Any(t => t == null))
            throw new InvalidDataException("工程テンプレートの版や工程数を確認してください。");
        Wbs.Distribute(10000,template.Stages.Select(t => new WbsPhase(t.Name,t.Percent,t.Skill,null,t.Predecessors,t.TrackerId)).ToArray());
        Rows = template.Stages.Select(s => new Row { Name=s.Name, Percent=s.Percent.ToString(Culture), Skill=s.Skill,
            Tracker=s.TrackerId.ToString(Culture), Previous=string.Join(",",s.Predecessors) }).ToList();
    }
}
