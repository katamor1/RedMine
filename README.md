# Redmine 再計画支援ツール　STEP16

[横断ガントから案件・チケットを追加](docs/20-横断ガントから案件とチケットを追加.md) ｜ Ctrl+G で既存工程と担当者の空きを見ながら、新規プロジェクト、既存案件への追加、割り込み単票を仮配置する。配布ZIPの `sample.intake.replan.json` で試算・保存まで確認できる。`added.intake.replan.json` は2案件を追加した結果。

[リスクを考慮した再計画](docs/19-リスクを考慮した再計画.md) ｜ Ctrl+L で、合意納期と希望日の超過、他案件への影響、代行準備、残業・休日出勤、負荷を比較する。配布ZIPの `sample.ranking.replan.json` を Ctrl+O で開くと、案件Cの現行案40%、代行案30%、追加勤務の承認候補20%を確認できる。

[納期予測の信頼度と遅延リスク](docs/18-納期予測の信頼度と遅延リスク.md) ｜ Ctrl+K で、完了した過去案件の見積差を今の計画に当てはめ、合意納期・希望日の超過率と完了日の分布を自動計算する。「納期の試算」の選択案と、登録前のWBSからも開ける。配布ZIPの `sample.risk.replan.json` を Ctrl+O で開くと、案件Cの納期超過率40%、希望日超過率20%を再現できる。

[過去実績による見積補正](docs/17-過去実績による見積補正.md) ｜ Ctrl+W の「実績から補正」で、完了チケットから担当者ごとの工程別係数とWBSの配分率を計算する。配布ZIPの `sample.calibration.replan.json` を Ctrl+O で開いて試せる。仮Redmineでの集計と補正前後の違いは `records/step13` を参照。

[標準見積からWBSとチケットを作成](docs/16-WBSとチケットの自動生成.md) ｜ Ctrl+W で工数を工程別に配分し、担当者の能力と既存案件の予定を使って日程を組む。配布ZIPの `sample.wbs.replan.json` を Ctrl+O で開き、標準80人時の例を試せる。5人月の並行実装には `parallel.wbs.json` を読み込む。仮Redmineの登録結果は `records/step12` に収録。

[納期の試算と回答](docs/15-納期の試算と回答.md) ｜ Ctrl+T で、希望日と合意納期を分けて判定し、未着手の代行・日程調整・残業・休日出勤での最短見込みを比較する。配布ZIPの `sample.delivery.replan.json` を Ctrl+O で開き、案件Aの希望日に `2027-02-09` を指定すると、接続なしで5案を確認できる。仮Redmineでの4案件の回答例は `records/step11-reply.txt`、比較は `records/step11-delivery.csv` に収録。

[日次の変化と接続設定](docs/14-日次の変化と接続設定.md) ｜ Ctrl+D で前回の同期からの変化と、前回選んだ案に対する今回の登録値を確認する。配布ZIPで「2記録を比較」を押し、`records/step10` の `before.daily.json` → `interim.daily.json` を選ぶと、仮Redmineの15名・3案件をオフラインで確認できる。Ctrl+7 ではAPIキーを除く接続設定を保存・読込できる。

[Redmineへの反映と復旧](docs/13-Redmineへの反映と復旧.md) ｜ Ctrl+U で選択中の変更案から、担当・開始日・期日・予定時間の差分を確認する。通常の同期・試算は読み取り専用。サンプルでは送信できない。実際の更新には対象の選択、最終確認、編集用APIキーの入力が必要。

[実運用向け機能と操作手順](docs/12-実運用向けWindows機能.md) ｜ Ctrl+9 で能力・勤務設定、Ctrl+R で割り込みの仮登録と再計画候補の検索、Ctrl+G で案件横断ガントと担当者別負荷を開く。仮Redmineの4案件を使った検索結果は配布ZIPの `records/step8-ranking.csv` に収録。

[兼務・割り込み・再計画の検証](docs/11-複数案件の競合と再計画.md) ｜ 仮Redmineに登録した架空案件の比較。配布用ZIPでは `records/index.html` に各案の完了日と案件別明細をまとめている。

[仮Redmineでの検証結果と再実行手順](docs/10-仮Redmine試験結果.md) ｜ Redmine 6.1.1、架空の15名・3案件、Windows版Replanの連携試験。実案件データは不要。

[試験運用と精度照合](docs/09-試験運用と精度照合.md) ｜ Ctrl+8 で「試験運用・精度」を開く。取得済みの通常勤務予測を保存し、後日の完了実績と照合できる。実案件の精度と効果は未測定。

[Redmine連携の設定と検証](docs/08-Redmine読取連携.md) ｜ [サンプルの操作手順](docs/07-画面設計と操作手順.md) ｜ [STEP3 検証結果](docs/06-STEP3検証結果.md) ｜ [提案書](Redmine-再計画支援の提案.md) ｜ [機能仕様](docs/01-機能仕様.md)

15名の開発チームを想定したWindows用の試作アプリ **Replan**。起動時はサンプルを表示する。左側の「Redmine 連携」で接続先、対象プロジェクトID、利用者自身のAPIキーを指定し「読み取り同期」を押すと、取得したチケットと実績を使って完了日を試算できる。サンプルと自動検証には社内サーバーもAPIキーも不要。

Windowsで `artifacts\Replan-STEP16\Replan.exe` を起動する。.NET 10 Desktop Runtime が必要。ZIPを受け取った場合はフォルダーごと展開する。

![案件追加後の日程と既存工程への影響](docs/images/intake-preview.png)

## 実行方法

Windowsで .NET 10 SDK または .NET 10 をターゲットにできる新しいSDKと .NET 10 Desktop Runtime を使用する。リポジトリのルートで以下を実行する。

```powershell
dotnet restore Planning.slnx
dotnet build Planning.slnx -c Release --no-restore
dotnet test tests/Planning.Tests -c Release --no-build --logger "trx;LogFileName=step16.trx" --results-directory artifacts
dotnet run --project src/Planning.Desktop -c Release --no-build
```

画面の自動検証とWindows配布用フォルダーの生成には次のコマンドを使う。検証結果は `artifacts/ui16/checks.txt` と同じ場所の画面画像、CSV、JSONで確認できる。仮Redmineの試験は [STEP16の手順](docs/20-横断ガントから案件とチケットを追加.md) でプロジェクト作成と割り込み追加を、[STEP15の手順](docs/19-リスクを考慮した再計画.md) で推奨案の選定を、[STEP14の手順](docs/18-納期予測の信頼度と遅延リスク.md) で超過率と完了日を、[STEP13の手順](docs/17-過去実績による見積補正.md) で係数と配分による日程の変化を、[STEP12の手順](docs/16-WBSとチケットの自動生成.md) で親子チケット作成と再同期を、[STEP11の手順](docs/15-納期の試算と回答.md) で希望日と他案件への影響を、[STEP10の手順](docs/14-日次の変化と接続設定.md) で日次比較を、[STEP9の手順](docs/13-Redmineへの反映と復旧.md) で反映と復旧を、[STEP7の手順](docs/11-複数案件の競合と再計画.md) でSTEP8の自動候補を照合する。publish 単体では操作手順や仮Redmineの記録は含まれない。

```powershell
dotnet src/Planning.Desktop/bin/Release/net10.0-windows/Replan.dll --verify artifacts/ui16
dotnet publish src/Planning.Desktop -c Release --no-self-contained -o artifacts/Replan-STEP16
```

計算例だけを実行する場合は `dotnet run --project examples/Planning.Demo -c Release` でもよい。影響一覧と転記一覧を個別に確認するときは次のオプションを使う。コンソール版は簡易CSVを標準出力に表示する。

```powershell
dotnet run --project examples/Planning.Demo -c Release --no-build -- --impact
dotnet run --project examples/Planning.Demo -c Release --no-build -- --transfers
```

## 架空の2案件を比較する

2027年2月3日（水）朝、案件Aは甲の実装が残り24時間。翌営業日以降に丙のレビュー6時間が必要。案件Bは甲の2月4日の4時間を予約している。両案件とも2月9日が納期。1人の通常枠は9～12時と13～16時。土日は休みとする。

| 計算例 | Aの完了 | Bの完了 | 判断材料 |
|---|---|---|---|
| 通常勤務 | 2/10 | 2/4 | 実装が4時間不足 |
| Bの予約を2/9へ移動 | 2/9 | 2/9 | 追加勤務なし。Bの余裕はなくなる |
| 水・金に2時間ずつ残業 | 2/9 | 2/4 | 合計4時間の承認が必要 |
| 土曜勤務4時間、月曜振替 | 2/10 | 2/4 | 2/8までの実装枠は18時間 |
| 実装途中に乙へ交代 | 2/9 | 2/4 | 引き継ぎ込みで実装総工数は40→42人時 |

別の割り込み例では、共通レビュアーの競合で案件Xの完了が2/4から2/9へ移る。2/5のレビューを有資格者が代行すると2/8に完了する。

## 利用する入口

- [入力例](examples/Planning.Demo/Samples.cs) と [デモ](examples/Planning.Demo/Program.cs) はテストと同じ架空案件を使う。
- [Plan、Work、Change、Result](src/Planning/Model.cs) が入出力の型。日付は業務上の現地日、期間は開始を含み終了を含まない。勤務枠を明示し、勤務不明の人は Complete を false にする。
- [Planner.Calculate](src/Planning/Planner.cs) で基準案と仮案を、[Planner.Propose と Compare](src/Planning/Comparison.cs) で改善候補と差分を求める。結果の Feasible は配置上の成立可否を示す。納期内かどうか、未承認かどうかは各案件の Finish、LateDays、State を別に見る。
- [PlanSession](src/Planning/PlanSession.cs) は取得の代わりに呼び出し側の関数から全入力を受け取る。現行データの出力時は CurrentForOutput で結果の版を照合する。履歴は当該プロセス内だけに保持する。
- [受入テスト](docs/03-受入テスト.md) の識別子がテスト名の先頭にある。例として `dotnet test Planning.slnx -c Release --filter "FullyQualifiedName~V07_"` で納期別の逆算を実行できる。

## 試作の範囲

- [計算仕様](docs/02-計算とRedmine連携.md) と [内部設計](docs/05-計算エンジン内部設計.md) の主要経路を実装。対象時刻は日本時間を想定した固定オフセット。勤務の可否、祝日、利用上限、休暇、技能は入力として与える。
- Windows版の[自動候補](src/Planning/Recommendations.cs)は予約移動、優先度、未着手の担当変更、追加勤務を比較する。着手済みの担当者は維持し、代行2件または同じ人の追加勤務2枠の組み合わせまで検討する。全体最適化や勤怠承認は行わない。
- 逆算は個別工程の不足枠を調べる診断。共通資源を使う複数経路の不足を単純合算せず、変更後の全体配置で確認する。未確定の日時は確約に使わない。
- [Windows版](src/Planning.Desktop) はサンプルを対象に、試算条件と前回入力をJSONで保存する。保存は手動。CSVは影響、転記、作業時間帯を区別する。
- [Redmine連携](src/Planning/Redmine) は同期にGET、既存チケットの反映・復旧にPUT、WBSの新規作成にPOSTを使う。書き込みには個別の確認操作とAPIキー再入力が必要。更新履歴・作成結果は利用者別フォルダーに保存する。APIキーのファイル保存、チケットの削除、アプリからのメール送信は行わない。Redmineの通知設定に注意。途中で停止した新規作成は一括で取り消せない。
