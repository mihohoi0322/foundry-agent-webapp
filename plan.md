# Plan: Classic Foundry (v1) 対応への書き換え

## 背景・目的

Standard Setup プライベートネットワーク環境では新しい Foundry ポータルエクスペリエンスが未サポート。
> 「新しい Foundry ポータル エクスペリエンスでは、エンド ツー エンドのネットワーク分離はサポートされていません。」
> https://learn.microsoft.com/ja-jp/azure/ai-foundry/agents/how-to/virtual-networks?view=foundry

そのため、以下の変更を行い Classic Foundry (v1 Threads/Runs API) で動作するよう改修する。

## 主要な決定事項

| 決定項目 | 内容 |
|---|---|
| SDK | `Azure.AI.Projects` 1.0.0-beta.8（`PersistentAgentsClient` 含む v1 対応版） |
| MCP 承認フロー | フロントエンド・バックエンド双方から**完全削除** |
| VNet 構成 | Bicep で**新規 VNet を作成**し AI Foundry の既存 VNet とピアリング |
| SSE イベント名 | `conversationId` → `threadId` に変更 |
| エージェントID形式 | 人間可読名 → `asst_xxxxxxxxxxxx` 形式 |

---

## チェックリスト

### Step 1: NuGet パッケージ変更
- [x] `backend/WebApp.Api/WebApp.Api.csproj`
  - [x] `Azure.AI.Projects` を `1.0.0-beta.8` に変更
  - [x] `Microsoft.Agents.AI.AzureAI` を削除
  - [x] `OpenAI` パッケージが不要であれば削除

### Step 2: モデルクラスの整理
- [x] `backend/WebApp.Api/Models/ChatRequest.cs`
  - [x] `ConversationId` → `ThreadId` にリネーム
  - [x] `PreviousResponseId` フィールドを削除
  - [x] `McpApproval` フィールドを削除
- [x] `backend/WebApp.Api/Models/ConversationModels.cs`
  - [x] `McpApprovalRequest` クラスを削除
  - [x] `McpApprovalResponse` クラスを削除
- [x] `backend/WebApp.Api/Models/StreamChunk.cs`
  - [x] `IsMcpApprovalRequest` プロパティを削除
  - [x] `McpApprovalRequest` プロパティを削除

### Step 3: AgentFrameworkService.cs 全面書き直し
- [x] `backend/WebApp.Api/Services/AgentFrameworkService.cs`
  - [x] `AIProjectClient` + `ProjectResponsesClient` → `AgentsClient` に変更（`PersistentAgentsClient` ではなく実際のクラス名）
  - [x] エージェント取得: `GetAIAgentAsync(name:)` → `GetAgentAsync("asst_xxx")` に変更（`Agent` を直接返す）
  - [x] 会話作成: `CreateConversationAsync()` → `CreateThreadAsync()` に変更（`AgentThread` を直接返す）
  - [x] メッセージ追加: `options.InputItems.Add(...)` → `CreateMessageAsync(threadId, MessageRole.User, message)` に変更
  - [x] ストリーミング: `CreateResponseStreamingAsync()` → `CreateRunStreamingAsync(threadId, agentId)` に変更
  - [x] ストリームデルタ: `MessageDeltaUpdate` → `MessageContentUpdate`（`.Text` プロパティ）に変更
  - [x] Run 完了: `RunUpdate` + `StreamingUpdateReason.RunCompleted` で検出
  - [x] 注釈処理: URL citation は `MessageTextUrlCitationAnnotation.UrlCitation.Title/Url`、file citation は `.FileId`/`.Quote` に変更
  - [x] MCP 承認フロー関連コードをすべて削除
  - [x] エンドポイント形式を `https://{resource}.openai.azure.com/` に変更
  - [x] 使用量取得: `ThreadRun.Usage` から `(int)` キャストで取得

### Step 4: Program.cs の更新
- [x] `backend/WebApp.Api/Program.cs`
  - [x] `/api/chat/stream` エンドポイント: `ConversationId` → `ThreadId` に変更
  - [x] SSE イベントペイロード: `"conversationId"` → `"threadId"` に変更（`WriteThreadIdEvent`）
  - [x] `WriteMcpApprovalRequestEvent` メソッドを削除
  - [x] MCP 承認関連の catch ブロックを削除

### Step 5: フロントエンドの更新
- [x] `frontend/src/services/chatService.ts`
  - [x] SSE イベント `"conversationId"` の処理を `"threadId"` に変更
  - [x] `mcpApprovalRequest` イベント処理を削除
  - [x] `sendMcpApproval` メソッドを削除
- [x] `frontend/src/utils/sseParser.ts`
  - [x] `SseEventType`: `'conversationId'` → `'threadId'`、`'mcpApprovalRequest'` 削除
  - [x] `SseConversationIdEvent` → `SseThreadIdEvent` にリネーム
- [x] `frontend/src/reducers/appReducer.ts`
  - [x] `CHAT_MCP_APPROVAL_REQUEST` case を削除
- [x] `frontend/src/types/appState.ts`
  - [x] `CHAT_MCP_APPROVAL_REQUEST` action 型を削除
- [x] `frontend/src/types/chat.ts`
  - [x] `IMcpApprovalRequest` インターフェースを削除
  - [x] `IChatItem.mcpApproval` フィールドを削除、`role: 'approval'` を削除
- [x] `frontend/src/components/ChatInterface.tsx`
  - [x] `McpApprovalCard` import/JSX を削除、`onMcpApproval`/`conversationId` props を削除
- [x] `frontend/src/components/AgentPreview.tsx`
  - [x] `handleMcpApproval` 関数を削除、関連 props を削除

### Step 6: Bicep VNet 対応
- [x] `infra/main.bicep`
  - [x] `aiFoundryVnetId` パラメーター追加（ピアリング先 VNet ID）
  - [x] 新規 VNet モジュール呼び出しを追加、`AZURE_VNET_ID` 出力追加
- [x] `infra/main-infrastructure.bicep`
  - [x] 新規 VNet リソース追加（`10.0.0.0/23`）
  - [x] Container Apps 用サブネット追加（`10.0.0.0/23`、`Microsoft.App/environments` 委任）
  - [x] 新規 VNet → AI Foundry VNet への前方ピアリングリソース追加（条件付き）
  - [x] `container-apps-environment` モジュールに `infrastructureSubnetId` を渡す
- [x] `infra/core/host/vnet.bicep`（新規作成）
  - [x] VNet + サブネット + 条件付き VNet ピアリングリソース定義
- [x] `infra/core/host/container-apps-environment.bicep`
  - [x] `infrastructureSubnetId` パラメーター追加
  - [x] `vnetConfiguration.infrastructureSubnetId` プロパティ追加（条件付き）
- [x] `infra/main.parameters.json`
  - [x] `aiFoundryVnetId` パラメーター追加（`${AI_FOUNDRY_VNET_ID=}` にマッピング）
- [x] `deployment/hooks/postprovision.ps1`
  - [x] AI Foundry VNet → 新規 VNet への逆方向ピアリングを Azure CLI で自動作成

### Step 7: エージェント検出スクリプト更新
- [x] `deployment/hooks/modules/Get-AIFoundryAgents.ps1`
  - [x] API エンドポイントを `{openai-endpoint}/openai/assistants?api-version=2025-05-01` に変更
  - [x] アクセストークンのリソースを `https://cognitiveservices.azure.com` に変更
  - [x] エージェントIDは `.id`（`asst_xxxx`）形式で返す
- [x] `deployment/hooks/preprovision.ps1`
  - [x] エンドポイント形式を `https://{resource}.openai.azure.com` に変更（プロジェクト取得ロジック削除）
  - [x] エージェントID取得: `.name` → `.id`（`asst_xxxx`）に変更

---

## 変更後の検証

- [x] `dotnet build` でビルドエラーなし（`Build succeeded. 0 Warning(s) 0 Error(s)`）
- [x] `npm run build` でビルドエラーなし（`✓ built in 11.80s`）
- [ ] `azd env set AI_FOUNDRY_VNET_ID <vnetId>` を設定（VNet ピアリングを使う場合）
- [ ] ローカルでバックエンド起動（`dotnet watch run`）
- [ ] `asst_xxxx` 形式のエージェントIDでチャット動作確認
- [ ] ブラウザ DevTools で SSE ストリームが `threadId` → `chunk` → `usage` → `done` の順で流れることを確認
- [ ] `azd up` でデプロイ成功
- [ ] プライベートネットワーク環境内から AI Foundry エンドポイントへの疎通確認
- [ ] VNet ピアリング（双方向）が正常に確立していることを確認

---

## デプロイ前に必要な環境変数設定

```powershell
azd env set AI_FOUNDRY_VNET_ID /subscriptions/<sub-id>/resourceGroups/<rg>/providers/Microsoft.Network/virtualNetworks/<vnet-name>
azd env set AI_AGENT_ID asst_xxxxxxxxxxxx