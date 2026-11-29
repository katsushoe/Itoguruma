# ADR 0009: CR実行責任タスクの必須化と責任移管

## Status

Accepted（2026-11-29、MoyaiからのCR `CR-2026-09-01-cr-execution-responsibility.md` への対応）

## Context

プロジェクト間CRで実行主体が明示されていなかったため、依頼元と依頼先が同じ外部作業を並行して開始し、GitHub Private Repositoryの作成が重複しかけました。ADR 0003のCR payload（schema version 1）には実行主体の項目がなく、Itogurumaは誰がCRを実行するかを検証できません。

## Decision

- CR payloadにschema version 2を追加し、`responsible_project`（ItogurumaのProject ID）と`responsible_task`（HataoriのTask ID）を必須にします。CR正本ファイルには`- 実行責任Project:`と`- 実行責任タスク:`を記載し、payloadと完全一致させます。
- schema version 2のCRを送信・検査するとき、Itogurumaサーバーは設定`Itoguruma:HataoriMcpUrl`のHataori MCPへ`task_get`を問い合わせ、次を検証します。
  - `responsible_project`がItogurumaに登録済みで有効なProjectであること。
  - Taskが存在し、Taskの`agentId`が`responsible_project`と一致すること（大文字小文字は区別しない）。実行責任タスクは、Project IDを`agentId`としてHataoriへ登録します。
  - CRの状態が「未着手」または「対応中」のとき、Taskが`Active`であること。「完了」「分割済み」では存在と所有者だけを確認します。
- Hataoriへ接続できない、または`Itoguruma:HataoriMcpUrl`が未設定の場合、schema version 2のCR送信と検査は拒否します（安全側に倒す）。
- 「同一作業の実行責任タスクの重複」は、同じCR正本ファイル（ジャンクション等を解決した実体パス）に異なる実行責任タスクを結び付けることと定義します。Itogurumaは最初に受理したCRの実行責任をDB（`change_request_responsibilities`）に記録し、別のProjectまたはTaskを指定した`change_request`送信を拒否します。
- 実行責任の移管は`transfer_change_request`（CLI `transfer-change-request`）だけで行います。移管には次の3つがすべて必要です。
  1. CR正本ファイルの実行責任Project・実行責任タスクが新しい値に更新済みであること（正本更新）。
  2. 旧Projectと新Projectの両方のProject Inboxへ移管通知（`notification`）を配送すること（双方通知）。
  3. 新Projectが移管通知をACKすること（移管受領確認）。ACKまでは移管は保留状態で、そのCRの`change_request`送信を拒否します。
- schema version 1は2026-12-31（日本時間）まで受理し、検査結果に警告を付けます。2027-01-01 00:00（日本時間）以降はschema version 1を拒否します。
- 実行責任者以外のProjectは、そのCRについて質問・検証・通知だけを行い、変更操作を開始しません。これは運用上の約束であり、Itogurumaは外部の変更操作を監視しません。

## Alternatives

- Hataoriの`task_find_conflicts_in_workspace`で重複を判定する案：2026-11-29の実測で、無関係なActive Task 4件を競合として返したため、CR送信を常に拒否してしまうので採用しません。
- 送信側AIが申告した値をCRファイルとの一致だけで確認する案：存在しないTaskや非Active Taskを検出できず、CRの完了条件を満たさないため採用しません。
- 移管をCRファイルの書き換えだけで成立させる案：双方通知と受領確認を強制できないため採用しません。
- schema version 1を即時に拒否する案：他プロジェクトのAIが新形式へ移行するまでCRを送れなくなるため採用しません。

## Impact

- SQLite schema version 10で`change_request_responsibilities`テーブルを追加します。既存のメッセージ、配送、Projectのデータは変更しません。
- MCP Toolに`transfer_change_request`を追加し、`inspect_change_request`の出力へschema version、実行責任、責任状態、警告を追加します。CLIにも同じ操作を追加します。
- 共有CR領域のREADMEとCRテンプレートはCRs（`crs`プロジェクト）の管理です。Itogurumaは直接編集せず、`crs`へCRで更新を依頼します。

## Security conditions

- `Itoguruma:HataoriMcpUrl`はHTTPのloopbackアドレスに限定します。Hataoriへの問い合わせはTask IDだけを送り、認証情報やCR本文を送りません。
- 問い合わせには10秒のタイムアウトを設けます。応答が得られない場合は受理しません。

## Operational conditions

- CRを送る前に、実行責任Projectは実行責任タスクを`agentId`=Project IDでHataoriへ登録し、`Active`にしておきます。
- 実行責任タスクがHataoriの保守処理で`Expired`になった場合、「未着手」「対応中」のCRは送信できません。同じTask IDを再開できない場合は、新しいTaskを登録してから`transfer_change_request`で移管します。

## Implementation, tests, and user documentation

- Coreでpayload・正本ファイル・責任記録を検証し、ServerでHataori照会を実装します。Hataoriは`ITaskRegistry`経由で差し替え可能にし、テストでは偽装実装を使います。
- 自動テスト：項目欠落、未登録Project、存在しないTask、非Active Task、所有者不一致、重複、移管の保留とACKによる確定、旧schemaの期限前後、Hataori未接続。
- 利用者文書：COMMANDS・CONFIG（日英）、`.local/SPEC.md`。
