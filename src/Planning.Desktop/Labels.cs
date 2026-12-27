namespace Planning.Desktop;

public static class Labels
{
    private static readonly string[] Names = ["未定", "佐藤", "田中", "鈴木", "高橋", "渡辺", "伊藤", "中村", "小林", "加藤", "山本", "吉田", "山田", "佐々木", "山口", "松本"];
    public static string Worker(int id) => id >= 0 && id < Names.Length ? Names[id] : $"担当者{id}";
    public static string Project(string id) => id switch
    {
        "A" => "受注画面の改修",
        "B" => "月次帳票の修正",
        "C" => "注文検索の追加",
        "X" => "在庫照会の改善",
        "Y" => "出荷連携の改修",
        "Z" => "緊急の障害対応",
        _ => id
    };
    public static string Work(int id) => id switch
    {
        101 => "受注画面の実装",
        102 => "最終レビュー",
        103 => "入力チェックの実装",
        201 => "帳票の修正",
        301 => "照会機能の実装",
        302 => "コードレビュー",
        303 => "結合テスト",
        401 => "出荷連携のレビュー",
        501 => "障害の調査と修正",
        601 => "検索条件の実装",
        602 => "注文検索のテスト",
        _ => $"作業 #{id}"
    };
    public static string Condition(State state) => state switch
    {
        State.Conditional => "条件付き",
        State.Review => "要確認",
        State.Conflict => "競合",
        State.Unplaced => "未配置",
        _ => "計算済み"
    };
    public static string Skill(string code) => code switch
    {
        "dev" => "実装",
        "review" => "レビュー",
        "test" => "テスト",
        _ => code
    };
}
