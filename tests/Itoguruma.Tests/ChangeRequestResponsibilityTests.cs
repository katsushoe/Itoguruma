using System.Text.Json;
using Itoguruma.Core;
using Xunit;

namespace Itoguruma.Tests;

public sealed class ChangeRequestResponsibilityTests : IDisposable
{
    private static readonly DateTimeOffset BeforeCutoff = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "itoguruma-cr-responsibility-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTaskRegistry _tasks = new();

    [Fact]
    public async Task SendMessage_WhenResponsibleTaskIsActiveAndOwned_DeliversAndRecordsResponsibility()
    {
        var service = await CreateServiceAsync();
        var path = CreateCr("itoguruma", "task-a");

        await SendAsync(service, path, "itoguruma", "task-a");
        var inspection = await service.InspectChangeRequestAsync(Payload(path, "itoguruma", "task-a"));

        Assert.Equal(2, inspection.SchemaVersion);
        Assert.Equal(ChangeRequestResponsibilityStates.Bound, inspection.ResponsibilityStatus);
    }

    [Theory]
    [InlineData(null, "task-a")]
    [InlineData("itoguruma", null)]
    public async Task SendMessage_WhenSchemaVersion2LacksResponsibility_IsRejected(string? project, string? task)
    {
        var service = await CreateServiceAsync();
        var path = CreateCr("itoguruma", "task-a");

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, project, task));

        Assert.Equal(ChangeRequestErrorCodes.ResponsibilityRequired, exception.ErrorCode);
    }

    [Fact]
    public async Task SendMessage_WhenCrFileLacksResponsibilityFields_IsRejected()
    {
        var service = await CreateServiceAsync();
        var path = CreateCr(null, null);

        await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(service, path, "itoguruma", "task-a"));
    }

    [Fact]
    public async Task SendMessage_WhenResponsibleProjectIsUnregistered_IsRejected()
    {
        var service = await CreateServiceAsync();
        var path = CreateCr("unknownproject", "task-a");

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, "unknownproject", "task-a"));

        Assert.Equal(ChangeRequestErrorCodes.ResponsibleProjectUnknown, exception.ErrorCode);
    }

    [Fact]
    public async Task SendMessage_WhenTaskDoesNotExist_IsRejected()
    {
        var service = await CreateServiceAsync();
        var path = CreateCr("itoguruma", "missing-task");

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, "itoguruma", "missing-task"));

        Assert.Equal(ChangeRequestErrorCodes.TaskNotFound, exception.ErrorCode);
    }

    [Fact]
    public async Task SendMessage_WhenTaskIsNotActive_IsRejected()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("expired-task", "itoguruma", "Expired");
        var path = CreateCr("itoguruma", "expired-task");

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, "itoguruma", "expired-task"));

        Assert.Equal(ChangeRequestErrorCodes.TaskNotActive, exception.ErrorCode);
    }

    [Fact]
    public async Task SendMessage_WhenCompletedCrNamesCompletedTask_Delivers()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("done-task", "itoguruma", "Completed");
        var path = CreateCr("itoguruma", "done-task", status: "完了");

        var id = await SendAsync(service, path, "itoguruma", "done-task", status: "完了");

        Assert.False(string.IsNullOrEmpty(id));
    }

    [Fact]
    public async Task SendMessage_WhenTaskBelongsToAnotherProject_IsRejected()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("moyai-task", "moyai", "Active");
        var path = CreateCr("itoguruma", "moyai-task");

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, "itoguruma", "moyai-task"));

        Assert.Equal(ChangeRequestErrorCodes.TaskOwnerMismatch, exception.ErrorCode);
    }

    [Fact]
    public async Task SendMessage_WhenAnotherTaskClaimsSameCr_IsRejectedAsDuplicate()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("task-b", "itoguruma", "Active");
        var path = CreateCr("itoguruma", "task-a");
        await SendAsync(service, path, "itoguruma", "task-a");
        await File.WriteAllTextAsync(path, CrText("itoguruma", "task-b", "未着手"));

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, "itoguruma", "task-b", key: "second"));

        Assert.Equal(ChangeRequestErrorCodes.ResponsibilityConflict, exception.ErrorCode);
    }

    [Fact]
    public async Task SendMessage_WhenHataoriIsNotConfigured_ThrowsUnavailable()
    {
        var service = await CreateServiceAsync(withRegistry: false);
        var path = CreateCr("itoguruma", "task-a");

        await Assert.ThrowsAsync<TaskRegistryUnavailableException>(() => SendAsync(service, path, "itoguruma", "task-a"));
    }

    [Fact]
    public async Task TransferChangeRequest_WhenNewProjectAcknowledges_CompletesTransfer()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("moyai-task", "moyai", "Active");
        var path = CreateCr("itoguruma", "task-a");
        await SendAsync(service, path, "itoguruma", "task-a");
        await File.WriteAllTextAsync(path, CrText("moyai", "moyai-task", "未着手"));

        var transfer = await service.TransferChangeRequestAsync("sender", "codex", "transfer-thread",
            Payload(path, "moyai", "moyai-task"));
        var pending = await service.InspectChangeRequestAsync(Payload(path, "moyai", "moyai-task"));
        var blocked = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            SendAsync(service, path, "moyai", "moyai-task", key: "during-transfer"));
        await AcknowledgeAsync(service, "moyai", transfer.MessageId);
        var completed = await service.InspectChangeRequestAsync(Payload(path, "moyai", "moyai-task"));

        Assert.Equal("itoguruma", transfer.FromProject);
        Assert.Equal("pending_acknowledgement", transfer.Status);
        Assert.Equal(ChangeRequestResponsibilityStates.TransferPending, pending.ResponsibilityStatus);
        Assert.Equal(ChangeRequestErrorCodes.TransferPending, blocked.ErrorCode);
        Assert.Equal(ChangeRequestResponsibilityStates.Bound, completed.ResponsibilityStatus);
        Assert.False(string.IsNullOrEmpty(await SendAsync(service, path, "moyai", "moyai-task", key: "after-transfer")));
    }

    [Fact]
    public async Task TransferChangeRequest_NotifiesBothProjects()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("moyai-task", "moyai", "Active");
        var path = CreateCr("itoguruma", "task-a");
        await SendAsync(service, path, "itoguruma", "task-a");
        await File.WriteAllTextAsync(path, CrText("moyai", "moyai-task", "未着手"));

        var transfer = await service.TransferChangeRequestAsync("sender", "codex", "transfer-thread",
            Payload(path, "moyai", "moyai-task"));

        Assert.Contains(await InboxAsync(service, "itoguruma"), message => message.MessageId == transfer.MessageId);
        Assert.Contains(await InboxAsync(service, "moyai"), message => message.MessageId == transfer.MessageId);
    }

    [Fact]
    public async Task TransferChangeRequest_WhenCrFileWasNotUpdated_IsRejected()
    {
        var service = await CreateServiceAsync();
        var path = CreateCr("itoguruma", "task-a");
        await SendAsync(service, path, "itoguruma", "task-a");

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            service.TransferChangeRequestAsync("sender", "codex", "transfer-thread", Payload(path, "itoguruma", "task-a")));

        Assert.Equal(ChangeRequestErrorCodes.TransferInvalid, exception.ErrorCode);
    }

    [Fact]
    public async Task TransferChangeRequest_WhenPayloadDiffersFromCrFile_IsRejected()
    {
        var service = await CreateServiceAsync();
        _tasks.Add("moyai-task", "moyai", "Active");
        var path = CreateCr("itoguruma", "task-a");
        await SendAsync(service, path, "itoguruma", "task-a");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.TransferChangeRequestAsync("sender", "codex", "transfer-thread", Payload(path, "moyai", "moyai-task")));
    }

    [Fact]
    public async Task SendMessage_WhenSchemaVersion1BeforeCutoff_DeliversWithWarning()
    {
        var service = await CreateServiceAsync();
        var path = CreateCr(null, null);

        await service.SendMessageAsync(new("sender", ["itoguruma"], "CR", "cr-thread", "codex",
            MessageType: "change_request", PayloadJson: LegacyPayload(path)));
        var inspection = await service.InspectChangeRequestAsync(LegacyPayload(path));

        Assert.Equal(ChangeRequestResponsibilityStates.NotRequired, inspection.ResponsibilityStatus);
        Assert.Single(inspection.Warnings!);
    }

    [Fact]
    public async Task SendMessage_WhenSchemaVersion1AfterCutoff_IsRejected()
    {
        var service = await CreateServiceAsync(now: ChangeRequestValidator.LegacySchemaCutoff);
        var path = CreateCr(null, null);

        var exception = await Assert.ThrowsAsync<ChangeRequestResponsibilityException>(() =>
            service.SendMessageAsync(new("sender", ["itoguruma"], "CR", "cr-thread", "codex",
                MessageType: "change_request", PayloadJson: LegacyPayload(path))));

        Assert.Equal(ChangeRequestErrorCodes.ResponsibilityRequired, exception.ErrorCode);
    }

    [Fact]
    public void HataoriParse_WhenEventStreamContainsTask_ReturnsTask()
    {
        var task = JsonSerializer.Serialize(new { taskId = "task-a", agentId = "itoguruma", status = "Active" });
        var response = JsonSerializer.Serialize(new { result = new { content = new[] { new { type = "text", text = task } } }, id = 1, jsonrpc = "2.0" });

        var result = HataoriTaskRegistry.Parse($"event: message\ndata: {response}\n\n", "task-a");

        Assert.Equal(new ResponsibleTaskInfo("task-a", "itoguruma", "Active"), result);
    }

    [Fact]
    public void HataoriParse_WhenToolReportsError_ReturnsNull()
    {
        var response = """{"result":{"content":[{"type":"text","text":"An error occurred invoking 'task_get'."}],"isError":true},"id":1,"jsonrpc":"2.0"}""";

        Assert.Null(HataoriTaskRegistry.Parse(response, "missing"));
    }

    [Fact]
    public void HataoriParse_WhenResponseIsNotJson_ThrowsUnavailable()
    {
        Assert.Throws<TaskRegistryUnavailableException>(() => HataoriTaskRegistry.Parse("<html></html>", "task-a"));
    }

    private async Task<MessagingService> CreateServiceAsync(bool withRegistry = true, DateTimeOffset? now = null)
    {
        _tasks.Add("task-a", "itoguruma", "Active");
        var store = new SqliteMessageStore(Path.Combine(_directory, "messages.db"));
        var service = new MessagingService(store,
            new ChangeRequestValidator(_directory, new FixedTimeProvider(now ?? BeforeCutoff)),
            withRegistry ? _tasks : null);
        await service.InitializeAsync();
        await service.RegisterProjectInboxAsync("itoguruma", "Itoguruma");
        await service.RegisterProjectInboxAsync("moyai", "Moyai");
        await service.RegisterProjectInboxAsync("sender", "Sender");
        return service;
    }

    private static Task<string> SendAsync(MessagingService service, string path, string? project, string? task,
        string status = "未着手", string key = "first") =>
        service.SendMessageAsync(new("sender", ["itoguruma"], "CR", "cr-thread", "codex",
            MessageType: "change_request", PayloadJson: Payload(path, project, task, status), IdempotencyKey: key));

    private static async Task<IReadOnlyList<Message>> InboxAsync(MessagingService service, string projectId)
    {
        var project = (await service.GetProjectAsync(projectId))!;
        return await service.GetMessagesAsync(project.InboxAgentId, consumerAgentId: project.InboxAgentId);
    }

    private static async Task AcknowledgeAsync(MessagingService service, string projectId, string messageId)
    {
        var project = (await service.GetProjectAsync(projectId))!;
        var message = (await service.GetMessagesAsync(project.InboxAgentId, consumerAgentId: project.InboxAgentId))
            .Single(item => item.MessageId == messageId);
        Assert.True(await service.AckMessageAsync(project.InboxAgentId, project.InboxAgentId, messageId, message.LeaseId));
    }

    private string CreateCr(string? project, string? task, string status = "未着手")
    {
        var directory = Path.Combine(_directory, "inbox", "Itoguruma");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "CR-responsibility.md");
        File.WriteAllText(path, CrText(project, task, status));
        return path;
    }

    private static string Payload(string path, string? project, string? task, string status = "未着手") =>
        JsonSerializer.Serialize(new
        {
            schema_version = 2,
            cr_path = path,
            source_project = "Moyai",
            target_project = "Itoguruma",
            priority = "高",
            status,
            responsible_project = project,
            responsible_task = task
        });

    private static string LegacyPayload(string path) => JsonSerializer.Serialize(new
    {
        schema_version = 1,
        cr_path = path,
        source_project = "Moyai",
        target_project = "Itoguruma",
        priority = "高",
        status = "未着手"
    });

    private static string CrText(string? project, string? task, string status)
    {
        var responsibility = project is null ? string.Empty : $"- 実行責任Project: {project}\n- 実行責任タスク: {task}\n";
        return $"""
            # Test CR

            - 依頼元: Moyai
            - 依頼先: Itoguruma
            - 優先度: 高
            - 状態: {status}
            {responsibility}
            ## 背景
            test

            ## 依頼内容
            test

            ## 完了条件
            test

            ## 受け取り結果
            test
            """;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private sealed class FakeTaskRegistry : ITaskRegistry
    {
        private readonly Dictionary<string, ResponsibleTaskInfo> _tasks = new(StringComparer.Ordinal);

        public void Add(string taskId, string agentId, string status) => _tasks[taskId] = new(taskId, agentId, status);

        public Task<ResponsibleTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_tasks.GetValueOrDefault(taskId));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
