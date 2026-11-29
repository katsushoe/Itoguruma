namespace Itoguruma.Core;

/// <summary>CR実行責任の検証で返すエラーコードです。</summary>
public static class ChangeRequestErrorCodes
{
    public const string ResponsibilityRequired = "ITG_CR_RESPONSIBILITY_REQUIRED";
    public const string ResponsibleProjectUnknown = "ITG_CR_RESPONSIBLE_PROJECT_UNKNOWN";
    public const string TaskNotFound = "ITG_CR_TASK_NOT_FOUND";
    public const string TaskNotActive = "ITG_CR_TASK_NOT_ACTIVE";
    public const string TaskOwnerMismatch = "ITG_CR_TASK_OWNER_MISMATCH";
    public const string ResponsibilityConflict = "ITG_CR_RESPONSIBILITY_CONFLICT";
    public const string TransferPending = "ITG_CR_TRANSFER_PENDING";
    public const string TransferInvalid = "ITG_CR_TRANSFER_INVALID";
}

/// <summary>CR実行責任の検証に失敗したことを表します。</summary>
public sealed class ChangeRequestResponsibilityException(string errorCode, string message)
    : ArgumentException(message)
{
    public string ErrorCode { get; } = errorCode;
}

/// <summary>タスク管理（Hataori）へ問い合わせできないことを表します。</summary>
public sealed class TaskRegistryUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>タスク管理に登録された実行責任タスクの情報です。</summary>
public sealed record ResponsibleTaskInfo(string TaskId, string AgentId, string Status);

/// <summary>実行責任タスクを照会するタスク管理（Hataori）の抽象です。</summary>
public interface ITaskRegistry
{
    /// <summary>Taskを返します。存在しない場合はnullです。問い合わせできない場合は<see cref="TaskRegistryUnavailableException"/>を投げます。</summary>
    Task<ResponsibleTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default);
}

/// <summary>CRごとに記録した実行責任です。移管中は移管先と移管通知のIDを持ちます。</summary>
public sealed record ChangeRequestResponsibility(
    string CrKey,
    string ResponsibleProject,
    string ResponsibleTask,
    string? PendingProject,
    string? PendingTask,
    string? TransferMessageId,
    bool TransferAccepted,
    DateTimeOffset UpdatedAt)
{
    /// <summary>移管通知がACK済みなら移管先、そうでなければ現在の実行責任Projectです。</summary>
    public string EffectiveProject => TransferAccepted ? PendingProject! : ResponsibleProject;

    /// <summary>移管通知がACK済みなら移管先、そうでなければ現在の実行責任タスクです。</summary>
    public string EffectiveTask => TransferAccepted ? PendingTask! : ResponsibleTask;

    /// <summary>移管通知の受領確認を待っているかを返します。</summary>
    public bool IsTransferPending => PendingTask is not null && !TransferAccepted;

    /// <summary>指定したProjectとTaskが有効な実行責任と一致するかを返します。</summary>
    public bool Matches(string project, string task) =>
        string.Equals(EffectiveProject, project, StringComparison.Ordinal)
        && string.Equals(EffectiveTask, task, StringComparison.Ordinal);
}

/// <summary>実行責任の移管要求の結果です。</summary>
public sealed record ChangeRequestTransferResult(
    string MessageId,
    string CrPath,
    string FromProject,
    string FromTask,
    string ToProject,
    string ToTask,
    string Status);

/// <summary>CRの実行責任（Project・Hataori Task・記録済みの責任）を検証します。</summary>
internal sealed class ChangeRequestResponsibilityPolicy(IMessageStore store, ITaskRegistry? taskRegistry)
{
    private const string ActiveStatus = "Active";
    private static readonly HashSet<string> StatusesRequiringActiveTask = new(StringComparer.Ordinal) { "未着手", "対応中" };

    /// <summary>実行責任ProjectとHataori Taskを検証し、正規化したProject IDを返します。</summary>
    public async Task<string> ValidateTaskAsync(ChangeRequestInspection inspection, CancellationToken cancellationToken)
    {
        var projectId = ProjectIdPolicy.Normalize(inspection.ResponsibleProject!);
        var project = ProjectIdPolicy.IsValid(projectId) ? await store.GetProjectAsync(projectId, cancellationToken) : null;
        if (project is not { Enabled: true })
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.ResponsibleProjectUnknown,
                $"responsible_project is not a registered and enabled Itoguruma project: {inspection.ResponsibleProject}");
        if (taskRegistry is null)
            throw new TaskRegistryUnavailableException("Hataori is not configured. Set Itoguruma:HataoriMcpUrl and restart the server.");
        var task = await taskRegistry.GetTaskAsync(inspection.ResponsibleTask!, cancellationToken)
            ?? throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TaskNotFound,
                $"responsible_task was not found in Hataori: {inspection.ResponsibleTask}");
        if (!string.Equals(task.AgentId, project.ProjectId, StringComparison.OrdinalIgnoreCase))
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TaskOwnerMismatch,
                $"responsible_task belongs to agent '{task.AgentId}', not to responsible_project '{project.ProjectId}'.");
        if (StatusesRequiringActiveTask.Contains(inspection.CurrentStatus)
            && !string.Equals(task.Status, ActiveStatus, StringComparison.Ordinal))
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TaskNotActive,
                $"responsible_task must be Active while the CR is '{inspection.CurrentStatus}'; Hataori reports '{task.Status}'.");
        return project.ProjectId;
    }

    /// <summary>記録済みの実行責任と比較した状態を返します（DBは更新しません）。</summary>
    public async Task<string> DescribeAsync(ChangeRequestInspection inspection, string projectId,
        CancellationToken cancellationToken)
    {
        var record = await store.GetChangeRequestResponsibilityAsync(KeyOf(inspection), cancellationToken);
        if (record is null) return ChangeRequestResponsibilityStates.Unbound;
        if (record.IsTransferPending) return ChangeRequestResponsibilityStates.TransferPending;
        return record.Matches(projectId, inspection.ResponsibleTask!)
            ? ChangeRequestResponsibilityStates.Bound
            : ChangeRequestResponsibilityStates.Conflict;
    }

    /// <summary>実行責任を記録し、記録済みの責任と異なる場合や移管中の場合は拒否します。</summary>
    public async Task ClaimAsync(ChangeRequestInspection inspection, string projectId, CancellationToken cancellationToken)
    {
        var record = await store.ClaimChangeRequestResponsibilityAsync(
            KeyOf(inspection), projectId, inspection.ResponsibleTask!, cancellationToken);
        if (record.IsTransferPending)
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TransferPending,
                $"Responsibility transfer to '{record.PendingProject}' ({record.PendingTask}) is waiting for the new project to acknowledge message {record.TransferMessageId}.");
        if (!record.Matches(projectId, inspection.ResponsibleTask!))
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.ResponsibilityConflict,
                $"This CR is already assigned to '{record.EffectiveProject}' ({record.EffectiveTask}). Use transfer_change_request to change the responsible task.");
    }

    /// <summary>移管前の記録を返します。移管できない状態なら拒否します。</summary>
    public async Task<ChangeRequestResponsibility> RequireTransferableAsync(ChangeRequestInspection inspection,
        string projectId, CancellationToken cancellationToken)
    {
        var record = await store.GetChangeRequestResponsibilityAsync(KeyOf(inspection), cancellationToken)
            ?? throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TransferInvalid,
                "This CR has no recorded responsibility. Send the change_request instead of transferring it.");
        if (record.IsTransferPending)
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TransferPending,
                $"A transfer to '{record.PendingProject}' ({record.PendingTask}) is already waiting for acknowledgement.");
        if (record.Matches(projectId, inspection.ResponsibleTask!))
            throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.TransferInvalid,
                "The CR file already names the recorded responsible task. Update the CR file to the new responsible project and task first.");
        return record;
    }

    /// <summary>責任記録のキー（実体パスを小文字化したもの）を返します。</summary>
    public static string KeyOf(ChangeRequestInspection inspection) =>
        Path.GetFullPath(inspection.CanonicalPath).ToLowerInvariant();
}
