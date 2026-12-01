using System.ComponentModel;
using System.Text.Json;
using Itoguruma.Core;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Itoguruma.Server;

/// <summary>Itogurumaのメッセージ操作をMCPツールとして公開します。</summary>
[McpServerToolType]
public sealed class ItogurumaTools(MessagingService service, AuthenticationTokenService tokenService)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SendMessageDescription = """
        Persist and enqueue a message idempotently.
        Before sending, call list_projects and select the canonical destination Project ID using ordinal
        case-insensitive matching. Project IDs are normalized with invariant lowercase and must match
        ^[a-z][a-z0-9_]*$. Valid unknown Project IDs are automatically registered.

        Error category catalog:
        | Category | Meaning | Recommended response |
        |---|---|---|
        | `sqlite/table/write/reference_key` | A sender, recipient, or reply target does not exist. | Register missing agents or correct the reply target, then retry with the same `idempotency_key`. |
        | `validation/argument` | A parameter value is missing or invalid (e.g. no recipient, unsupported `message_type`, malformed `payload_json`). | Fix the parameter named in the error and retry. |
        | `validation/provider` | The required provider is missing or invalid. | Supply the sender provider using lowercase ASCII letters, digits, or hyphens, then retry with the same `idempotency_key`. |
        | `validation/change_request` | A CR path, payload field, canonical file field, or status is invalid or inconsistent. | Correct the CR payload or canonical file; do not fall back to a normal message. |
        | `validation/change_request_responsibility` | The CR responsible_project or responsible_task is missing, unknown, not Active, owned by another project, conflicts with the recorded responsibility, or is being transferred. | Correct the CR file and payload, register the responsible task in Hataori, or use transfer_change_request. |
        | `dependency/hataori` | Hataori could not be queried to verify the responsible task. | Start Hataori or configure Itoguruma:HataoriMcpUrl, then retry with the same `idempotency_key`. |
        | `validation/project_recipient` | The recipient Project ID is malformed or the project is disabled. | Use list_projects, select the canonical Project ID, and retry with the same `idempotency_key`. |
        | `sqlite/transaction/conflict` | The message database is temporarily busy or locked. | Retry with the same `idempotency_key`. |
        | `sqlite/transaction/failure` | The message database operation failed. | Inspect the server log before retrying. |
        | `internal` | The operation failed for an unclassified internal reason. | Inspect the error content before retrying. |
        """;

    /// <summary>実行中のItogurumaバージョンを返します。</summary>
    [McpServerTool(Name = "get_version", ReadOnly = true, UseStructuredContent = true)]
    [Description("Return the running Itoguruma version.")]
    public ToolData<VersionResult> GetVersion() => new(new("itoguruma", ProductInfo.Version));

    /// <summary>エージェントを登録または更新します。</summary>
    [McpServerTool(Name = "register_agent", UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<Agent>))]
    [Description("Register or refresh an agent.")]
    public async Task<CallToolResult> RegisterAgent(string agent_id, string agent_type, string project_id, string? name = null,
        string? session_id = null, string? metadata_json = null,
        CancellationToken cancellationToken = default)
    {
        try { return CreateResult(await service.RegisterAgentAsync(
            agent_id, agent_type, project_id, name, session_id, metadata_json, cancellationToken)); }
        catch (ProjectOperationException exception)
        {
            return CreateResult(new ToolError(exception.ErrorCode, "validation/agent_registration", exception.Message,
                "Select an enabled parent with list_projects or resolve the conflicting agent registration.", false), isError: true);
        }
    }

    [McpServerTool(Name = "register_project_inbox", Idempotent = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<Project>))]
    [Description("Atomically register or update a canonical Project and its Project Inbox agent.")]
    public async Task<CallToolResult> RegisterProjectInbox(string project_id, string display_name,
        CancellationToken cancellationToken = default)
    {
        try { return CreateResult(await service.RegisterProjectInboxAsync(project_id, display_name, cancellationToken)); }
        catch (ProjectOperationException exception)
        {
            return CreateResult(new ToolError(exception.ErrorCode, "validation/project_registration", exception.Message,
                "Correct the project ID or resolve the conflicting registration, then retry.", false), isError: true);
        }
    }

    /// <summary>登録済みエージェントを返します。</summary>
    [McpServerTool(Name = "list_agents", ReadOnly = true, UseStructuredContent = true)]
    [Description("List registered agents.")]
    public async Task<ToolData<IReadOnlyList<Agent>>> ListAgents(CancellationToken cancellationToken = default) =>
        new(await service.ListAgentsAsync(cancellationToken));

    /// <summary>登録済みプロジェクトを返します。</summary>
    [McpServerTool(Name = "list_projects", ReadOnly = true, UseStructuredContent = true)]
    [Description("List registered message destination projects. Call this before send_message and select the canonical Project ID.")]
    public async Task<ToolData<IReadOnlyList<Project>>> ListProjects(CancellationToken cancellationToken = default) =>
        new(await service.ListProjectsAsync(cancellationToken));

    /// <summary>Project IDを指定して登録内容を返します。</summary>
    [McpServerTool(Name = "get_project", ReadOnly = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<Project>))]
    [Description("Return the registered project matching the canonical project_id, or an error when it is unknown.")]
    public async Task<CallToolResult> GetProject(string project_id, CancellationToken cancellationToken = default)
    {
        var project = await service.GetProjectAsync(project_id, cancellationToken);
        return project is null
            ? CreateResult(new ToolError(ProjectErrorCodes.UnknownProject, "validation/project",
                "The project is not registered.", "Call list_projects and use a registered canonical project_id.", false), isError: true)
            : CreateResult(project);
    }

    /// <summary>ProjectとInboxを登録します。</summary>
    [McpServerTool(Name = "add_project", UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<Project>))]
    [Description("Register a project and its inbox using the same canonical registry used by CLI project add.")]
    public async Task<CallToolResult> AddProject(string project_id, string inbox_agent_id,
        string? display_name = null, CancellationToken cancellationToken = default)
    {
        try { return CreateResult(await service.AddProjectAsync(new(project_id, display_name, inbox_agent_id), cancellationToken)); }
        catch (ProjectOperationException exception) { return CreateProjectError(exception); }
        catch (ArgumentException exception)
        {
            return CreateResult(new ToolError("invalid_project", "validation/project", exception.Message,
                "Correct the project_id or supplied project fields and retry.", false), isError: true);
        }
    }

    /// <summary>登録済みProjectの表示名またはInboxを更新します。</summary>
    [McpServerTool(Name = "update_project", UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<Project>))]
    [Description("Update the display name or inbox agent for a registered project.")]
    public async Task<CallToolResult> UpdateProject(string project_id, string? display_name = null,
        string? inbox_agent_id = null, CancellationToken cancellationToken = default)
    {
        try { return CreateResult(await service.UpdateProjectAsync(new(project_id, display_name, inbox_agent_id), cancellationToken)); }
        catch (ProjectOperationException exception) { return CreateProjectError(exception); }
        catch (ArgumentException exception)
        {
            return CreateResult(new ToolError("invalid_project", "validation/project", exception.Message,
                "Correct the project_id or supplied project fields and retry.", false), isError: true);
        }
    }

    /// <summary>Projectの有効状態を変更します。</summary>
    [McpServerTool(Name = "set_project_enabled", UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<Project>))]
    [Description("Enable or disable a registered project inbox.")]
    public async Task<CallToolResult> SetProjectEnabled(string project_id, bool enabled,
        CancellationToken cancellationToken = default)
    {
        try { return CreateResult(await service.SetProjectEnabledAsync(project_id, enabled, cancellationToken)); }
        catch (ProjectOperationException exception) { return CreateProjectError(exception); }
    }

    /// <summary>ProjectとInboxを登録解除します。</summary>
    [McpServerTool(Name = "delete_project", Destructive = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<ProjectDeleteResult>))]
    [Description("Delete a project and its inbox when no retained messages or deliveries reference them.")]
    public async Task<CallToolResult> DeleteProject(string project_id, CancellationToken cancellationToken = default)
    {
        try { return CreateResult(new ProjectDeleteResult(await service.DeleteProjectAsync(project_id, cancellationToken))); }
        catch (ProjectOperationException exception) { return CreateProjectError(exception); }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            return CreateResult(new ToolError("project_referenced", "sqlite/table/write/reference_key",
                "The project inbox is referenced by retained messages or deliveries.",
                "Delete the related history first, then retry project deletion.", false), isError: true);
        }
    }

    /// <summary>エージェント登録を削除します。</summary>
    [McpServerTool(Name = "unregister_agent", UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<UnregisterResult>))]
    [Description("Remove an agent registration. Fails if the agent is referenced by existing messages or deliveries.")]
    public async Task<CallToolResult> UnregisterAgent(string agent_id, CancellationToken cancellationToken = default)
    {
        try
        {
            var unregistered = await service.UnregisterAgentAsync(agent_id, cancellationToken);
            return CreateResult(new UnregisterResult(unregistered));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            return CreateResult(new ToolError(
                "agent_referenced",
                "sqlite/table/write/reference_key",
                "Itoguruma rejected the removal because this agent is referenced by existing messages or deliveries.",
                "This agent has message history and cannot be removed without deleting that history first.",
                false), isError: true);
        }
    }

    /// <summary>対象エージェントに関係するメッセージ履歴を削除または事前確認します。</summary>
    [McpServerTool(Name = "delete_agent_history", Destructive = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<AgentHistoryDeleteResult>))]
    [Description("Preview or delete all message and delivery history associated with one exact agent ID. " +
        "dry_run=true does not delete data. The operation never returns message bodies or payloads.")]
    public async Task<CallToolResult> DeleteAgentHistory(string agent_id, bool dry_run,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return CreateResult(await service.DeleteAgentHistoryAsync(agent_id, dry_run, cancellationToken));
        }
        catch (AgentHistoryOperationException exception)
        {
            return CreateResult(new ToolError(
                exception.ErrorCode,
                "validation/agent",
                exception.Message,
                "Verify the exact agent_id with list_agents and retry.",
                false), isError: true);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            return CreateResult(new ToolError(
                "agent_history_conflict",
                "sqlite/transaction/conflict",
                "The agent history transaction conflicted with another database operation.",
                "Wait for the other operation to finish, then retry dry-run before deletion.",
                true), isError: true);
        }
        catch (SqliteException)
        {
            return CreateResult(new ToolError(
                "agent_history_database_failure",
                "sqlite/transaction/failure",
                "The agent history transaction failed and was rolled back.",
                "Inspect the server log by correlation time, correct the database problem, and retry dry-run.",
                true), isError: true);
        }
    }

    /// <summary>メッセージを冪等に送信します。</summary>
    [McpServerTool(Name = "send_message", Idempotent = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<MessageSentResult>))]
    [Description(SendMessageDescription)]
    public async Task<CallToolResult> SendMessage(string sender_agent_id, string provider, string body, string thread_id,
        string? recipient = null, IReadOnlyList<string>? recipients = null,
        string? reply_to_message_id = null, string message_type = "message",
        string? payload_json = null, string? idempotency_key = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedRecipients = recipients is { Count: > 0 }
            ? recipients
            : recipient is not null ? [recipient] : [];
        try
        {
            var messageId = await service.SendMessageAsync(new(
                sender_agent_id, resolvedRecipients, body, thread_id, provider, reply_to_message_id,
                message_type, payload_json, idempotency_key), cancellationToken);
            return CreateResult(new MessageSentResult(messageId));
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            return CreateResult(new ToolError(
                "reference_not_found",
                "sqlite/table/write/reference_key",
                "Itoguruma rejected the message because a referenced sender, recipient, or reply target does not exist.",
                "Register the sender agent, verify reply_to_message_id when supplied, then retry with the same idempotency_key.",
                true), isError: true);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            return CreateResult(new ToolError(
                "message_database_conflict",
                "sqlite/transaction/conflict",
                "The message transaction conflicted with another database operation.",
                "Wait briefly, then retry with the same idempotency_key.",
                true), isError: true);
        }
        catch (SqliteException)
        {
            return CreateResult(new ToolError(
                "message_database_failure",
                "sqlite/transaction/failure",
                "The message database operation failed and the transaction was rolled back.",
                "Inspect the server log, correct the database problem, then retry with the same idempotency_key.",
                true), isError: true);
        }
        catch (ProviderValidationException exception)
        {
            return CreateResult(new ToolError(
                "invalid_provider",
                "validation/provider",
                exception.Message,
                "Supply the sender provider using lowercase ASCII letters, digits, or hyphens, then retry with the same idempotency_key.",
                true), isError: true);
        }
        catch (ProjectOperationException exception)
        {
            return CreateResult(new ProjectRecipientToolError(
                exception.ErrorCode,
                "validation/project_recipient",
                exception.Message,
                "Call list_projects, select the intended canonical Project ID, and retry with the same idempotency_key.",
                true,
                exception.AttemptedProjectId,
                exception.Candidates), isError: true);
        }
        catch (ChangeRequestResponsibilityException exception)
        {
            return ResponsibilityError(exception);
        }
        catch (TaskRegistryUnavailableException exception)
        {
            return HataoriUnavailableError(exception);
        }
        catch (ArgumentException exception)
        {
            var isChangeRequest = string.Equals(message_type, "change_request", StringComparison.Ordinal);
            return CreateResult(new ToolError(
                isChangeRequest ? "invalid_change_request" : "invalid_argument",
                isChangeRequest ? "validation/change_request" : "validation/argument",
                exception.Message,
                isChangeRequest
                    ? "Correct the CR payload or canonical file; do not fall back to a normal message."
                    : "Fix the invalid parameter and retry.",
                true), isError: true);
        }
    }

    /// <summary>対象エージェントの保留メッセージをリースします。</summary>
    [McpServerTool(Name = "get_messages", UseStructuredContent = true)]
    [Description("Lease pending messages from an inbox for a consumer agent and return a lease_id for acknowledgement.")]
    public async Task<ToolData<IReadOnlyList<Message>>> GetMessages(string agent_id, string consumer_agent_id, int limit = 50,
        int lease_seconds = 300, string? thread_id = null, string? message_type = null,
        CancellationToken cancellationToken = default) =>
        new(await service.GetMessagesAsync(
            agent_id, limit, TimeSpan.FromSeconds(lease_seconds), thread_id, message_type,
            consumer_agent_id, cancellationToken));

    /// <summary>CRファイルの現在状態と保存済みpayloadの整合性を検査します。</summary>
    [McpServerTool(Name = "inspect_change_request", ReadOnly = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<ChangeRequestInspection>))]
    [Description("Validate a change_request payload against its canonical CR file and report status drift.")]
    public async Task<CallToolResult> InspectChangeRequest(string payload_json,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return CreateResult(await service.InspectChangeRequestAsync(payload_json, cancellationToken));
        }
        catch (ChangeRequestResponsibilityException exception)
        {
            return ResponsibilityError(exception);
        }
        catch (TaskRegistryUnavailableException exception)
        {
            return HataoriUnavailableError(exception);
        }
        catch (ArgumentException exception)
        {
            return CreateResult(new ToolError(
                "invalid_change_request",
                "validation/change_request",
                exception.Message,
                "Correct the CR payload or canonical CR file and retry.",
                true), isError: true);
        }
        catch (InvalidOperationException exception)
        {
            return CreateResult(new ToolError(
                "change_request_not_configured",
                "configuration/change_request",
                exception.Message,
                "Configure Itoguruma:CrRoot or ITOGURUMA_CR_ROOT and restart the server.",
                true), isError: true);
        }
    }

    /// <summary>CRの実行責任を移管し、旧・新Projectへ移管通知を送ります。</summary>
    [McpServerTool(Name = "transfer_change_request", Idempotent = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<ChangeRequestTransferResult>))]
    [Description("""
        Transfer the responsibility of a change request to another project and Hataori task.
        First update the canonical CR file fields 実行責任Project and 実行責任タスク to the new values, then pass a
        schema_version 2 payload_json that matches the updated file. Itoguruma verifies the new task in Hataori,
        notifies both the previous and the new project inbox, and completes the transfer only after the new
        project acknowledges the notification. Until then, change_request messages for the CR are rejected.
        """)]
    public async Task<CallToolResult> TransferChangeRequest(string sender_agent_id, string provider,
        string thread_id, string payload_json, string? idempotency_key = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return CreateResult(await service.TransferChangeRequestAsync(
                sender_agent_id, provider, thread_id, payload_json, idempotency_key, cancellationToken));
        }
        catch (ChangeRequestResponsibilityException exception)
        {
            return ResponsibilityError(exception);
        }
        catch (TaskRegistryUnavailableException exception)
        {
            return HataoriUnavailableError(exception);
        }
        catch (ProviderValidationException exception)
        {
            return CreateResult(new ToolError("invalid_provider", "validation/provider", exception.Message,
                "Supply the sender provider using lowercase ASCII letters, digits, or hyphens, then retry.", true), isError: true);
        }
        catch (ArgumentException exception)
        {
            return CreateResult(new ToolError("invalid_change_request", "validation/change_request", exception.Message,
                "Correct the CR payload or canonical CR file and retry.", true), isError: true);
        }
        catch (InvalidOperationException exception)
        {
            return CreateResult(new ToolError("change_request_not_configured", "configuration/change_request",
                exception.Message, "Configure Itoguruma:CrRoot and restart the server.", true), isError: true);
        }
    }

    private static CallToolResult ResponsibilityError(ChangeRequestResponsibilityException exception) =>
        CreateResult(new ToolError(exception.ErrorCode, "validation/change_request_responsibility", exception.Message,
            "Correct the responsible project and task in the CR file and payload, register the task in Hataori with the project ID as agentId, or use transfer_change_request.",
            false), isError: true);

    private static CallToolResult HataoriUnavailableError(TaskRegistryUnavailableException exception) =>
        CreateResult(new ToolError("hataori_unavailable", "dependency/hataori", exception.Message,
            "Start Hataori or configure Itoguruma:HataoriMcpUrl, restart the server if the setting changed, then retry.",
            true), isError: true);

    /// <summary>リース済みメッセージを確認済みにします。</summary>
    [McpServerTool(Name = "ack_message", Idempotent = true, UseStructuredContent = true)]
    [Description("Acknowledge a message only when inbox, consumer agent, and lease_id match the active lease.")]
    public async Task<ToolData<AcknowledgementResult>> AckMessage(string agent_id, string consumer_agent_id,
        string message_id, string lease_id,
        CancellationToken cancellationToken = default) =>
        new(new(await service.AckMessageAsync(agent_id, consumer_agent_id, message_id, lease_id, cancellationToken)));

    /// <summary>指定Threadの既読・過去分を含む履歴を時系列で返します。</summary>
    [McpServerTool(Name = "get_conversation_history", ReadOnly = true, UseStructuredContent = true)]
    [Description("Return the full message history for a thread_id (conversation id), oldest first, " +
        "including already-acked messages. Returns an empty array for a thread_id with no messages, " +
        "including one that does not exist. Use limit and offset to page through long threads.")]
    public async Task<ToolData<IReadOnlyList<ConversationMessage>>> GetConversationHistory(string thread_id,
        int limit = 100, int offset = 0, CancellationToken cancellationToken = default) =>
        new(await service.GetConversationHistoryAsync(thread_id, limit, offset, cancellationToken));

    /// <summary>CLI hookと同じ形式の受信コンテキストを返します。</summary>
    [McpServerTool(Name = "get_hook_context", UseStructuredContent = true)]
    [Description("Lease messages and format the same context produced by the CLI hook command. " +
        "Pass exactly one of agent_id or working_directory. With working_directory, the inbox is the enabled " +
        "registered project whose ID is the containing Git repository name in invariant lowercase " +
        "(outside a Git repository, the working directory's own name when it contains AGENTS.md or CLAUDE.md); " +
        "when no such project exists, no message is leased and agent_id in the result is null.")]
    public async Task<ToolData<HookContextResult>> GetHookContext(string consumer_agent_id,
        string? agent_id = null, string? working_directory = null,
        string? hook_event_name = null, int limit = 50, int lease_seconds = 300,
        string? thread_id = null, string? message_type = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(agent_id) == string.IsNullOrWhiteSpace(working_directory))
            throw new ArgumentException("Specify exactly one of agent_id or working_directory.");
        var inboxAgentId = agent_id;
        if (inboxAgentId is null)
        {
            inboxAgentId = (await service.ResolveWorkspaceProjectAsync(working_directory!, cancellationToken))?.InboxAgentId;
            if (inboxAgentId is null) return new(new(null, null, false, []));
        }
        var messages = await service.GetMessagesAsync(inboxAgentId, limit, TimeSpan.FromSeconds(lease_seconds),
            thread_id, message_type, consumer_agent_id, cancellationToken);
        var context = HookContextFormatter.Format(inboxAgentId, consumer_agent_id, messages);
        return new(new(context, inboxAgentId, messages.Count > 0 &&
            string.Equals(hook_event_name, "Stop", StringComparison.Ordinal), messages));
    }

    /// <summary>認証トークンの設定状態と診断用世代IDを返します。</summary>
    [McpServerTool(Name = "get_auth_status", ReadOnly = true, UseStructuredContent = true)]
    [Description("Return whether the user authentication token is configured and its diagnostic generation ID, without exposing the token.")]
    public ToolData<AuthStatusResult> GetAuthStatus()
    {
        var credential = tokenService.Current;
        return new(new(credential is not null, credential?.GenerationId));
    }

    /// <summary>認証トークンを確認文字列付きで更新します。</summary>
    [McpServerTool(Name = "rotate_auth_token", Destructive = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ToolData<AuthRotationResult>))]
    [Description("Rotate the user authentication token when confirmation is exactly ROTATE. " +
        "The token value is never returned. Restart the server and all clients afterward.")]
    public CallToolResult RotateAuthToken(string confirmation)
    {
        if (!string.Equals(confirmation, "ROTATE", StringComparison.Ordinal))
        {
            return CreateResult(new ToolError(
                "confirmation_required", "validation/confirmation",
                "Token rotation requires confirmation to be exactly ROTATE.",
                "Review the restart and client reconfiguration impact, then retry with confirmation=ROTATE.",
                true), isError: true);
        }

        tokenService.Rotate();
        return CreateResult(new AuthRotationResult(true,
            "Restart ItogurumaServer, Codex, Claude Code, and clients that store the bearer token directly."));
    }

    private static CallToolResult CreateResult<T>(T data, bool isError = false)
    {
        var wrapped = new ToolData<T>(data);
        return new()
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(data, JsonOptions) }],
            StructuredContent = JsonSerializer.SerializeToElement(wrapped, JsonOptions),
            IsError = isError
        };
    }

    private static CallToolResult CreateProjectError(ProjectOperationException exception) =>
        CreateResult(new ProjectOperationToolError(
            exception.ErrorCode,
            "validation/project",
            exception.Message,
            "Call list_projects, verify the canonical project_id and inbox_agent_id, then retry.",
            false,
            exception.AttemptedProjectId,
            exception.Candidates), isError: true);
}

/// <summary>MCP構造化出力の互換ラッパーです。</summary>
public sealed record ToolData<T>(T Data);

/// <summary>実行中サーバーの製品情報です。</summary>
public sealed record VersionResult(string Name, string Version);

/// <summary>送信済みメッセージの識別子です。</summary>
public sealed record MessageSentResult(string MessageId);

/// <summary>メッセージ確認結果です。</summary>
public sealed record AcknowledgementResult(bool Acked);

/// <summary>エージェント削除結果です。</summary>
public sealed record UnregisterResult(bool Unregistered);

/// <summary>Project登録操作の結果です。</summary>
public sealed record ProjectDeleteResult(bool Deleted);

/// <summary>Project管理の修正候補を含む構造化エラーです。</summary>
public sealed record ProjectOperationToolError(
    string ErrorCode,
    string Category,
    string Summary,
    string SuggestedAction,
    bool Retryable,
    string? AttemptedProjectId,
    IReadOnlyList<ProjectCandidate> Candidates);

/// <summary>CLI hook互換のコンテキストです。</summary>
public sealed record HookContextResult(string? Context, string? AgentId, bool ShouldStop, IReadOnlyList<Message> Messages);

/// <summary>認証トークンの設定状態です。</summary>
public sealed record AuthStatusResult(bool Configured, string? GenerationId);

/// <summary>認証トークン更新結果です。</summary>
public sealed record AuthRotationResult(bool Rotated, string NextAction);

/// <summary>AIが回復方法を判断できるツールエラーです。</summary>
public sealed record ToolError(
    string ErrorCode,
    string Category,
    string Summary,
    string SuggestedAction,
    bool Retryable);

/// <summary>宛先Project IDの修正候補を含むツールエラーです。</summary>
public sealed record ProjectRecipientToolError(
    string ErrorCode,
    string Category,
    string Summary,
    string SuggestedAction,
    bool Retryable,
    string? AttemptedRecipient,
    IReadOnlyList<ProjectCandidate> Candidates);
