# Offline report, generated only from the Step 7 pilot output.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = "Stop"
$cases = @(Import-Csv -LiteralPath (Join-Path $Directory 'comparison.csv'))
if ($cases.Count -ne 12 -or ($cases.番号 -join ',') -ne ((0..11 | ForEach-Object { 'S{0:d2}' -f $_ }) -join ',')) {
    throw 'Missing pilot scenarios.'
}
$preferred = @($cases | Where-Object {
    $_.X完了 -and $_.判定 -eq '全件納期内' -and [decimal]$_.残業h + [decimal]$_.休日h + [decimal]$_.引継ぎ人時 -eq 0
} | Sort-Object { [int]$_.担当変更件数 },{ [int]$_.転記候補件数 },番号)
if ($preferred.Count -ne 1 -or $preferred[0].番号 -ne 'S06') { throw 'Check the ordinary-hours recommendation.' }
function Format-PilotDay([string]$Date, [int]$Limit) {
    if (!$Date) { return '<td>—</td>' }
    $day = [datetime]::ParseExact($Date,'yyyy-MM-dd',[cultureinfo]::InvariantCulture)
    $css = if ($day.Day -gt $Limit) { 'late' } else { 'ok' }
    "<td class='$css'>$($day.ToString('M/d'))</td>"
}
$body = foreach ($row in $cases) {
    $case = $row.番号
    $name = [System.Net.WebUtility]::HtmlEncode($row.条件)
    $state = if ($row.判定 -eq '承認待ち') { 'wait' } elseif ([int]$row.納期超過件数) { 'late' } else { 'ok' }
    $files = foreach ($file in '案件別影響.csv','日程と負荷.csv','転記候補.csv','回答例.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $Directory "$case/$file"))) { throw "Missing $case/$file" }
        "<a href='$case/$file'>$($file.Split('.')[0])</a>"
    }
    $style = if ($case -eq $preferred[0].番号) { 'best' } else { '' }
    "<tr class='$style'><td>$case</td><td><details><summary>$name</summary><div>$($files -join ' ')</div></details></td>" +
    "$(Format-PilotDay $row.A完了 11)$(Format-PilotDay $row.B完了 14)$(Format-PilotDay $row.C完了 15)$(Format-PilotDay $row.X完了 7)" +
    "<td class='$state'>$($row.判定)</td><td>$($row.納期超過件数)</td><td>$($row.残業h)</td><td>$($row.休日h)</td><td>$($row.引継ぎ人時)</td><td>$($row.残り総人時)</td></tr>"
}
@"
<!doctype html>
<html lang="ja"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Replan | 仮Redmineでの再計画試験</title>
<style>
body{margin:0;background:#f5f7f9;color:#152e46;font:15px/1.65 "Yu Gothic UI",Meiryo,sans-serif;font-variant-numeric:tabular-nums}
main{margin:auto;max-width:1250px;padding:32px 3vw}h1{font-size:clamp(23px,3vw,31px);margin:6px 0}p{margin:8px 0 16px}
header{display:flex;justify-content:space-between;gap:15px;flex-wrap:wrap;color:#3c6178}header b{letter-spacing:.09em}
section{background:#e1f3ec;border-left:4px solid #087255;padding:14px 18px;margin:20px 0}section b{font-size:18px}
article{overflow:auto;border:1px solid #d6dee6;border-radius:8px}table{width:100%;min-width:970px;background:white;border-collapse:collapse;font-size:14px}
th,td{padding:9px 7px;border-bottom:1px solid #e2e9ee;text-align:center;white-space:nowrap}th{background:#19374c;color:white}
td:first-child{color:#54697b}td:nth-child(2),th:nth-child(2){text-align:left}tr.best{background:#e1f3ec;font-weight:700}
.ok{color:#066742}.late{color:#ae332b;font-weight:700;background:#fff0ed}.wait{color:#915200;background:#fff1cf}
summary{cursor:pointer}summary:hover,a{color:#095896}details div{font-size:13px;margin:6px 0}a{margin-right:8px}
footer{font-size:14px;color:#40576b;margin-top:18px}small{color:#bfd2df}tr:hover{background:#edf5fe}
</style><main>
<header><b>REPLAN　/　STEP 7</b><span>仮Redmine 6.1.1　・　架空の15名　・　2026年12月7日 8時基準</span></header>
<h1>緊急対応を入れたとき、どの案で納期を守れるか</h1>
<p>担当03が3案件の実装を兼務。12月7日中に障害対応が6時間入ると、対策なしでは3案件とも1営業日ずつ遅れます。</p>
<section><b>S06　通常勤務で4案件の納期を守れる案</b><br>
着手済みのA実装を維持し、未着手のAテストを担当08へ、B実装を担当13へ移します。Aテストを6時間、B実装を12時間で行える前提です。担当を変えない場合はS07・S08の残業と比較できます。</section>
<p>見出しの日付が合意納期です。赤は納期超過、黄は承認待ち。案名を開くと各案の明細と回答例を確認できます。</p>
<article><table><thead><tr><th>番号</th><th>案名</th><th>A 受注<br><small>12/11</small></th><th>B 請求<br><small>12/14</small></th><th>C 在庫<br><small>12/15</small></th><th>X 障害<br><small>12/7</small></th><th>判定</th><th>超過<br><small>件</small></th><th>残業<br><small>h</small></th><th>休日<br><small>h</small></th><th>引継ぎ<br><small>人時</small></th><th>残り計<br><small>人時</small></th></tr></thead>
<tbody>$($body -join [Environment]::NewLine)</tbody></table></article>
<footer>残り計は追加勤務と引き継ぎを含む配置人時です。明細の変更前はS01が基準で、S00は割り込み前の独立した試算です。<br>
S06は試した範囲で、追加勤務と途中交代を伴わずに全納期を満たした唯一の案です。実案件での納期保証や勤務承認には使用できません。<br>
<a href="comparison.csv">比較CSV</a><a href="requests.txt">APIの呼出記録</a></footer></main></html>
"@ | Set-Content -LiteralPath (Join-Path $Directory 'index.html') -Encoding utf8
