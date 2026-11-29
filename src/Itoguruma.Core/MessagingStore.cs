using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Itoguruma.Core;

public sealed partial class SqliteMessageStore(string databasePath, TimeProvider? timeProvider = null,
    ILogger<SqliteMessageStore>? logger = null) : IMessageStore
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ILogger<SqliteMessageStore> _logger = logger ?? NullLogger<SqliteMessageStore>.Instance;
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = false
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await using var connection = await OpenAsync(cancellationToken);
        await DatabaseMigrator.MigrateAsync(connection, cancellationToken);
    }

    private static class DatabaseMigrator
    {
        public static async Task MigrateAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            await using var versionCommand = connection.CreateCommand();
            versionCommand.Transaction = (SqliteTransaction)transaction;
            versionCommand.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(await versionCommand.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
            if (version < 1) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            CREATE TABLE IF NOT EXISTS agents (
              agent_id TEXT PRIMARY KEY, name TEXT NOT NULL, agent_type TEXT NOT NULL,
              session_id TEXT NULL, created_at TEXT NOT NULL, last_seen_at TEXT NOT NULL,
              metadata_json TEXT NULL);
            CREATE TABLE IF NOT EXISTS messages (
              message_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL,
              sender_agent_id TEXT NOT NULL REFERENCES agents(agent_id),
              reply_to_message_id TEXT NULL REFERENCES messages(message_id),
              message_type TEXT NOT NULL CHECK(message_type IN ('message','notification','system','change_request')),
              body TEXT NOT NULL, payload_json TEXT NULL, created_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS message_deliveries (
              message_id TEXT NOT NULL REFERENCES messages(message_id),
              recipient_agent_id TEXT NOT NULL REFERENCES agents(agent_id),
              status TEXT NOT NULL CHECK(status IN ('pending','leased','acked')),
              lease_until TEXT NULL, delivered_at TEXT NULL, acked_at TEXT NULL,
              PRIMARY KEY(message_id, recipient_agent_id));
            CREATE INDEX IF NOT EXISTS ix_deliveries_inbox
              ON message_deliveries(recipient_agent_id, status, lease_until);
            CREATE INDEX IF NOT EXISTS ix_messages_thread ON messages(thread_id, created_at);
            PRAGMA user_version=1;
            """, cancellationToken);
            if (version < 2) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            ALTER TABLE messages ADD COLUMN idempotency_key TEXT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_messages_sender_idempotency
              ON messages(sender_agent_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
            PRAGMA user_version=2;
            """, cancellationToken);
            if (version < 3) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            CREATE TABLE messages_v3 (
              message_id TEXT PRIMARY KEY, thread_id TEXT NOT NULL,
              sender_agent_id TEXT NOT NULL REFERENCES agents(agent_id),
              reply_to_message_id TEXT NULL REFERENCES messages_v3(message_id),
              message_type TEXT NOT NULL CHECK(message_type IN ('message','notification','system','change_request')),
              body TEXT NOT NULL, payload_json TEXT NULL, created_at TEXT NOT NULL,
              idempotency_key TEXT NULL);
            INSERT INTO messages_v3 SELECT message_id,thread_id,sender_agent_id,reply_to_message_id,
              message_type,body,payload_json,created_at,idempotency_key FROM messages;
            CREATE TABLE message_deliveries_v3 (
              message_id TEXT NOT NULL REFERENCES messages_v3(message_id),
              recipient_agent_id TEXT NOT NULL REFERENCES agents(agent_id),
              status TEXT NOT NULL CHECK(status IN ('pending','leased','acked')),
              lease_until TEXT NULL, delivered_at TEXT NULL, acked_at TEXT NULL,
              PRIMARY KEY(message_id, recipient_agent_id));
            INSERT INTO message_deliveries_v3 SELECT message_id,recipient_agent_id,status,
              lease_until,delivered_at,acked_at FROM message_deliveries;
            DROP TABLE message_deliveries;
            DROP TABLE messages;
            ALTER TABLE messages_v3 RENAME TO messages;
            ALTER TABLE message_deliveries_v3 RENAME TO message_deliveries;
            CREATE INDEX ix_deliveries_inbox ON message_deliveries(recipient_agent_id,status,lease_until);
            CREATE INDEX ix_messages_thread ON messages(thread_id,created_at);
            CREATE UNIQUE INDEX ux_messages_sender_idempotency
              ON messages(sender_agent_id,idempotency_key) WHERE idempotency_key IS NOT NULL;
            PRAGMA user_version=3;
            """, cancellationToken);
            if (version < 4) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            ALTER TABLE messages ADD COLUMN provider TEXT NOT NULL DEFAULT 'unknown';
            PRAGMA user_version=4;
            """, cancellationToken);
            if (version < 5) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            CREATE TABLE projects (
              project_id TEXT PRIMARY KEY, display_name TEXT NOT NULL,
              inbox_agent_id TEXT NOT NULL UNIQUE, enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
              created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE audit_log (
              audit_id INTEGER PRIMARY KEY AUTOINCREMENT, event_type TEXT NOT NULL,
              subject_id TEXT NOT NULL, created_at TEXT NOT NULL);
            PRAGMA user_version=5;
            """, cancellationToken);
            if (version < 6)
            {
                await EnsureNoProjectCaseConflictsAsync(connection, (SqliteTransaction)transaction, cancellationToken);
                await ApplyAsync(connection, (SqliteTransaction)transaction, """
                CREATE UNIQUE INDEX ux_projects_id_nocase
                  ON projects(project_id COLLATE ITOGURUMA_NOCASE);
                PRAGMA user_version=6;
                """, cancellationToken);
            }
            if (version < 7) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            ALTER TABLE audit_log ADD COLUMN correlation_id TEXT NULL;
            ALTER TABLE audit_log ADD COLUMN message_count INTEGER NULL;
            ALTER TABLE audit_log ADD COLUMN delivery_count INTEGER NULL;
            ALTER TABLE audit_log ADD COLUMN thread_count INTEGER NULL;
            PRAGMA user_version=7;
            """, cancellationToken);
            if (version < 8) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            ALTER TABLE agents ADD COLUMN project_id TEXT NULL REFERENCES projects(project_id);
            UPDATE agents SET project_id=(SELECT project_id FROM projects WHERE inbox_agent_id=agents.agent_id)
              WHERE agent_type='project_inbox' AND project_id IS NULL;
            CREATE INDEX ix_agents_project_id ON agents(project_id);
            PRAGMA user_version=8;
            """, cancellationToken);
            if (version < 9) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            ALTER TABLE message_deliveries ADD COLUMN lease_id TEXT NULL;
            ALTER TABLE message_deliveries ADD COLUMN lease_owner_agent_id TEXT NULL;
            ALTER TABLE message_deliveries ADD COLUMN delivery_attempt_count INTEGER NOT NULL DEFAULT 0;
            PRAGMA user_version=9;
            """, cancellationToken);
            if (version < 10) await ApplyAsync(connection, (SqliteTransaction)transaction, """
            CREATE TABLE change_request_responsibilities (
              cr_key TEXT PRIMARY KEY, responsible_project TEXT NOT NULL, responsible_task TEXT NOT NULL,
              pending_project TEXT NULL, pending_task TEXT NULL,
              transfer_message_id TEXT NULL REFERENCES messages(message_id), updated_at TEXT NOT NULL);
            PRAGMA user_version=10;
            """, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        private static async Task EnsureNoProjectCaseConflictsAsync(SqliteConnection connection,
            SqliteTransaction transaction, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = """
                SELECT project_id FROM projects
                GROUP BY project_id COLLATE ITOGURUMA_NOCASE HAVING COUNT(*) > 1 LIMIT 1;
                """;
            if (await command.ExecuteScalarAsync(cancellationToken) is string projectId)
                throw new ProjectOperationException(ProjectErrorCodes.ProjectCaseConflict,
                    $"Project IDs differ only by case: {projectId}");
        }

        private static async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction,
            string sql, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = sql; await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<Agent> RegisterAgentAsync(string agentId, string agentType, string projectId, string? name = null,
        string? sessionId = null, string? metadataJson = null, CancellationToken cancellationToken = default)
    {
        RequireText(agentId, nameof(agentId)); RequireText(agentType, nameof(agentType));
        if (string.Equals(agentType, "project_inbox", StringComparison.Ordinal))
            throw new ProjectOperationException(ProjectErrorCodes.AgentTypeConflict,
                "Project Inbox agents must be registered with register_project_inbox.", projectId);
        projectId = NormalizeProjectId(projectId);
        var now = Now();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await EnsureEnabledProjectAsync(connection, transaction, projectId, cancellationToken);
        await using var existing = connection.CreateCommand(); existing.Transaction = transaction;
        existing.CommandText = "SELECT agent_type FROM agents WHERE agent_id=$id"; Add(existing, "$id", agentId);
        if (await existing.ExecuteScalarAsync(cancellationToken) is string existingType
            && !string.Equals(existingType, agentType, StringComparison.Ordinal))
            throw new ProjectOperationException(ProjectErrorCodes.AgentTypeConflict,
                "The agent ID is already registered with a different agent type.", projectId);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO agents(agent_id,name,agent_type,session_id,created_at,last_seen_at,metadata_json,project_id)
            VALUES($id,$name,$type,$session,$now,$now,$metadata,$project)
            ON CONFLICT(agent_id) DO UPDATE SET name=$name, agent_type=$type,
              session_id=$session, last_seen_at=$now, metadata_json=$metadata, project_id=$project;
            """;
        command.Parameters.AddWithValue("$id", agentId);
        command.Parameters.AddWithValue("$name", name ?? agentId);
        command.Parameters.AddWithValue("$type", agentType);
        command.Parameters.AddWithValue("$session", (object?)sessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", Format(now));
        command.Parameters.AddWithValue("$metadata", (object?)metadataJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$project", projectId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new Agent(agentId, name ?? agentId, agentType, sessionId, now, now, metadataJson, projectId);
    }

    internal async Task<Agent> RegisterLegacyAgentAsync(string agentId, string agentType,
        CancellationToken cancellationToken = default)
    {
        RequireText(agentId, nameof(agentId)); RequireText(agentType, nameof(agentType));
        var now = Now(); await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agents(agent_id,name,agent_type,session_id,created_at,last_seen_at,metadata_json,project_id)
            VALUES($id,$id,$type,NULL,$now,$now,NULL,NULL)
            ON CONFLICT(agent_id) DO UPDATE SET agent_type=$type,last_seen_at=$now;
            """;
        Add(command, "$id", agentId); Add(command, "$type", agentType); Add(command, "$now", Format(now));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new(agentId, agentId, agentType, null, now, now, null);
    }

    internal Task<Agent> RegisterAgentAsync(string agentId, string agentType) =>
        RegisterLegacyAgentAsync(agentId, agentType);

    public async Task<IReadOnlyList<Agent>> ListAgentsAsync(CancellationToken cancellationToken = default)
    {
        var agents = new List<Agent>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT agent_id,name,agent_type,session_id,created_at,last_seen_at,metadata_json,project_id FROM agents ORDER BY agent_id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            agents.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), Parse(reader.GetString(4)),
                Parse(reader.GetString(5)), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        return agents;
    }

    public async Task<Project> RegisterProjectInboxAsync(string projectId, string displayName,
        CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId); RequireText(displayName, nameof(displayName));
        var now = Format(Now());
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using var conflict = connection.CreateCommand(); conflict.Transaction = transaction;
        conflict.CommandText = "SELECT agent_type FROM agents WHERE agent_id=$id"; Add(conflict, "$id", projectId);
        if (await conflict.ExecuteScalarAsync(cancellationToken) is string type && type != "project_inbox")
            throw new ProjectOperationException(ProjectErrorCodes.AgentTypeConflict,
                "The Project Inbox ID is already registered with a different agent type.", projectId);
        await using var disabled = connection.CreateCommand(); disabled.Transaction = transaction;
        disabled.CommandText = "SELECT enabled FROM projects WHERE project_id=$id COLLATE ITOGURUMA_NOCASE";
        Add(disabled, "$id", projectId);
        if (await disabled.ExecuteScalarAsync(cancellationToken) is long enabled && enabled == 0)
            throw new ProjectOperationException(ProjectErrorCodes.DisabledProject,
                "The project is disabled and cannot be registered or updated.", projectId);
        await using var project = connection.CreateCommand(); project.Transaction = transaction;
        project.CommandText = """
            INSERT INTO projects(project_id,display_name,inbox_agent_id,enabled,created_at,updated_at)
            VALUES($id,$name,$id,1,$now,$now)
            ON CONFLICT(project_id) DO UPDATE SET display_name=$name,inbox_agent_id=$id,updated_at=$now;
            """;
        Add(project, "$id", projectId); Add(project, "$name", displayName); Add(project, "$now", now);
        await project.ExecuteNonQueryAsync(cancellationToken);
        await using var agent = connection.CreateCommand(); agent.Transaction = transaction;
        agent.CommandText = """
            INSERT INTO agents(agent_id,name,agent_type,session_id,created_at,last_seen_at,metadata_json,project_id)
            VALUES($id,$name,'project_inbox',NULL,$now,$now,NULL,$id)
            ON CONFLICT(agent_id) DO UPDATE SET name=$name,last_seen_at=$now,project_id=$id;
            """;
        Add(agent, "$id", projectId); Add(agent, "$name", displayName); Add(agent, "$now", now);
        await agent.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, transaction, "project_inbox_registered", projectId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetProjectAsync(projectId, cancellationToken))!;
    }

    private static async Task EnsureEnabledProjectAsync(SqliteConnection connection, SqliteTransaction transaction, string projectId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT enabled FROM projects WHERE project_id=$id COLLATE ITOGURUMA_NOCASE";
        Add(command, "$id", projectId);
        var enabled = await command.ExecuteScalarAsync(cancellationToken);
        if (enabled is null) throw new ProjectOperationException(ProjectErrorCodes.UnknownProject, "Unknown parent project.", projectId);
        if (Convert.ToInt32(enabled, System.Globalization.CultureInfo.InvariantCulture) == 0)
            throw new ProjectOperationException(ProjectErrorCodes.DisabledProject, "Parent project is disabled.", projectId);
    }

    public async Task<bool> UnregisterAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        RequireText(agentId, nameof(agentId));
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agents WHERE agent_id=$id;";
        Add(command, "$id", agentId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<AgentHistoryDeleteResult> DeleteAgentHistoryAsync(string agentId, bool dryRun,
        CancellationToken cancellationToken = default)
    {
        RequireText(agentId, nameof(agentId));
        var correlationId = Guid.NewGuid().ToString("N");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            await EnsureAgentExistsAsync(connection, (SqliteTransaction)transaction, agentId, cancellationToken);
            await CreateAgentHistoryPlanAsync(connection, (SqliteTransaction)transaction, agentId, cancellationToken);
            var messageCount = await CountAsync(connection, (SqliteTransaction)transaction,
                "SELECT COUNT(*) FROM temp.agent_history_messages", agentId, cancellationToken);
            var deliveryCount = await CountAsync(connection, (SqliteTransaction)transaction, """
                SELECT COUNT(*) FROM message_deliveries
                WHERE recipient_agent_id=$id OR message_id IN (SELECT message_id FROM temp.agent_history_messages)
                """, agentId, cancellationToken);
            var threadCount = await CountAsync(connection, (SqliteTransaction)transaction, """
                SELECT COUNT(DISTINCT thread_id) FROM messages
                WHERE message_id IN (SELECT message_id FROM temp.agent_history_messages)
                   OR message_id IN (SELECT message_id FROM message_deliveries WHERE recipient_agent_id=$id)
                """, agentId, cancellationToken);

            if (dryRun)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new(agentId, true, messageCount, deliveryCount, threadCount, true, correlationId);
            }

            await ExecuteAsync(connection, (SqliteTransaction)transaction, """
                DELETE FROM message_deliveries
                WHERE recipient_agent_id=$id OR message_id IN (SELECT message_id FROM temp.agent_history_messages)
                """, agentId, cancellationToken);
            await ExecuteAsync(connection, (SqliteTransaction)transaction,
                "DELETE FROM messages WHERE message_id IN (SELECT message_id FROM temp.agent_history_messages)",
                agentId, cancellationToken);
            await AuditAgentHistoryDeleteAsync(connection, (SqliteTransaction)transaction, agentId,
                correlationId, messageCount, deliveryCount, threadCount, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(agentId, false, messageCount, deliveryCount, threadCount, true, correlationId);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task EnsureAgentExistsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string agentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM agents WHERE agent_id=$id)";
        Add(command, "$id", agentId);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken),
                System.Globalization.CultureInfo.InvariantCulture) == 0)
            throw new AgentHistoryOperationException(AgentHistoryErrorCodes.AgentNotFound, "Agent does not exist.");
    }

    private static async Task CreateAgentHistoryPlanAsync(SqliteConnection connection, SqliteTransaction transaction,
        string agentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TEMP TABLE agent_history_messages(message_id TEXT PRIMARY KEY);
            INSERT INTO temp.agent_history_messages(message_id)
            WITH RECURSIVE affected(message_id) AS (
              SELECT message_id FROM messages WHERE sender_agent_id=$id
              UNION
              SELECT child.message_id FROM messages child
              JOIN affected parent ON child.reply_to_message_id=parent.message_id
            )
            SELECT message_id FROM affected;
            """;
        Add(command, "$id", agentId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> CountAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, string agentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "$id", agentId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, string agentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "$id", agentId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task AuditAgentHistoryDeleteAsync(SqliteConnection connection, SqliteTransaction transaction,
        string agentId, string correlationId, int messageCount, int deliveryCount, int threadCount,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_log(event_type,subject_id,created_at,correlation_id,message_count,delivery_count,thread_count)
            VALUES('agent_history_deleted',$id,$now,$correlation,$messages,$deliveries,$threads)
            """;
        Add(command, "$id", agentId); Add(command, "$now", Format(Now()));
        Add(command, "$correlation", correlationId); Add(command, "$messages", messageCount);
        Add(command, "$deliveries", deliveryCount); Add(command, "$threads", threadCount);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken = default)
    {
        RequireText(request.SenderAgentId, nameof(request.SenderAgentId));
        RequireText(request.Body, nameof(request.Body)); RequireText(request.ThreadId, nameof(request.ThreadId));
        var provider = NormalizeProvider(request.Provider);
        if (request.Recipients.Count == 0) throw new ArgumentException("At least one recipient is required.", nameof(request));
        var messageId = Guid.NewGuid().ToString("N");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            if (request.IdempotencyKey is not null)
            {
                await using var existing = connection.CreateCommand();
                existing.Transaction = (SqliteTransaction)transaction;
                existing.CommandText = "SELECT message_id FROM messages WHERE sender_agent_id=$sender AND idempotency_key=$key";
                Add(existing, "$sender", request.SenderAgentId); Add(existing, "$key", request.IdempotencyKey);
                if (await existing.ExecuteScalarAsync(cancellationToken) is string existingId)
                {
                    var existingRecipients = await GetDeliveryRecipientsAsync(
                        connection, (SqliteTransaction)transaction, existingId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    _logger.LogInformation(
                        "[Messaging][Send][IdempotentReplay] Message {MessageId} reused for sender {SenderAgentId}, thread {ThreadId}; persisted recipients {ResolvedRecipients}; requested projects {RequestedRecipients}",
                        existingId, request.SenderAgentId, request.ThreadId, string.Join(',', existingRecipients),
                        string.Join(',', request.Recipients));
                    return existingId;
                }
            }
            await using (var message = connection.CreateCommand())
            {
                message.Transaction = (SqliteTransaction)transaction;
                message.CommandText = """
                    INSERT OR IGNORE INTO messages(message_id,thread_id,sender_agent_id,provider,reply_to_message_id,message_type,body,payload_json,created_at,idempotency_key)
                    VALUES($id,$thread,$sender,$provider,$reply,$type,$body,$payload,$created,$key)
                    """;
                Add(message, "$id", messageId); Add(message, "$thread", request.ThreadId);
                Add(message, "$sender", request.SenderAgentId); Add(message, "$provider", provider);
                Add(message, "$reply", request.ReplyToMessageId);
                Add(message, "$type", request.MessageType); Add(message, "$body", request.Body);
                Add(message, "$payload", request.PayloadJson); Add(message, "$created", Format(Now()));
                Add(message, "$key", request.IdempotencyKey);
                var inserted = await message.ExecuteNonQueryAsync(cancellationToken);
                if (inserted == 0 && request.IdempotencyKey is not null)
                {
                    await using var existing = connection.CreateCommand();
                    existing.Transaction = (SqliteTransaction)transaction;
                    existing.CommandText = "SELECT message_id FROM messages WHERE sender_agent_id=$sender AND idempotency_key=$key";
                    Add(existing, "$sender", request.SenderAgentId); Add(existing, "$key", request.IdempotencyKey);
                    var existingId = (string?)await existing.ExecuteScalarAsync(cancellationToken)
                        ?? throw new InvalidOperationException("Idempotent message could not be resolved.");
                    var existingRecipients = await GetDeliveryRecipientsAsync(
                        connection, (SqliteTransaction)transaction, existingId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    _logger.LogInformation(
                        "[Messaging][Send][IdempotentReplay] Message {MessageId} reused for sender {SenderAgentId}, thread {ThreadId}; persisted recipients {ResolvedRecipients}; requested projects {RequestedRecipients}",
                        existingId, request.SenderAgentId, request.ThreadId, string.Join(',', existingRecipients),
                        string.Join(',', request.Recipients));
                    return existingId;
                }
            }
            var resolvedRecipients = new List<string>();
            foreach (var recipient in request.Recipients.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                RequireText(recipient, nameof(request.Recipients));
                var resolvedRecipient = await ResolveRecipientAsync(
                    connection, (SqliteTransaction)transaction, recipient, cancellationToken);
                await using var delivery = connection.CreateCommand();
                delivery.Transaction = (SqliteTransaction)transaction;
                delivery.CommandText = "INSERT INTO message_deliveries(message_id,recipient_agent_id,status) VALUES($id,$recipient,'pending')";
                Add(delivery, "$id", messageId); Add(delivery, "$recipient", resolvedRecipient);
                await delivery.ExecuteNonQueryAsync(cancellationToken);
                resolvedRecipients.Add(resolvedRecipient);
            }
            await transaction.CommitAsync(cancellationToken);
            _logger.LogInformation(
                "[Messaging][Send] Message {MessageId} queued from {SenderAgentId} to {ResolvedRecipients}; requested projects {RequestedRecipients}; thread {ThreadId}; type {MessageType}",
                messageId, request.SenderAgentId, string.Join(',', resolvedRecipients),
                string.Join(',', request.Recipients), request.ThreadId, request.MessageType);
            return messageId;
        }
        catch (Exception exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _logger.LogError(exception,
                "[Messaging][Send][Failure] Message queueing failed from {SenderAgentId}; requested projects {RequestedRecipients}; thread {ThreadId}; type {MessageType}",
                request.SenderAgentId, string.Join(',', request.Recipients), request.ThreadId, request.MessageType);
            throw;
        }
    }

    public async Task<IReadOnlyList<Message>> GetMessagesAsync(string agentId, int limit = 50,
        TimeSpan? leaseDuration = null, string? threadId = null, string? messageType = null,
        string? consumerAgentId = null,
        CancellationToken cancellationToken = default)
    {
        RequireText(agentId, nameof(agentId));
        var leaseOwnerAgentId = consumerAgentId ?? agentId;
        RequireText(leaseOwnerAgentId, nameof(consumerAgentId));
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        var now = Now(); var leaseUntil = now + (leaseDuration ?? TimeSpan.FromMinutes(5));
        var messages = new List<Message>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE message_deliveries SET status='leased', lease_until=$lease,
              lease_id=lower(hex(randomblob(16))),
              lease_owner_agent_id=$lease_owner, delivery_attempt_count=delivery_attempt_count+1,
              delivered_at=COALESCE(delivered_at,$now)
            WHERE rowid IN (SELECT d.rowid FROM message_deliveries d JOIN messages m ON m.message_id=d.message_id
              WHERE d.recipient_agent_id=$agent AND (d.status='pending' OR (d.status='leased' AND d.lease_until <= $now))
              AND ($thread IS NULL OR m.thread_id=$thread)
              AND ($type IS NULL OR m.message_type=$type) ORDER BY m.created_at LIMIT $limit)
            RETURNING message_id;
            """;
        Add(command, "$lease", Format(leaseUntil)); Add(command, "$now", Format(now));
        Add(command, "$lease_owner", leaseOwnerAgentId);
        Add(command, "$agent", agentId); Add(command, "$thread", threadId); Add(command, "$limit", limit);
        Add(command, "$type", messageType);
        var ids = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString(0));
        foreach (var id in ids)
        {
            await using var select = connection.CreateCommand(); select.Transaction = (SqliteTransaction)transaction;
            select.CommandText = """
                SELECT m.message_id,m.thread_id,m.sender_agent_id,m.provider,m.reply_to_message_id,m.message_type,
                  m.body,m.payload_json,m.created_at,d.status,d.lease_until,d.lease_id,
                  d.lease_owner_agent_id,d.delivery_attempt_count FROM messages m
                JOIN message_deliveries d ON d.message_id=m.message_id
                WHERE m.message_id=$id AND d.recipient_agent_id=$agent;
                """;
            Add(select, "$id", id); Add(select, "$agent", agentId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) messages.Add(ReadMessage(reader));
        }
        await transaction.CommitAsync(cancellationToken);
        _logger.LogInformation(
            "[Messaging][Lease] Inbox {AgentId} leased {MessageCount} messages {MessageIds} to owner {LeaseOwnerAgentId}; thread filter {ThreadId}; type filter {MessageType}; lease until {LeaseUntil}",
            agentId, messages.Count, string.Join(',', messages.Select(message => message.MessageId)), leaseOwnerAgentId,
            threadId, messageType, leaseUntil);
        return messages.OrderBy(x => x.CreatedAt).ToArray();
    }

    private static async Task<IReadOnlyList<string>> GetDeliveryRecipientsAsync(SqliteConnection connection,
        SqliteTransaction transaction, string messageId, CancellationToken cancellationToken)
    {
        var recipients = new List<string>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT recipient_agent_id FROM message_deliveries WHERE message_id=$id ORDER BY recipient_agent_id";
        Add(command, "$id", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) recipients.Add(reader.GetString(0));
        return recipients;
    }

    public async Task<IReadOnlyList<ConversationMessage>> GetConversationHistoryAsync(string threadId, int limit = 100,
        int offset = 0, CancellationToken cancellationToken = default)
    {
        RequireText(threadId, nameof(threadId));
        if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var history = new List<ConversationMessage>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT message_id,thread_id,sender_agent_id,provider,reply_to_message_id,message_type,body,payload_json,created_at
            FROM messages WHERE thread_id=$thread ORDER BY created_at ASC LIMIT $limit OFFSET $offset;
            """;
        Add(command, "$thread", threadId); Add(command, "$limit", limit); Add(command, "$offset", offset);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            history.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), Parse(reader.GetString(8))));
        return history;
    }

    public async Task<bool> AckMessageAsync(string agentId, string consumerAgentId, string messageId, string leaseId,
        CancellationToken cancellationToken = default)
    {
        RequireText(agentId, nameof(agentId));
        RequireText(consumerAgentId, nameof(consumerAgentId));
        RequireText(messageId, nameof(messageId));
        RequireText(leaseId, nameof(leaseId));
        var now = Format(Now());
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE message_deliveries SET status='acked',acked_at=$now,lease_until=NULL
            WHERE message_id=$message AND recipient_agent_id=$agent AND status='leased'
              AND lease_id=$lease_id AND lease_owner_agent_id=$lease_owner;
            """;
        Add(command, "$now", now); Add(command, "$message", messageId); Add(command, "$agent", agentId);
        Add(command, "$lease_id", leaseId); Add(command, "$lease_owner", consumerAgentId);
        var acknowledged = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        _logger.LogInformation(
            "[Messaging][Ack] Inbox {AgentId} acknowledgement by owner {LeaseOwnerAgentId} for message {MessageId}: {Acknowledged}",
            agentId, consumerAgentId, messageId, acknowledged);
        return acknowledged;
    }

    public async Task<Project> AddProjectAsync(ProjectMutation mutation, CancellationToken cancellationToken = default)
    {
        ValidateMutation(mutation, true);
        var projectId = ProjectIdPolicy.Normalize(mutation.ProjectId);
        var now = Format(Now());
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO projects(project_id,display_name,inbox_agent_id,enabled,created_at,updated_at)
            VALUES($id,$name,$inbox,1,$now,$now);
            """;
        Add(command, "$id", projectId); Add(command, "$name", mutation.DisplayName ?? projectId);
        Add(command, "$inbox", mutation.InboxAgentId); Add(command, "$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditAsync(connection, (SqliteTransaction)transaction, "project_added", projectId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetProjectAsync(projectId, cancellationToken))!;
    }

    public async Task<Project> UpdateProjectAsync(ProjectMutation mutation, CancellationToken cancellationToken = default)
    {
        ValidateMutation(mutation, false);
        var projectId = ProjectIdPolicy.Normalize(mutation.ProjectId);
        var now = Format(Now());
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE projects SET display_name=COALESCE($name,display_name),
              inbox_agent_id=COALESCE($inbox,inbox_agent_id),updated_at=$now
              WHERE project_id=$id COLLATE ITOGURUMA_NOCASE;
            """;
        Add(command, "$id", projectId); Add(command, "$name", mutation.DisplayName);
        Add(command, "$inbox", mutation.InboxAgentId); Add(command, "$now", now);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw new ProjectOperationException(ProjectErrorCodes.UnknownProject, "Unknown project.");
        await AuditAsync(connection, (SqliteTransaction)transaction, "project_updated", projectId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetProjectAsync(projectId, cancellationToken))!;
    }

    public async Task<Project> SetProjectEnabledAsync(string projectId, bool enabled, CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId); var now = Format(Now());
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE projects SET enabled=$enabled,updated_at=$now
            WHERE project_id=$id COLLATE ITOGURUMA_NOCASE;
            """;
        Add(command, "$enabled", enabled ? 1 : 0); Add(command, "$now", now); Add(command, "$id", projectId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw new ProjectOperationException(ProjectErrorCodes.UnknownProject, "Unknown project.");
        await AuditAsync(connection, (SqliteTransaction)transaction, enabled ? "project_enabled" : "project_disabled", projectId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (await GetProjectAsync(projectId, cancellationToken))!;
    }

    public async Task<bool> DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId); var now = Format(Now());
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using var referenced = connection.CreateCommand(); referenced.Transaction = (SqliteTransaction)transaction;
        referenced.CommandText = """
            SELECT EXISTS(SELECT 1 FROM projects p JOIN agents a ON a.agent_id=p.inbox_agent_id
              JOIN message_deliveries d ON d.recipient_agent_id=a.agent_id
              WHERE p.project_id=$id COLLATE ITOGURUMA_NOCASE);
            """;
        Add(referenced, "$id", projectId);
        if (Convert.ToInt32(await referenced.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) != 0)
            throw new ProjectOperationException(ProjectErrorCodes.ProjectReferenced, "Project is referenced by delivery history; disable it instead.");
        await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "DELETE FROM projects WHERE project_id=$id COLLATE ITOGURUMA_NOCASE";
        Add(command, "$id", projectId);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (deleted) await AuditAsync(connection, (SqliteTransaction)transaction, "project_deleted", projectId, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken); return deleted;
    }

    public async Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<Project>(); await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT project_id,display_name,inbox_agent_id,enabled,created_at,updated_at FROM projects ORDER BY project_id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadProject(reader)); return result;
    }

    public async Task<Project?> GetProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        projectId = NormalizeProjectId(projectId); await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = """
            SELECT project_id,display_name,inbox_agent_id,enabled,created_at,updated_at
            FROM projects WHERE project_id=$id COLLATE ITOGURUMA_NOCASE;
            """;
        Add(command, "$id", projectId); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadProject(reader) : null;
    }

    private async Task<string> ResolveRecipientAsync(SqliteConnection connection, SqliteTransaction transaction,
        string recipient, CancellationToken cancellationToken)
    {
        var normalizedRecipient = ProjectIdPolicy.Normalize(recipient);
        if (!ProjectIdPolicy.IsValid(normalizedRecipient))
        {
            var projects = await ListProjectsAsync(connection, transaction, cancellationToken);
            throw new ProjectOperationException(
                ProjectErrorCodes.InvalidProjectId,
                "Project ID must match ^[a-z][a-z0-9_]*$ after invariant lowercase normalization.",
                recipient,
                ProjectIdPolicy.FindCandidates(recipient, projects));
        }
        await using var project = connection.CreateCommand(); project.Transaction = transaction;
        project.CommandText = """
            SELECT project_id,display_name,inbox_agent_id,enabled FROM projects
            WHERE project_id=$id COLLATE ITOGURUMA_NOCASE;
            """;
        Add(project, "$id", normalizedRecipient);
        await using var reader = await project.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await reader.DisposeAsync();
            var now = Format(Now());
            await using var addProject = connection.CreateCommand(); addProject.Transaction = transaction;
            addProject.CommandText = """
                INSERT INTO projects(project_id,display_name,inbox_agent_id,enabled,created_at,updated_at)
                VALUES($id,$id,$id,1,$now,$now);
                """;
            Add(addProject, "$id", normalizedRecipient); Add(addProject, "$now", now);
            await addProject.ExecuteNonQueryAsync(cancellationToken);
            await AuditAsync(connection, transaction, "project_auto_registered", normalizedRecipient, now, cancellationToken);
            return await RegisterProjectInboxAsync(
                connection, transaction, normalizedRecipient, normalizedRecipient, cancellationToken);
        }
        var projectId = reader.GetString(0);
        var displayName = reader.GetString(1);
        var inbox = reader.GetString(2);
        var enabled = reader.GetInt32(3) != 0;
        await reader.DisposeAsync();
        if (!enabled)
            throw new ProjectOperationException(
                ProjectErrorCodes.DisabledProject,
                "Project recipient is disabled.",
                recipient,
                [new ProjectCandidate(projectId, displayName, false)]);
        return await RegisterProjectInboxAsync(connection, transaction, projectId, inbox, cancellationToken);
    }

    private async Task<string> RegisterProjectInboxAsync(SqliteConnection connection, SqliteTransaction transaction,
        string projectId, string inbox, CancellationToken cancellationToken)
    {
        await using var register = connection.CreateCommand(); register.Transaction = transaction;
        register.CommandText = """
            INSERT OR IGNORE INTO agents(agent_id,name,agent_type,session_id,created_at,last_seen_at,metadata_json,project_id)
            VALUES($id,$id,'project_inbox',NULL,$now,$now,NULL,$project);
            """;
        Add(register, "$id", inbox); Add(register, "$project", projectId); Add(register, "$now", Format(Now()));
        if (await register.ExecuteNonQueryAsync(cancellationToken) == 1)
            await AuditAsync(connection, transaction, "project_inbox_registered", projectId, Format(Now()), cancellationToken);
        return inbox;
    }

    private static async Task AuditAsync(SqliteConnection connection, SqliteTransaction transaction,
        string eventType, string subjectId, string now, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO audit_log(event_type,subject_id,created_at) VALUES($event,$subject,$now)";
        Add(command, "$event", eventType); Add(command, "$subject", subjectId); Add(command, "$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void ValidateMutation(ProjectMutation mutation, bool requireInbox)
    {
        RequireText(mutation.ProjectId, nameof(mutation.ProjectId));
        var normalizedProjectId = ProjectIdPolicy.Normalize(mutation.ProjectId);
        if (!ProjectIdPolicy.IsValid(normalizedProjectId))
            throw new ProjectOperationException(ProjectErrorCodes.InvalidProjectId,
                "Project ID must match ^[a-z][a-z0-9_]*$ after invariant lowercase normalization.",
                mutation.ProjectId);
        if (requireInbox) RequireText(mutation.InboxAgentId ?? string.Empty, nameof(mutation.InboxAgentId));
        if (mutation.DisplayName is not null) RequireText(mutation.DisplayName, nameof(mutation.DisplayName));
        if (mutation.InboxAgentId is not null) RequireText(mutation.InboxAgentId, nameof(mutation.InboxAgentId));
    }

    private static async Task<IReadOnlyList<Project>> ListProjectsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var projects = new List<Project>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT project_id,display_name,inbox_agent_id,enabled,created_at,updated_at FROM projects ORDER BY project_id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) projects.Add(ReadProject(reader));
        return projects;
    }

    private static Project ReadProject(SqliteDataReader reader) => new(ProjectIdPolicy.Normalize(reader.GetString(0)), reader.GetString(1),
        reader.GetString(2), reader.GetInt32(3) != 0, Parse(reader.GetString(4)), Parse(reader.GetString(5)));

    private static string NormalizeProjectId(string projectId)
    {
        var normalized = ProjectIdPolicy.Normalize(projectId);
        if (!ProjectIdPolicy.IsValid(normalized))
            throw new ProjectOperationException(ProjectErrorCodes.InvalidProjectId,
                "Project ID must match ^[a-z][a-z0-9_]*$ after invariant lowercase normalization.",
                projectId);
        return normalized;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.CreateCollation("ITOGURUMA_NOCASE",
            (left, right) => string.Compare(left, right, StringComparison.OrdinalIgnoreCase));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await command.ExecuteNonQueryAsync(cancellationToken); return connection;
    }
    private DateTimeOffset Now() => _timeProvider.GetUtcNow();
    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    private static void Add(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    private static void RequireText(string value, string name) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Value is required.", name); }
    private static Message ReadMessage(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6),
        r.IsDBNull(7) ? null : r.GetString(7), Parse(r.GetString(8)), r.GetString(9),
        r.IsDBNull(10) ? null : Parse(r.GetString(10)), r.GetString(11), r.GetString(12), r.GetInt32(13));

    private static string NormalizeProvider(string provider) => NormalizeProviderOrNull(provider)
        ?? throw new ProviderValidationException(
            "Provider must contain only ASCII letters, digits, or hyphens and must not be unknown.",
            nameof(provider));

    private static string? NormalizeProviderOrNull(string provider)
    {
        var normalized = provider.Trim().ToLowerInvariant();
        return normalized.Length > 0
            && !string.Equals(normalized, "unknown", StringComparison.Ordinal)
            && normalized.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')
            ? normalized
            : null;
    }
}

/// <summary>送信要求のProviderが無効であることを示します。</summary>
public sealed class ProviderValidationException(string message, string parameterName)
    : ArgumentException(message, parameterName);
