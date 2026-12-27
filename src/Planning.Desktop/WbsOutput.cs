using System.Globalization;
using System.IO;
using System.Text.Json;
using Planning.Redmine;

namespace Planning.Desktop;

internal static class WbsOutput
{
    public static string ChildSubject(string subject,int number,string name)
    {
        string title = $"{subject} / {number:00} {name}";
        if (title.Length > 255) throw new ArgumentException($"工程 {number} の子チケットの件名が255文字を超えます。親件名や工程名を短くしてください。");
        return title;
    }

    public static WbsBatch Batch(WbsResult result, int? standardFieldId = null, int? skillFieldId = null,
        int? urgentPriorityId = null)
    {
        var req = result.Request;
        int id = 0;
        if (req.NewProjectName == null && (!int.TryParse(req.ProjectId,NumberStyles.None,CultureInfo.InvariantCulture,out id) ||
            id <= 0) || !result.After.Feasible || result.Lines.Length == 0)
            throw new InvalidOperationException("同期済みの案件と成立するWBSを指定してください。");
        if (req.Urgent && urgentPriorityId is not > 0)
            throw new InvalidOperationException("割り込みの登録には「Redmine 連携」で緊急の優先度IDを指定して再同期してください。");
        var issues = result.Lines.Select(l => new NewIssue(l.Number,
            req.Single ? req.Subject : ChildSubject(req.Subject,l.Number,l.Phase.Name),l.Phase.TrackerId,l.WorkerId,l.Start,l.Due,
            l.Standard,l.Planned,l.Phase.Skill,[..l.Phase.Predecessors])).ToArray();
        return new(id,req.Subject,issues[0].TrackerId,issues,standardFieldId,skillFieldId)
            { Single=req.Single, UrgentPriorityId=req.Urgent ? urgentPriorityId : null };
    }

    public static string? Hold(Workspace ws, string projectId)
    {
        if (ws.Stale) return "同期結果が古くなっています。再同期してください。";
        if (ws.Remote is not { } remote) return null;
        if (projectId == WbsDraft.LocalProject && remote.Scope != null) return ws.Hold;
        if (remote.Scope == null || !int.TryParse(projectId,out int id) || !remote.Scope.ProjectIds.Contains(id))
            return "同期したプロジェクトを選択してください。";
        if (remote.Warnings.Length == 0) return null;
        // Only an empty target can be filled by this operation. Do not suppress
        // missing data in a different project or incomplete attendance settings.
        if (remote.Warnings.Length == 1 && remote.Warnings[0].Code == "NoTasks" &&
            !remote.Data.Issues.Any(i => i.ProjectId == id) && !remote.Data.Entries.Any(e => e.ProjectId == id) &&
            ws.CurrentInput.Workers.Any(w => w.Complete && w.Hours.Length > 0)) return null;
        return "「設定・診断」で勤務枠・取得範囲などの確認事項を解消し、再同期してください。空の案件は作成対象の1件だけ指定できます。";
    }

    public static string Csv(WbsResult result, DisplayNames names)
    {
        static string Number(decimal n) => n.ToString(CultureInfo.InvariantCulture);
        static string Date(DateOnly d) => d.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var req = result.Request;
        var list = new List<string> { "プロジェクトID,プロジェクト名,区分,WBS番号,親件名,件名,トラッカーID,工程コード,配分率%,標準人時,予定人時,担当者ID,担当者,開始日,期日,先行WBS番号" };
        void Add(params string[] values) => list.Add(string.Join(",",values.Select(Report.Cell)));
        string projectName = req.NewProjectName ?? names.Project(req.ProjectId);
        if (!req.Single) Add(req.ProjectId,projectName,"親","0","",req.Subject,Number(result.Lines[0].Phase.TrackerId),
            "","","","","","",Date(result.Lines.Min(l => l.Start)),Date(result.Lines.Max(l => l.Due)),"");
        foreach (var l in result.Lines)
            Add(req.ProjectId,projectName,req.Single ? "単票" : "工程",Number(l.Number),req.Single ? "" : req.Subject,
                req.Single ? req.Subject : ChildSubject(req.Subject,l.Number,l.Phase.Name),Number(l.Phase.TrackerId),l.Phase.Skill,
                Number(l.Phase.Percent),Number(l.Standard),Number(l.Planned),Number(l.WorkerId),names.Worker(l.WorkerId),
                Date(l.Start),Date(l.Due),string.Join(",",l.Phase.Predecessors));
        return string.Join("\r\n",list) + "\r\n";
    }

    // This is a local receipt, not an undo operation. Record no credentials or task titles.
    internal static void SaveReceipt(string path,int projectId,WbsReceipt receipt)
    {
        using var file = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        JsonSerializer.Serialize(file,new
        {
            At = DateTimeOffset.UtcNow, ProjectId = projectId, receipt.Success, receipt.Attempted, receipt.ParentId,
            receipt.IssueIds, receipt.Relations
        });
    }
}
