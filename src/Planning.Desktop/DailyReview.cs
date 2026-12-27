using System.Globalization;

namespace Planning.Desktop;

internal enum MatchState { None, Matched, Partial, Original, Different, Missing }

internal sealed record TicketDelta(DayTicket? Old, DayTicket? Now, bool Attention, string Notes, MatchState Match, string Verification)
{
    public int Id => (Now ?? Old!).Id;
    public bool Changed => Old == null || Now == null || Notes.Length > 0;
    public bool Involves(int worker) => worker == 0 || Old?.Registered.Worker == worker ||
        Now?.Registered.Worker == worker || Old?.Target?.Worker == worker;
    public string MatchText => Match switch
    {
        MatchState.Matched => "一致", MatchState.Partial => "一部一致", MatchState.Original => "元の値",
        MatchState.Different => "別の値", MatchState.Missing => "対象外", _ => "—"
    };
}

internal sealed record ProjectDelta(DayProject? Old, DayProject? Now, TicketDelta[] Tickets, bool Initial)
{
    public string Id => (Now ?? Old!).Id;
    public int? Days => Now?.Finish?.DayNumber - Old?.Finish?.DayNumber;
    public bool Late => Now?.Finish > Now?.Deadline;
    public bool NewlyLate => Late && Old?.Finish <= Old?.Deadline;
    public bool Review => Now == null || Now.Finish == null || Now.Deadline == null || Tickets.Any(t => t.Attention);
    public bool Changed => !Initial && (Old == null || Now == null || Old.Deadline != Now.Deadline ||
        Old.Finish != Now.Finish || Old.Actual != Now.Actual || Old.Total != Now.Total || Tickets.Any(t => t.Changed));
    public bool ActiveLate => Late && Now!.Closed == false;
    public int Rank => ActiveLate ? 0 : Review ? 1 : Days > 0 ? 2 : Late ? 3 : Days < 0 ? 4 : Changed ? 5 : 6;
    public string Verdict => Now == null ? "対象外" : Now.Finish == null ? "要確認" : Now.Deadline == null ? "納期未定" :
        Late ? Now.Closed ? "超過完了" : NewlyLate ? "新規超過" : "納期超過" :
        Now.Closed ? "納期内完了" : Now.Finish == Now.Deadline ? "当日見込" : "余裕あり";
    public string Summary
    {
        get
        {
            if (Now == null) return "今回の取得範囲にありません";
            if (Old == null) return Initial ? "初回取得" : "今回から対象";
            var notes = new List<string>();
            if (Old.Deadline != Now.Deadline) notes.Add($"納期 {DailyReview.Date(Old.Deadline)} → {DailyReview.Date(Now.Deadline)}");
            if (Old.Total != Now.Total) notes.Add($"総工数 {DailyReview.Hours(Old.Total)} → {DailyReview.Hours(Now.Total)}");
            if (Old.OtherActual != Now.OtherActual)
                notes.Add($"工程外実績 {DailyReview.Hours(Old.OtherActual)} → {DailyReview.Hours(Now.OtherActual)}");
            if (Now.Closed != Old.Closed) notes.Add(Now.Closed ? "全工程完了" : "再開・工程追加");
            if (Tickets.Count(t => t.Attention) is > 0 and var count) notes.Add($"確認 {count}件");
            return notes.Count > 0 ? string.Join("　", notes) : Changed ? "工程の変化を確認" : "変化なし";
        }
    }
}

internal static class DailyReview
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    public static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", Culture) ?? "—";
    public static string Hours(decimal? hours) => hours?.ToString("0.##", Culture) is { } h ? h + "h" : "—";

    public static ProjectDelta[] Compare(DayRecord? before, DayRecord current, bool fromFile = false)
    {
        if (before != null && before.Source != current.Source)
            throw new InvalidOperationException("接続先が異なるため比較できません。");
        if (before != null && (before.AsOf > current.AsOf || fromFile && before.AsOf == current.AsOf))
            throw new InvalidOperationException("比較元には、今回より前の時点の日次記録を選んでください。");
        var old = before?.Projects.ToDictionary(p => p.Id) ?? [];
        var now = current.Projects.ToDictionary(p => p.Id);
        if (fromFile && !old.Keys.Intersect(now.Keys).Any())
            throw new InvalidOperationException("共通の案件がありません。取得範囲を確認してください。");
        return now.Keys.Union(old.Keys).Select(id =>
        {
            var a = old.GetValueOrDefault(id);
            var b = now.GetValueOrDefault(id);
            var left = a?.Tickets.ToDictionary(t => t.Id) ?? [];
            var right = b?.Tickets.ToDictionary(t => t.Id) ?? [];
            var deltas = right.Keys.Union(left.Keys).Select(ticket =>
                CompareTicket(left.GetValueOrDefault(ticket), right.GetValueOrDefault(ticket), before == null))
                .OrderByDescending(t => t.Attention).ThenByDescending(t => t.Changed).ThenBy(t => t.Id).ToArray();
            return new ProjectDelta(a,b,deltas,before == null);
        }).OrderBy(p => p.Rank).ThenBy(p => p.Now?.Deadline).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
    }

    private static TicketDelta CompareTicket(DayTicket? old, DayTicket? now, bool initial)
    {
        var notes = new List<string>();
        var (match,verification) = CheckTarget(old,now);
        bool attention = match is not (MatchState.Matched or MatchState.None);
        if (now == null) return new(old,null,true,"今回の対象外。取得範囲・取消・権限を確認",match,verification);
        if (now.State is State.Review or State.Unplaced or State.Conflict || now.Remaining == null)
        {
            attention = true;
            if (initial || old?.State != now.State || old.Remaining != now.Remaining) notes.Add("配置・残工数を確認");
        }
        if (old == null)
        {
            if (!initial) notes.Add("今回から対象");
            return new(null,now,attention,string.Join("　",notes),match,verification);
        }
        if (old.Closed != now.Closed)
        {
            notes.Add(now.Closed ? "完了" : "再開");
            attention |= !now.Closed;
        }
        else if (old.Status != now.Status) notes.Add($"状態 #{old.Status} → #{now.Status}");
        if (old.Registered.Worker != now.Registered.Worker)
        {
            notes.Add($"担当 #{old.Registered.Worker} → #{now.Registered.Worker}");
            if (!now.Closed && old.Registered.Hours == now.Registered.Hours)
            {
                notes.Add("新担当の予定時間を確認");
                attention = true;
            }
        }
        if (old.Registered.Hours != now.Registered.Hours) notes.Add($"予定 {Hours(old.Registered.Hours)} → {Hours(now.Registered.Hours)}");
        if (old.Standard != now.Standard) notes.Add($"標準 {Hours(old.Standard)} → {Hours(now.Standard)}");
        if (old.Priority != now.Priority) notes.Add($"優先度 #{old.Priority} → #{now.Priority}");
        if (old.Progress != now.Progress)
        {
            static string Ratio(int? value) => value == null ? "—" : $"{value}%";
            notes.Add($"進捗 {Ratio(old.Progress)} → {Ratio(now.Progress)}");
            attention |= now.Progress < old.Progress;
        }
        if (old.Actual != now.Actual)
        {
            notes.Add($"実績 {Hours(old.Actual)} → {Hours(now.Actual)}");
            attention |= now.Actual < old.Actual;
        }
        if (old.Remaining != now.Remaining)
        {
            notes.Add($"残り {Hours(old.Remaining)} → {Hours(now.Remaining)}");
            attention |= now.Remaining > old.Remaining;
        }
        if (old.Registered.Start != now.Registered.Start) notes.Add($"開始 {Date(old.Registered.Start)} → {Date(now.Registered.Start)}");
        if (old.Registered.Due != now.Registered.Due) notes.Add($"期日 {Date(old.Registered.Due)} → {Date(now.Registered.Due)}");
        if (!old.Predecessors.SequenceEqual(now.Predecessors))
        {
            notes.Add("先行関係変更");
            attention = true;
        }
        if (old.ForecastStart != now.ForecastStart && !now.Closed) notes.Add($"着手見込 {Date(old.ForecastStart)} → {Date(now.ForecastStart)}");
        if (old.Finish != now.Finish) notes.Add($"{(now.Closed ? "完了日" : "予測")} {Date(old.Finish)} → {Date(now.Finish)}");
        if (old.State != now.State && !attention) notes.Add("配置状態変更");
        return new(old,now,attention,string.Join("　",notes),match,verification);
    }

    private static (MatchState, string) CheckTarget(DayTicket? old, DayTicket? now)
    {
        if (old?.Target is not { } target) return (MatchState.None,"");
        if (now == null) return (MatchState.Missing,"対象チケットを取得できません");
        var a = old.Registered;
        var b = now.Registered;
        var notes = new List<string>();
        int matches = 0;
        bool other = false;
        void Field<T>(string label, T previous, T intended, T actual, Func<T,string> format)
        {
            var equal = EqualityComparer<T>.Default;
            if (equal.Equals(previous,intended)) return;
            if (equal.Equals(intended,actual)) matches++;
            else if (!equal.Equals(previous,actual)) other = true;
            notes.Add($"{label} {format(intended)} → {format(actual)}");
        }
        Field("担当",a.Worker,target.Worker,b.Worker,n => "#" + n);
        Field("開始",a.Start,target.Start,b.Start,Date);
        Field("期日",a.Due,target.Due,b.Due,Date);
        Field("予定",a.Hours,target.Hours,b.Hours,Hours);
        return (notes.Count == 0 ? MatchState.None : matches == notes.Count ? MatchState.Matched :
            other ? MatchState.Different : matches > 0 ? MatchState.Partial : MatchState.Original, string.Join("　",notes));
    }

    public static string Csv(ProjectDelta[] rows, DateTimeOffset? before, DateTimeOffset after)
    {
        var output = new List<string> { "比較元日時,今回日時,案件ID,納期判定,前回納期,今回納期,前回完了,今回完了,前回比暦日,前回総工数h,今回総工数h,前回実績h,今回実績h,案件の変化,チケットID,前回担当ID,今回担当ID,要確認,工程の変化,前回選択案との一致,選択案から今回登録値" };
        static string Quote(string text) => "\"" + text.Replace("\"","\"\"") + "\"";
        foreach (var p in rows)
        {
            foreach (var t in p.Tickets.Where(t => t.Changed || t.Attention || t.Match != MatchState.None).DefaultIfEmpty())
            {
                var a = p.Old;
                var b = p.Now;
                output.Add(string.Join(",",new[] {before?.ToString("O"),after.ToString("O"),p.Id,p.Verdict,Date(a?.Deadline),
                    Date(b?.Deadline),Date(a?.Finish),Date(b?.Finish),p.Days?.ToString(Culture),a?.Total?.ToString(Culture),
                    b?.Total?.ToString(Culture),a?.Actual.ToString(Culture),b?.Actual.ToString(Culture),p.Summary,t?.Id.ToString(Culture),
                    t?.Old?.Registered.Worker.ToString(Culture),t?.Now?.Registered.Worker.ToString(Culture),
                    t?.Attention == true ? "要確認" : "",t?.Notes,t?.MatchText,t?.Verification}.Select(v => Quote(v ?? ""))));
            }
        }
        return string.Join("\r\n",output) + "\r\n";
    }
}
