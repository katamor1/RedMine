using Planning;
using Planning.Redmine;

internal static class WritePilot
{
    public static async Task Run(Uri root, Dictionary<string,string> config, string output)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var log = new List<string>();
        void Check(bool condition, string title)
        {
            if (!condition) throw new InvalidDataException(title);
            log.Add("OK  " + title);
            Console.WriteLine(title);
        }
        string PathFor(string name) => Path.Combine(output, name + ".json");
        static bool Matches(TicketState expected, TicketState actual) =>
            expected with { UpdatedOn = actual.UpdatedOn } == actual;
        int project = int.Parse(config["project"]);
        using var reader = new RedmineReader(root, config["reader"]);
        var scope = new ReadScope([project]);
        var snapshot = await reader.ReadAsync(scope, token);
        Check(root.IsLoopback && snapshot.Projects.Single().Identifier == config["identifier"] &&
            config["identifier"].StartsWith("pilot-write-", StringComparison.Ordinal) && snapshot.Issues.Length == 4 &&
            snapshot.Relations.Length == 1 && snapshot.Entries.Length == 0, "専用の非公開案件・独立2件と先行後続2件を確認");
        TicketState State(string id) => TicketState.From(snapshot.Issues.Single(i => i.Id == int.Parse(config[id])));
        var first = State("first");
        var second = State("second");
        using var editor = new RedmineWriter(root, config["editor"]);
        using var viewer = new RedmineWriter(root, config["reader"]);
        Check(await editor.ReadAsync(first.Id, token) == first && await editor.ReadAsync(second.Id, token) == second &&
              first.WorkerId != second.WorkerId && second.Planned == null, "一覧同期と更新直前の個別GETが一致");
        var a = first with { WorkerId = second.WorkerId, Start = first.Start!.Value.AddDays(2),
            Due = first.Due!.Value.AddDays(2), Planned = 7.5m };
        var b = second with { Planned = 5 };
        var denied = await WriteBack.ApplyAsync(viewer, [new(first, a)], PathFor("denied"), token);
        Check(!denied.Success && !denied.CanUndo && await editor.ReadAsync(first.Id, token) == first,
            "閲覧ユーザーの更新は拒否され、変更なし");
        var path = PathFor("batch");
        var saved = await WriteBack.ApplyAsync(editor, [new(first,a), new(second,b)], path, token, new(reader,scope,snapshot));
        Check(saved.Success && saved.CanUndo, "編集ユーザーの2件の更新と更新後照合　" + saved.Message);
        Check(Matches(a, await editor.ReadAsync(first.Id, token)), "担当者・開始日・期日・予定時間の4項目が一致");
        Check(Matches(b, await editor.ReadAsync(second.Id, token)), "2件目は予定時間だけ更新し、他の値を維持");
        Check(WriteBack.Read(path).Revision == saved.Revision, "ディスクから更新後の履歴を復元");
        var revised = await reader.ReadAsync(scope, token);
        var reversed = await WriteBack.UndoAsync(editor, path, token, saved.Revision, new(reader,scope,revised));
        var restoredA = await editor.ReadAsync(first.Id, token);
        var restoredB = await editor.ReadAsync(second.Id, token);
        Check(reversed.Success && !reversed.CanUndo && Matches(first, restoredA) && Matches(second, restoredB),
            "2件を逆順で復旧し、未設定だった予定時間も復元　" + reversed.Message);
        Check(!(await WriteBack.UndoAsync(editor,path,token)).Success, "二重復旧を停止");
        var linkedData = await reader.ReadAsync(scope, token);
        var predecessor = State("predecessor");
        var successor = State("successor");
        var day = new DateOnly(2026,12,7);
        var start = new DateTimeOffset(2026,12,7,8,0,0,TimeSpan.FromHours(9));
        var hours = Enumerable.Range(0,5).SelectMany(i => new[] {Period.On(day.AddDays(i),9,12),
            Period.On(day.AddDays(i),13,16)}).ToArray();
        var linked = linkedData with { Issues = linkedData.Issues.Where(i => i.Id == predecessor.Id || i.Id == successor.Id).ToArray() };
        var plan = RedmineMapper.Map(linked,new(start, [new(first.WorkerId!.Value,hours,[]),
            new(second.WorkerId!.Value,hours,[])],new Dictionary<int,DateOnly>{{project,day.AddDays(4)}})).Plan;
        var normal = Planner.Calculate(plan);
        var pushed = Planner.Calculate(plan,new SetRemaining(predecessor.Id,12));
        var both = TransferSelection.Preview(plan,normal,pushed,linkedData);
        bool refused = false;
        try { TransferSelection.Validate(plan,normal,pushed,linkedData,[both.Single(c => c.Before.Id == predecessor.Id)]); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused && both.Length == 2, "先行の期日だけを変更して後続と重なる選択は送信前に停止");
        var move = Planner.Calculate(plan,new Move(successor.Id,[Period.On(day.AddDays(2),9,12), Period.On(day.AddDays(2),13,16)]));
        var preview = TransferSelection.Preview(plan,normal,move,linkedData);
        var ready = TransferSelection.Validate(plan,normal,move,linkedData,preview);
        Check(ready.Length == 1 && ready[0].After.Start == day.AddDays(2), "後続だけを翌日へ移動する変更案から2項目の差分を生成");
        var linkedPath = PathFor("linked");
        var forwarded = await WriteBack.ApplyAsync(editor, ready, linkedPath, token, new(reader,scope,linkedData));
        Check(forwarded.Success && await editor.ReadAsync(predecessor.Id, token) == predecessor,
            "後続の日程を反映し、先行を含む選択外のチケットが不変　" + forwarded.Message);
        var later = await reader.ReadAsync(scope, token);
        var reset = await WriteBack.UndoAsync(editor, linkedPath, token, forwarded.Revision, new(reader,scope,later));
        Check(reset.Success && Matches(successor, await editor.ReadAsync(successor.Id, token)), "後続の日程を復旧し全案件を再照合");
        var conflictPath = PathFor("concurrent");
        var previous = await WriteBack.ApplyAsync(editor, [new(restoredB, restoredB with { Planned = 3 })], conflictPath, token);
        Check(previous.Success, "競合試験用に2件目を再更新");
        var prior = await editor.ReadAsync(second.Id, token);
        await editor.PutAsync(prior, prior with { Planned = 4 }, token);
        var latest = await editor.ReadAsync(second.Id, token);
        Check(latest.Planned == 4, "別操作による変更を確認");
        var blocked = await WriteBack.ApplyAsync(editor, [new(restoredA, restoredA with { Planned = 8 }),
            new(prior, prior with { Planned = 9 })], PathFor("blocked"), token);
        Check(!blocked.Success && !blocked.CanUndo && await editor.ReadAsync(first.Id, token) == restoredA &&
            await editor.ReadAsync(second.Id, token) == latest, "2件目の競合を事前検出し、先頭のチケットも未変更");
        Check(!(await WriteBack.UndoAsync(editor, conflictPath, token)).Success &&
            await editor.ReadAsync(second.Id, token) == latest, "反映後に他の変更がある場合は復旧を拒否");
        Check(Directory.EnumerateFiles(output,"*.json").All(file =>
        {
            var text = File.ReadAllText(file);
            return !text.Contains(config["reader"]) && !text.Contains(config["editor"]) &&
                   !text.Contains(config["identifier"]) && !text.Contains(root.AbsoluteUri);
        }), "履歴にAPIキー、識別子、URLの原文を含まない");
        File.WriteAllLines(Path.Combine(output,"write-checks.txt"), log);
        Console.WriteLine($"STEP9: {log.Count} checks passed");
    }
}
