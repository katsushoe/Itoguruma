using System.Text.Json;

namespace Itoguruma.Core;

public sealed class MessagingService(IMessageStore store, ChangeRequestValidator? changeRequestValidator = null,
    ITaskRegistry? taskRegistry = null)
{
    private static readonly HashSet<string> MessageTypes = new(StringComparer.Ordinal)
        { "message", "notification", "system", "change_request" };
    private readonly ChangeRequestResponsibilityPolicy _responsibility = new(store, taskRegistry);

    public Task InitializeAsync(CancellationToken cancellationToken = default) => store.InitializeAsync(cancellationToken);

    public Task<Agent> RegisterAgentAsync(string agentId, string agentType, string projectId, string? name = null,
        string? sessionId = null, string? metadataJson = null, CancellationToken cancellationToken = default)
    {
        ValidateJson(metadataJson, nameof(metadataJson));
        return store.RegisterAgentAsync(agentId, agentType, projectId, name, sessionId, metadataJson, cancellationToken);
    }

    internal Task<Agent> RegisterAgentAsync(string agentId, string agentType,
        CancellationToken cancellationToken = default) =>
        store is SqliteMessageStore sqlite
            ? sqlite.RegisterLegacyAgentAsync(agentId, agentType, cancellationToken)
            : throw new NotSupportedException("Legacy registration is only available to database compatibility tests.");

    public Task<Project> RegisterProjectInboxAsync(string projectId, string displayName,
        CancellationToken cancellationToken = default) =>
        store.RegisterProjectInboxAsync(projectId, displayName, cancellationToken);

    public Task<IReadOnlyList<Agent>> ListAgentsAsync(CancellationToken cancellationToken = default) =>
        store.ListAgentsAsync(cancellationToken);

    public Task<bool> UnregisterAgentAsync(string agentId, CancellationToken cancellationToken = default) =>
        store.UnregisterAgentAsync(agentId, cancellationToken);

    public Task<AgentHistoryDeleteResult> DeleteAgentHistoryAsync(string agentId, bool dryRun,
        CancellationToken cancellationToken = default) =>
        store.DeleteAgentHistoryAsync(agentId, dryRun, cancellationToken);

    public async Task<string> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken = default)
    {
        if (!MessageTypes.Contains(request.MessageType))
            throw new ArgumentException($"Unsupported message type: {request.MessageType}", nameof(request));
        ValidateJson(request.PayloadJson, nameof(request.PayloadJson));
        if (request.MessageType == "change_request")
        {
            if (changeRequestValidator is null)
                throw new ArgumentException("change_request delivery is not configured.", nameof(request));
            var inspection = await changeRequestValidator.InspectAsync(request.PayloadJson, cancellationToken: cancellationToken);
            if (inspection.SchemaVersion >= 2)
            {
                var projectId = await _responsibility.ValidateTaskAsync(inspection, cancellationToken);
                await _responsibility.ClaimAsync(inspection, projectId, cancellationToken);
            }
        }
        return await store.SendMessageAsync(request, cancellationToken);
    }

    /// <summary>
    /// CRの実行責任を移管します。CR正本は新しい実行責任へ更新済みである必要があり、
    /// 旧・新Projectへ移管通知を送ります。新ProjectがACKするまで移管は確定しません。
    /// </summary>
    public async Task<ChangeRequestTransferResult> TransferChangeRequestAsync(string senderAgentId, string provider,
        string threadId, string? payloadJson, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        if (changeRequestValidator is null)
            throw new InvalidOperationException("change_request delivery is not configured.");
        var inspection = await changeRequestValidator.InspectAsync(payloadJson, cancellationToken: cancellationToken);
        if (inspection.SchemaVersion < 2)
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.ResponsibilityRequired,
                "transfer_change_request requires change_request schema_version 2.");
        var toProject = await _responsibility.ValidateTaskAsync(inspection, cancellationToken);
        var record = await _responsibility.RequireTransferableAsync(inspection, toProject, cancellationToken);
        var fromProject = record.EffectiveProject;
        var fromTask = record.EffectiveTask;
        var toTask = inspection.ResponsibleTask!;
        var notification = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["schema_version"] = 1,
            ["kind"] = "change_request_transfer",
            ["cr_path"] = inspection.CrPath,
            ["from_project"] = fromProject,
            ["from_task"] = fromTask,
            ["to_project"] = toProject,
            ["to_task"] = toTask
        });
        var messageId = await store.SendMessageAsync(new SendMessageRequest(senderAgentId, [fromProject, toProject],
            $"CR responsibility transfer: {Path.GetFileName(inspection.CrPath)} from {fromProject} ({fromTask}) to {toProject} ({toTask}). " +
            $"The transfer completes when {toProject} acknowledges this message.",
            threadId, provider, MessageType: "notification", PayloadJson: notification,
            IdempotencyKey: idempotencyKey), cancellationToken);
        if (!await store.BeginChangeRequestTransferAsync(ChangeRequestResponsibilityPolicy.KeyOf(inspection),
                fromProject, fromTask, toProject, toTask, messageId, cancellationToken))
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.ResponsibilityConflict,
                "The recorded responsibility changed while the transfer was being requested. Inspect the CR and retry.");
        return new(messageId, inspection.CrPath, fromProject, fromTask, toProject, toTask, "pending_acknowledgement");
    }

    public Task<IReadOnlyList<Message>> GetMessagesAsync(string agentId, int limit = 50,
        TimeSpan? leaseDuration = null, string? threadId = null, string? messageType = null,
        string? consumerAgentId = null,
        CancellationToken cancellationToken = default) =>
        store.GetMessagesAsync(agentId, limit, leaseDuration, threadId, messageType, consumerAgentId, cancellationToken);

    /// <summary>保存済みpayloadとCRファイルの現在状態を再検証します。</summary>
    public async Task<ChangeRequestInspection> InspectChangeRequestAsync(string? payloadJson,
        CancellationToken cancellationToken = default)
    {
        if (changeRequestValidator is null)
            throw new InvalidOperationException("change_request delivery is not configured.");
        var inspection = await changeRequestValidator.InspectAsync(payloadJson, requireStatusMatch: false, cancellationToken);
        if (inspection.SchemaVersion < 2) return inspection;
        var projectId = await _responsibility.ValidateTaskAsync(inspection, cancellationToken);
        return inspection with
        {
            ResponsibilityStatus = await _responsibility.DescribeAsync(inspection, projectId, cancellationToken)
        };
    }

    public Task<bool> AckMessageAsync(string agentId, string consumerAgentId, string messageId, string leaseId,
        CancellationToken cancellationToken = default) =>
        store.AckMessageAsync(agentId, consumerAgentId, messageId, leaseId, cancellationToken);

    public Task<IReadOnlyList<ConversationMessage>> GetConversationHistoryAsync(string threadId, int limit = 100,
        int offset = 0, CancellationToken cancellationToken = default) =>
        store.GetConversationHistoryAsync(threadId, limit, offset, cancellationToken);

    public Task<Project> AddProjectAsync(ProjectMutation mutation, CancellationToken cancellationToken = default) =>
        store.AddProjectAsync(mutation, cancellationToken);
    public Task<Project> UpdateProjectAsync(ProjectMutation mutation, CancellationToken cancellationToken = default) =>
        store.UpdateProjectAsync(mutation, cancellationToken);
    public Task<Project> SetProjectEnabledAsync(string projectId, bool enabled, CancellationToken cancellationToken = default) =>
        store.SetProjectEnabledAsync(projectId, enabled, cancellationToken);
    public Task<bool> DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
        store.DeleteProjectAsync(projectId, cancellationToken);
    public Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        store.ListProjectsAsync(cancellationToken);
    public Task<Project?> GetProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
        store.GetProjectAsync(projectId, cancellationToken);

    /// <summary>
    /// 作業ディレクトリのGitリポジトリ（リポジトリ外ではエージェント指示ファイルのある作業ディレクトリ自身）に対応する
    /// 有効な登録Projectを返します。該当しない場合はnullです。
    /// </summary>
    public async Task<Project?> ResolveWorkspaceProjectAsync(string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        var projectId = ProjectWorkspace.FindProjectId(workingDirectory);
        if (projectId is null) return null;
        var project = await store.GetProjectAsync(projectId, cancellationToken);
        return project is { Enabled: true } ? project : null;
    }

    private static void ValidateJson(string? value, string name)
    {
        if (value is null) return;
        try { using var _ = JsonDocument.Parse(value); }
        catch (JsonException ex) { throw new ArgumentException("Value must be valid JSON.", name, ex); }
    }
}
