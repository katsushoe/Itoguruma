using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Itoguruma.Core;

/// <summary>CRの実行責任記録（change_request_responsibilities）を扱います。</summary>
public sealed partial class SqliteMessageStore
{
    // 移管通知の、移管先Project Inboxへの配送がACK済みかを同時に求めます。
    private const string SelectResponsibilitySql = """
        SELECT r.cr_key, r.responsible_project, r.responsible_task, r.pending_project, r.pending_task,
               r.transfer_message_id, r.updated_at,
               EXISTS(SELECT 1 FROM message_deliveries d
                      JOIN projects p ON p.inbox_agent_id = d.recipient_agent_id
                      WHERE d.message_id = r.transfer_message_id AND d.status = 'acked'
                        AND p.project_id = r.pending_project COLLATE ITOGURUMA_NOCASE)
        FROM change_request_responsibilities r WHERE r.cr_key = $key;
        """;

    /// <inheritdoc />
    public async Task<ChangeRequestResponsibility?> GetChangeRequestResponsibilityAsync(string crKey,
        CancellationToken cancellationToken = default)
    {
        RequireText(crKey, nameof(crKey));
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadResponsibilityAsync(connection, null, crKey, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ChangeRequestResponsibility> ClaimChangeRequestResponsibilityAsync(string crKey,
        string projectId, string taskId, CancellationToken cancellationToken = default)
    {
        RequireText(crKey, nameof(crKey)); RequireText(projectId, nameof(projectId)); RequireText(taskId, nameof(taskId));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR IGNORE INTO change_request_responsibilities(cr_key,responsible_project,responsible_task,updated_at)
                VALUES($key,$project,$task,$now);
                """;
            Add(insert, "$key", crKey); Add(insert, "$project", projectId); Add(insert, "$task", taskId);
            Add(insert, "$now", Format(Now()));
            if (await insert.ExecuteNonQueryAsync(cancellationToken) > 0)
                _logger.LogInformation("[ChangeRequest][Responsibility][Claimed] {CrKey} assigned to {ProjectId} task {TaskId}",
                    crKey, projectId, taskId);
        }
        var record = (await ReadResponsibilityAsync(connection, transaction, crKey, cancellationToken))!;
        if (record.TransferAccepted) record = await CompleteTransferAsync(connection, transaction, record, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return record;
    }

    /// <inheritdoc />
    public async Task<bool> BeginChangeRequestTransferAsync(string crKey, string fromProject, string fromTask,
        string toProject, string toTask, string transferMessageId, CancellationToken cancellationToken = default)
    {
        RequireText(crKey, nameof(crKey)); RequireText(transferMessageId, nameof(transferMessageId));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var record = await ReadResponsibilityAsync(connection, transaction, crKey, cancellationToken);
        if (record is null) return false;
        if (record.TransferAccepted) record = await CompleteTransferAsync(connection, transaction, record, cancellationToken);
        if (record.IsTransferPending || !record.Matches(fromProject, fromTask)) return false;
        await using var update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = """
            UPDATE change_request_responsibilities
            SET pending_project=$project, pending_task=$task, transfer_message_id=$message, updated_at=$now
            WHERE cr_key=$key;
            """;
        Add(update, "$key", crKey); Add(update, "$project", toProject); Add(update, "$task", toTask);
        Add(update, "$message", transferMessageId); Add(update, "$now", Format(Now()));
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _logger.LogInformation(
            "[ChangeRequest][Responsibility][TransferRequested] {CrKey} from {FromProject} task {FromTask} to {ToProject} task {ToTask}; message {MessageId}",
            crKey, fromProject, fromTask, toProject, toTask, transferMessageId);
        return true;
    }

    private async Task<ChangeRequestResponsibility> CompleteTransferAsync(SqliteConnection connection,
        SqliteTransaction transaction, ChangeRequestResponsibility record, CancellationToken cancellationToken)
    {
        var now = Now();
        await using var update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = """
            UPDATE change_request_responsibilities
            SET responsible_project=pending_project, responsible_task=pending_task,
                pending_project=NULL, pending_task=NULL, transfer_message_id=NULL, updated_at=$now
            WHERE cr_key=$key;
            """;
        Add(update, "$key", record.CrKey); Add(update, "$now", Format(now));
        await update.ExecuteNonQueryAsync(cancellationToken);
        _logger.LogInformation("[ChangeRequest][Responsibility][TransferCompleted] {CrKey} now assigned to {ProjectId} task {TaskId}",
            record.CrKey, record.PendingProject, record.PendingTask);
        return new(record.CrKey, record.PendingProject!, record.PendingTask!, null, null, null, false, now);
    }

    private static async Task<ChangeRequestResponsibility?> ReadResponsibilityAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string crKey, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = SelectResponsibilitySql; Add(command, "$key", crKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt64(7) != 0, Parse(reader.GetString(6)));
    }
}
