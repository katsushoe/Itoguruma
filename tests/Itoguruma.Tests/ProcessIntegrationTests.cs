using System.Diagnostics;
using System.Text.Json;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Itoguruma.Core;
using Xunit;

namespace Itoguruma.Tests;

public sealed class ProcessIntegrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "itoguruma-process-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task McpServer_WhenToolsAreCalled_CompletesMessageLifecycle()
    {
        var databasePath = Path.Combine(_directory, "mcp.db");
        var requests = new[]
        {
            Request(1, "initialize", new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { },
                clientInfo = new { name = "itoguruma-tests", version = "1.0" }
            }),
            ToolRequest(2, "register_project_inbox", new { project_id = "testproject", display_name = "Test Project" }),
            ToolRequest(3, "register_agent", new { agent_id = "sender", agent_type = "test", project_id = "testproject" }),
            ToolRequest(4, "register_agent", new { agent_id = "recipient", agent_type = "test", project_id = "testproject" }),
            ToolRequest(5, "send_message", new
            {
                sender_agent_id = "sender",
                recipient = "recipient",
                provider = "codex",
                body = "integration message",
                thread_id = "integration"
            }),
            ToolRequest(6, "get_messages", new { agent_id = "recipient", consumer_agent_id = "worker-a" })
        };

        var result = await RunMcpAsync(requests, databasePath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(6, result.Output.Count);
        Assert.All(result.Output, response => Assert.False(response.RootElement.TryGetProperty("error", out _)));
        Assert.Equal(ProductInfo.Version, result.Output[0].RootElement.GetProperty("result")
            .GetProperty("serverInfo").GetProperty("version").GetString());
        var messages = StructuredData(result.Output[5]);
        var message = Assert.Single(messages.EnumerateArray());
        Assert.Equal("integration message", message.GetProperty("body").GetString());
        Assert.Equal("codex", message.GetProperty("provider").GetString());
        var messageId = message.GetProperty("messageId").GetString();
        var leaseId = message.GetProperty("leaseId").GetString();

        var acknowledgement = await RunMcpAsync(
        [
            ToolRequest(6, "ack_message", new
            {
                agent_id = "recipient", consumer_agent_id = "worker-a",
                message_id = messageId, lease_id = leaseId
            }),
            ToolRequest(7, "get_messages", new { agent_id = "recipient", consumer_agent_id = "worker-a" })
        ], databasePath);

        Assert.True(StructuredData(acknowledgement.Output[0]).GetProperty("acked").GetBoolean());
        Assert.Empty(StructuredData(acknowledgement.Output[1]).EnumerateArray());
    }

    [Fact]
    public async Task McpServer_WhenToolsAreListed_AdvertisesTypedStructuredOutputSchemas()
    {
        var result = await RunMcpAsync(
        [
            Request(1, "initialize", new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { },
                clientInfo = new { name = "itoguruma-tests", version = "1.0" }
            }),
            Request(2, "tools/list", new { })
        ], Path.Combine(_directory, "mcp-tools-list.db"));

        var tools = result.Output[1].RootElement.GetProperty("result").GetProperty("tools");
        string[] callToolResultTools =
        [
            "register_agent", "register_project_inbox", "unregister_agent",
            "delete_agent_history", "inspect_change_request", "rotate_auth_token",
            "get_project", "add_project", "update_project", "set_project_enabled", "delete_project"
        ];

        foreach (var name in callToolResultTools)
        {
            var tool = Assert.Single(tools.EnumerateArray(), item =>
                item.GetProperty("name").GetString() == name);
            var properties = tool.GetProperty("outputSchema").GetProperty("properties");
            Assert.True(properties.TryGetProperty("data", out _), $"{name} should expose the ToolData.data schema.");
            Assert.False(properties.TryGetProperty("structuredContent", out _),
                $"{name} must not expose CallToolResult.structuredContent as its output schema.");
        }
    }

    [Fact]
    public async Task McpServer_WhenConversationHistoryIsRequested_ReturnsMessagesInChronologicalOrder()
    {
        var databasePath = Path.Combine(_directory, "mcp-history.db");
        var requests = new[]
        {
            ToolRequest(0, "register_project_inbox", new { project_id = "testproject", display_name = "Test Project" }),
            ToolRequest(1, "register_agent", new { agent_id = "sender", agent_type = "test", project_id = "testproject" }),
            ToolRequest(2, "register_agent", new { agent_id = "recipient", agent_type = "test", project_id = "testproject" }),
            ToolRequest(3, "send_message", new
            {
                sender_agent_id = "sender", recipient = "recipient", provider = "codex",
                body = "first", thread_id = "history"
            }),
            ToolRequest(4, "send_message", new
            {
                sender_agent_id = "recipient", recipient = "sender", provider = "claude-code",
                body = "second", thread_id = "history"
            }),
            ToolRequest(5, "get_conversation_history", new { thread_id = "history" })
        };

        var result = await RunMcpAsync(requests, databasePath);

        Assert.Equal(0, result.ExitCode);
        var history = StructuredData(result.Output[5]).EnumerateArray().ToArray();
        Assert.Equal(2, history.Length);
        Assert.Equal("first", history[0].GetProperty("body").GetString());
        Assert.Equal("codex", history[0].GetProperty("provider").GetString());
        Assert.Equal("second", history[1].GetProperty("body").GetString());
        Assert.Equal("claude-code", history[1].GetProperty("provider").GetString());
    }

    [Fact]
    public async Task McpServer_WhenConversationHistoryThreadDoesNotExist_ReturnsEmptyArray()
    {
        var databasePath = Path.Combine(_directory, "mcp-history-missing.db");

        var result = await RunMcpAsync(
            [ToolRequest(1, "get_conversation_history", new { thread_id = "missing-thread" })], databasePath);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(StructuredData(result.Output[0]).EnumerateArray());
    }

    [Fact]
    public async Task McpServer_WhenAgentHistoryIsDeleted_SupportsDryRunAndUnregister()
    {
        var databasePath = Path.Combine(_directory, "mcp-agent-history.db");
        var result = await RunMcpAsync([
            ToolRequest(0, "register_project_inbox", new { project_id = "testproject", display_name = "Test Project" }),
            ToolRequest(1, "register_agent", new { agent_id = "target", agent_type = "test", project_id = "testproject" }),
            ToolRequest(2, "register_agent", new { agent_id = "other", agent_type = "test", project_id = "testproject" }),
            ToolRequest(3, "send_message", new
            {
                sender_agent_id = "target", recipient = "other", provider = "codex",
                body = "secret-body", thread_id = "delete-thread"
            }),
            ToolRequest(4, "delete_agent_history", new { agent_id = "target", dry_run = true }),
            ToolRequest(5, "delete_agent_history", new { agent_id = "target", dry_run = false }),
            ToolRequest(6, "unregister_agent", new { agent_id = "target" })
        ], databasePath);

        var preview = StructuredData(result.Output[4]);
        var deleted = StructuredData(result.Output[5]);
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, preview.GetProperty("messageCount").GetInt32());
        Assert.False(deleted.GetProperty("dryRun").GetBoolean());
        Assert.True(StructuredData(result.Output[6]).GetProperty("unregistered").GetBoolean());
        Assert.DoesNotContain("secret-body", result.Output[3].RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-body", result.Output[4].RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_WhenMessageReferencesUnknownProject_AutoRegistersAndDelivers()
    {
        var databasePath = Path.Combine(_directory, "mcp-error.db");
        var requests = new[]
        {
            ToolRequest(0, "register_project_inbox", new { project_id = "testproject", display_name = "Test Project" }),
            ToolRequest(1, "register_agent", new { agent_id = "sender", agent_type = "test", project_id = "testproject" }),
            ToolRequest(2, "send_message", new
            {
                sender_agent_id = "sender",
                recipient = "missingrecipient",
                provider = "codex",
                body = "integration message",
                thread_id = "integration",
                idempotency_key = "integration-unknown-recipient"
            }),
            ToolRequest(3, "get_messages", new
                { agent_id = "missingrecipient", consumer_agent_id = "worker-a" })
        };

        var result = await RunMcpAsync(requests, databasePath);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.Output[2].RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        var message = Assert.Single(StructuredData(result.Output[3]).EnumerateArray());
        Assert.Equal("integration message", message.GetProperty("body").GetString());
    }

    [Fact]
    public async Task McpServer_WhenProjectIdIsInvalid_ReturnsRegisteredProjectCandidates()
    {
        var databasePath = Path.Combine(_directory, "mcp-invalid-project.db");
        var store = new SqliteMessageStore(databasePath);
        await store.InitializeAsync();
        await store.RegisterAgentAsync("sender", "test");
        await store.AddProjectAsync(new("moyai", "Moyai", "project-inbox-moyai"));

        var result = await RunMcpAsync([
            ToolRequest(1, "send_message", new
            {
                sender_agent_id = "sender", recipient = "moyai-codex-root", provider = "codex",
                body = "blocked", thread_id = "invalid-project", idempotency_key = "invalid-project-1"
            })], databasePath);

        var toolResult = result.Output[0].RootElement.GetProperty("result");
        Assert.True(toolResult.GetProperty("isError").GetBoolean());
        using var errorDocument = JsonDocument.Parse(
            toolResult.GetProperty("content")[0].GetProperty("text").GetString()!);
        var error = errorDocument.RootElement;
        Assert.Equal(ProjectErrorCodes.InvalidProjectId, error.GetProperty("errorCode").GetString());
        Assert.Equal("moyai-codex-root", error.GetProperty("attemptedRecipient").GetString());
        var candidate = Assert.Single(error.GetProperty("candidates").EnumerateArray());
        Assert.Equal("moyai", candidate.GetProperty("projectId").GetString());
        Assert.True(candidate.GetProperty("enabled").GetBoolean());
        Assert.Empty(await store.GetConversationHistoryAsync("invalid-project"));
    }

    [Fact]
    public async Task McpServer_WhenProjectsAreListed_ReturnsCanonicalRegistry()
    {
        var databasePath = Path.Combine(_directory, "mcp-list-projects.db");
        var store = new SqliteMessageStore(databasePath);
        await store.InitializeAsync();
        await store.AddProjectAsync(new("Moyai", "Moyai", "project-inbox-moyai"));

        var result = await RunMcpAsync([
            ToolRequest(1, "list_projects", new { })
        ], databasePath);

        var project = Assert.Single(StructuredData(result.Output[0]).EnumerateArray());
        Assert.Equal("moyai", project.GetProperty("projectId").GetString());
        Assert.Equal("project-inbox-moyai", project.GetProperty("inboxAgentId").GetString());
        Assert.True(project.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task McpServer_ProjectManagementTools_UseTheSharedRegistry()
    {
        var databasePath = Path.Combine(_directory, "mcp-project-management.db");
        var result = await RunMcpAsync([
            ToolRequest(1, "add_project", new
                { project_id = "kotodama", inbox_agent_id = "project-inbox-kotodama", display_name = "Kotodama" }),
            ToolRequest(2, "get_project", new { project_id = "kotodama" }),
            ToolRequest(3, "update_project", new { project_id = "kotodama", display_name = "Kotodama Knowledge" }),
            ToolRequest(4, "set_project_enabled", new { project_id = "kotodama", enabled = false }),
            ToolRequest(5, "delete_project", new { project_id = "kotodama" })
        ], databasePath);

        Assert.All(result.Output, response => Assert.False(response.RootElement.TryGetProperty("error", out _)));
        Assert.Equal("project-inbox-kotodama", StructuredData(result.Output[0]).GetProperty("inboxAgentId").GetString());
        Assert.Equal("kotodama", StructuredData(result.Output[1]).GetProperty("projectId").GetString());
        Assert.Equal("Kotodama Knowledge", StructuredData(result.Output[2]).GetProperty("displayName").GetString());
        Assert.False(StructuredData(result.Output[3]).GetProperty("enabled").GetBoolean());
        Assert.True(StructuredData(result.Output[4]).GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task McpServer_RegisterProjectInbox_ReflectsGithubieSelfTestInBothLists()
    {
        var databasePath = Path.Combine(_directory, "mcp-register-project-inbox.db");
        var result = await RunMcpAsync([
            ToolRequest(1, "register_project_inbox", new
                { project_id = "GithubieSelfTest", display_name = "Githubie Self Test" }),
            ToolRequest(2, "register_project_inbox", new
                { project_id = "githubieselftest", display_name = "Githubie Self Test" }),
            ToolRequest(3, "list_projects", new { }),
            ToolRequest(4, "list_agents", new { })
        ], databasePath);

        Assert.All(result.Output, response => Assert.False(response.RootElement.TryGetProperty("error", out _)));
        var project = Assert.Single(StructuredData(result.Output[2]).EnumerateArray());
        var agent = Assert.Single(StructuredData(result.Output[3]).EnumerateArray());
        Assert.Equal("githubieselftest", project.GetProperty("projectId").GetString());
        Assert.Equal("githubieselftest", agent.GetProperty("agentId").GetString());
        Assert.Equal("githubieselftest", agent.GetProperty("projectId").GetString());
        Assert.Equal("project_inbox", agent.GetProperty("agentType").GetString());
    }

    [Fact]
    public async Task McpServer_WhenProviderIsInvalid_ReturnsProviderErrorWithoutPersistingMessage()
    {
        var databasePath = Path.Combine(_directory, "mcp-provider-error.db");
        var store = new SqliteMessageStore(databasePath);
        await store.InitializeAsync();
        await store.RegisterAgentAsync("sender", "test");
        await store.RegisterAgentAsync("recipient", "test");

        var result = await RunMcpAsync([
            ToolRequest(1, "send_message", new
            {
                sender_agent_id = "sender", recipient = "recipient", provider = "unknown",
                body = "blocked", thread_id = "provider"
            })], databasePath);

        var toolResult = result.Output[0].RootElement.GetProperty("result");
        Assert.True(toolResult.GetProperty("isError").GetBoolean());
        using var errorDocument = JsonDocument.Parse(
            toolResult.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("invalid_provider",
            errorDocument.RootElement.GetProperty("errorCode").GetString());
        Assert.Empty(await store.GetConversationHistoryAsync("provider"));
    }

    [Fact]
    public async Task McpServer_WhenMessageHasNoRecipient_ReturnsAiFriendlyJsonError()
    {
        var databasePath = Path.Combine(_directory, "mcp-no-recipient.db");
        var requests = new[]
        {
            ToolRequest(0, "register_project_inbox", new { project_id = "testproject", display_name = "Test Project" }),
            ToolRequest(1, "register_agent", new { agent_id = "sender", agent_type = "test", project_id = "testproject" }),
            ToolRequest(2, "send_message", new
            {
                sender_agent_id = "sender",
                provider = "codex",
                body = "integration message",
                thread_id = "integration"
            })
        };

        var result = await RunMcpAsync(requests, databasePath);

        Assert.Equal(0, result.ExitCode);
        var toolResult = result.Output[2].RootElement.GetProperty("result");
        Assert.True(toolResult.TryGetProperty("isError", out var isError), toolResult.GetRawText());
        Assert.True(isError.GetBoolean());
        using var errorDocument = JsonDocument.Parse(
            toolResult.GetProperty("content")[0].GetProperty("text").GetString()!);
        var data = errorDocument.RootElement;
        Assert.Equal("invalid_argument", data.GetProperty("errorCode").GetString());
        Assert.Equal("validation/argument", data.GetProperty("category").GetString());
        Assert.Contains("recipient", data.GetProperty("summary").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(data.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task McpServer_WhenToolsAreListed_DescribesErrorCategoryCatalog()
    {
        var result = await RunMcpAsync(
            [Request(1, "tools/list", new { })], Path.Combine(_directory, "mcp-tools.db"));

        Assert.Equal(0, result.ExitCode);
        var tools = result.Output[0].RootElement.GetProperty("result").GetProperty("tools");
        var sendMessage = tools.EnumerateArray().Single(tool =>
            tool.GetProperty("name").GetString() == "send_message");
        var description = sendMessage.GetProperty("description").GetString();
        Assert.Contains("| Category | Meaning | Recommended response |", description, StringComparison.Ordinal);
        Assert.Contains("`sqlite/table/write/reference_key`", description, StringComparison.Ordinal);
        Assert.Contains("`validation/argument`", description, StringComparison.Ordinal);
        Assert.Contains("`validation/provider`", description, StringComparison.Ordinal);
        Assert.Contains("`internal`", description, StringComparison.Ordinal);
        Assert.True(sendMessage.GetProperty("inputSchema").GetProperty("properties")
            .TryGetProperty("provider", out _));
        Assert.Contains(sendMessage.GetProperty("inputSchema").GetProperty("required").EnumerateArray(),
            item => item.GetString() == "provider");

        var names = tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Contains("get_hook_context", names);
        Assert.Contains("get_auth_status", names);
        Assert.Contains("rotate_auth_token", names);
        Assert.Contains("delete_agent_history", names);
        Assert.Contains("list_projects", names);
        Assert.Contains("register_project_inbox", names);
        var registerAgent = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "register_agent");
        Assert.Contains(registerAgent.GetProperty("inputSchema").GetProperty("required").EnumerateArray(),
            item => item.GetString() == "project_id");
        var deleteHistory = tools.EnumerateArray().Single(tool =>
            tool.GetProperty("name").GetString() == "delete_agent_history");
        Assert.True(deleteHistory.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        Assert.Contains(deleteHistory.GetProperty("inputSchema").GetProperty("required").EnumerateArray(),
            item => item.GetString() == "dry_run");
    }

    [Fact]
    public async Task McpServer_WhenInitializedAndPromptRequested_DescribesPurposeAndWorkflow()
    {
        var requests = new[]
        {
            Request(1, "initialize", new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { },
                clientInfo = new { name = "itoguruma-tests", version = "1.0" }
            }),
            Request(2, "prompts/list", new { }),
            Request(3, "prompts/get", new { name = "itoguruma_guide" })
        };

        var result = await RunMcpAsync(requests, Path.Combine(_directory, "mcp-prompts.db"));

        Assert.Equal(0, result.ExitCode);
        var instructions = result.Output[0].RootElement.GetProperty("result").GetProperty("instructions").GetString();
        Assert.Contains("message relay", instructions, StringComparison.Ordinal);
        Assert.Contains("ack_message", instructions, StringComparison.Ordinal);
        Assert.Contains("change requests", instructions, StringComparison.Ordinal);
        Assert.Contains("list_projects", instructions, StringComparison.Ordinal);
        Assert.Contains("^[a-z][a-z0-9_]*$", instructions, StringComparison.Ordinal);

        var prompts = result.Output[1].RootElement.GetProperty("result").GetProperty("prompts");
        var guide = prompts.EnumerateArray().Single(prompt =>
            prompt.GetProperty("name").GetString() == "itoguruma_guide");
        Assert.Contains("standard agent-to-agent messaging workflow", guide.GetProperty("description").GetString(),
            StringComparison.Ordinal);

        var messages = result.Output[2].RootElement.GetProperty("result").GetProperty("messages");
        var text = messages[0].GetProperty("content").GetProperty("text").GetString();
        Assert.Contains("register_agent", text, StringComparison.Ordinal);
        Assert.Contains("idempotency_key", text, StringComparison.Ordinal);
        Assert.Contains("message_type=change_request", text, StringComparison.Ordinal);
        Assert.Contains("list_projects", text, StringComparison.Ordinal);
        Assert.Contains("^[a-z][a-z0-9_]*$", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_WhenVersionIsRequested_ReturnsRunningProductVersion()
    {
        var result = await RunMcpAsync(
            [ToolRequest(1, "get_version", new { })], Path.Combine(_directory, "mcp-version.db"));

        Assert.Equal(0, result.ExitCode);
        var version = StructuredData(result.Output[0]);
        Assert.Equal("itoguruma", version.GetProperty("name").GetString());
        Assert.Equal(ProductInfo.Version, version.GetProperty("version").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+(?:\.\d+)?$", version.GetProperty("version").GetString());
    }

    [Fact]
    public async Task McpServer_WhenAuthenticationIsMissing_ReturnsUnauthorized()
    {
        await using var server = await StartMcpServerAsync(Path.Combine(_directory, "mcp-auth.db"));
        using var client = new HttpClient { BaseAddress = new Uri(server.ServerUrl) };
        using var content = new StringContent(ToolRequest(1, "get_version", new { }));

        using var response = await client.PostAsync("/mcp", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task McpServer_WhenOldTokenAndGenerationArePresented_LogsMismatchWithoutSecret()
    {
        await using var server = await StartMcpServerAsync(Path.Combine(_directory, "mcp-stale-token.db"));
        const string staleToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string staleGeneration = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        using var client = new HttpClient { BaseAddress = new Uri(server.ServerUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staleToken);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Itoguruma-Token-Generation", staleGeneration);
        using var content = new StringContent(ToolRequest(1, "get_version", new { }));

        using var response = await client.PostAsync("/mcp", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-Itoguruma-Correlation-ID", out var correlationValues));
        var correlationId = Assert.Single(correlationValues!);
        Assert.Matches("^[0-9a-f]{32}$", correlationId);
        var logPath = Directory.GetFiles(Path.Combine(_directory, "logs"), "itoguruma-server-*.log").Single();
        var log = await ReadSharedLogAsync(logPath);
        Assert.Contains("AuthResult", log, StringComparison.Ordinal);
        Assert.Contains(correlationId, log, StringComparison.Ordinal);
        Assert.Contains(server.GenerationId, log, StringComparison.Ordinal);
        Assert.Contains(staleGeneration, log, StringComparison.Ordinal);
        Assert.Contains("generationMatches=False", log, StringComparison.Ordinal);
        Assert.DoesNotContain(staleToken, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(staleToken))), log, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization", log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpServer_AuthStatus_ReturnsGenerationWithoutToken()
    {
        await using var server = await StartMcpServerAsync(Path.Combine(_directory, "mcp-auth-status.db"));
        using var client = new HttpClient { BaseAddress = new Uri(server.ServerUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.AuthenticationToken);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Itoguruma-Token-Generation", server.GenerationId);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("MCP-Protocol-Version", "2025-11-25");
        using var content = new StringContent(ToolRequest(1, "get_auth_status", new { }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = ParseMcpResponse(await response.Content.ReadAsStringAsync());
        Assert.Equal(server.GenerationId, StructuredData(document).GetProperty("generationId").GetString());
        Assert.DoesNotContain(server.AuthenticationToken, document.RootElement.GetRawText(), StringComparison.Ordinal);
        var log = await ReadSharedLogAsync(Directory.GetFiles(Path.Combine(_directory, "logs"), "itoguruma-server-*.log").Single());
        Assert.Contains("generationMatches=True", log, StringComparison.Ordinal);
        Assert.DoesNotContain(server.AuthenticationToken, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(server.AuthenticationToken))), log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpServer_WhenAuthInputsAreOverlong_RejectsWithoutLoggingInput()
    {
        await using var server = await StartMcpServerAsync(Path.Combine(_directory, "mcp-overlong-auth.db"));
        var overlongGeneration = new string('a', 33);
        using var client = new HttpClient { BaseAddress = new Uri(server.ServerUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.AuthenticationToken);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Itoguruma-Token-Generation", overlongGeneration);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("MCP-Protocol-Version", "2025-11-25");
        using var content = new StringContent(ToolRequest(1, "get_version", new { }), Encoding.UTF8, "application/json");

        using var allowedResponse = await client.PostAsync("/mcp", content);
        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);

        var overlongToken = new string('A', 257);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", overlongToken);
        client.DefaultRequestHeaders.Remove("X-Itoguruma-Token-Generation");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Itoguruma-Token-Generation", server.GenerationId);
        using var invalidTokenContent = new StringContent(ToolRequest(2, "get_version", new { }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/mcp", invalidTokenContent);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var logPath = Directory.GetFiles(Path.Combine(_directory, "logs"), "itoguruma-server-*.log").Single();
        var log = await ReadSharedLogAsync(logPath);
        Assert.Contains("authReason=overlong", log, StringComparison.Ordinal);
        Assert.Contains("generationReason=overlong", log, StringComparison.Ordinal);
        Assert.Contains("authorized=True", log, StringComparison.Ordinal);
        Assert.DoesNotContain(overlongToken, log, StringComparison.Ordinal);
        Assert.DoesNotContain(overlongGeneration, log, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(overlongToken))), log, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Authorization", log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpServer_WhenStarted_WritesLogToConfiguredDirectory()
    {
        var databasePath = Path.Combine(_directory, "mcp-log.db");
        await using var server = await StartMcpServerAsync(databasePath);

        var logFiles = Directory.GetFiles(
            Path.Combine(_directory, "logs"), "itoguruma-server-*.log", SearchOption.TopDirectoryOnly);

        Assert.Single(logFiles);
        Assert.NotEqual(0, new FileInfo(logFiles[0]).Length);
    }

    [Fact]
    public async Task McpServer_WhenOriginIsNotLoopback_ReturnsForbidden()
    {
        await using var server = await StartMcpServerAsync(Path.Combine(_directory, "mcp-origin.db"));
        using var client = new HttpClient { BaseAddress = new Uri(server.ServerUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.AuthenticationToken);
        client.DefaultRequestHeaders.Add("Origin", "https://example.com");
        using var content = new StringContent(ToolRequest(1, "get_version", new { }));

        using var response = await client.PostAsync("/mcp", content);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AgentHook_WhenPromptAndStopEventsOccur_UsesExpectedOutputAndExitCode()
    {
        var databasePath = Path.Combine(_directory, "hook.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        await service.RegisterAgentAsync("sender", "test");
        await service.RegisterAgentAsync("recipient", "test");
        await service.SendMessageAsync(new("sender", ["recipient"], "prompt message", "hook", "codex"));
        await using var server = await StartMcpServerAsync(databasePath);

        var prompt = await RunAsync("itoguruma",
            ["hook", "--agent", "recipient", "--consumer-agent", "worker-a"], databasePath,
            "{\"hook_event_name\":\"UserPromptSubmit\"}", server);

        Assert.Equal(0, prompt.ExitCode);
        Assert.Contains("prompt message", prompt.StandardOutput, StringComparison.Ordinal);
        await service.SendMessageAsync(new("sender", ["recipient"], "stop message", "hook", "codex"));

        var stop = await RunAsync("itoguruma",
            ["hook", "--agent", "recipient", "--consumer-agent", "worker-a", "--lease-seconds", "-1"],
            databasePath, "{\"hook_event_name\":\"Stop\"}", server);

        Assert.Equal(2, stop.ExitCode);
        Assert.Contains("stop message", stop.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentHook_WhenProjectInboxIsSelected_LeasesMessagesOfWorkspaceRepository()
    {
        var databasePath = Path.Combine(_directory, "project-hook.db");
        var store = new SqliteMessageStore(databasePath);
        var service = new MessagingService(store);
        await service.InitializeAsync();
        await service.RegisterAgentAsync("sender", "test");
        await store.RegisterProjectInboxAsync("HookProj", "Hook Proj");
        await service.SendMessageAsync(new("sender", ["hookproj"], "project message", "hook-project", "codex"));
        var repository = Directory.CreateDirectory(Path.Combine(_directory, "HookProj"));
        Directory.CreateDirectory(Path.Combine(repository.FullName, ".git"));
        var workingDirectory = Directory.CreateDirectory(Path.Combine(repository.FullName, "src", "nested")).FullName;
        await using var server = await StartMcpServerAsync(databasePath);

        var prompt = await RunAsync("itoguruma",
            ["hook", "--project-inbox", "--consumer-agent", "claude-code"], databasePath,
            JsonSerializer.Serialize(new { hook_event_name = "UserPromptSubmit", cwd = workingDirectory }), server);

        Assert.Equal(0, prompt.ExitCode);
        Assert.Contains("project message", prompt.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("agent_id: hookproj", prompt.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("consumer_agent_id: claude-code", prompt.StandardOutput, StringComparison.Ordinal);
        var output = prompt.StandardOutput;
        using var messages = JsonDocument.Parse(output[output.IndexOf('[')..]);
        var leased = Assert.Single(messages.RootElement.EnumerateArray());
        Assert.True(await service.AckMessageAsync("hookproj", "claude-code",
            leased.GetProperty("messageId").GetString()!, leased.GetProperty("leaseId").GetString()!));
    }

    [Fact]
    public async Task AgentHook_WhenProjectRootIsNotGitRepository_LeasesMessagesOfThatProject()
    {
        // 共有CR領域（CRs）はGitリポジトリではないため、作業ディレクトリ自身の名前で受信箱を選びます。
        var databasePath = Path.Combine(_directory, "project-hook-plain.db");
        var store = new SqliteMessageStore(databasePath);
        var service = new MessagingService(store);
        await service.InitializeAsync();
        await service.RegisterAgentAsync("sender", "test");
        await store.RegisterProjectInboxAsync("crs", "CRs");
        await service.SendMessageAsync(new("sender", ["crs"], "shared CR message", "hook-plain-project", "codex"));
        var projectRoot = Directory.CreateDirectory(Path.Combine(_directory, "plain-projects", "CRs")).FullName;
        File.WriteAllText(Path.Combine(projectRoot, "AGENTS.md"), "# CR rules");
        await using var server = await StartMcpServerAsync(databasePath);

        var prompt = await RunAsync("itoguruma",
            ["hook", "--project-inbox", "--consumer-agent", "codex"], databasePath,
            JsonSerializer.Serialize(new { hook_event_name = "UserPromptSubmit", cwd = projectRoot }), server);

        Assert.Equal(0, prompt.ExitCode);
        Assert.Contains("shared CR message", prompt.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("agent_id: crs", prompt.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentHook_WhenWorkspaceHasNoRegisteredProject_PrintsNothing()
    {
        var databasePath = Path.Combine(_directory, "project-hook-none.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        var repository = Directory.CreateDirectory(Path.Combine(_directory, "UnregisteredProj"));
        Directory.CreateDirectory(Path.Combine(repository.FullName, ".git"));
        await using var server = await StartMcpServerAsync(databasePath);

        var result = await RunAsync("itoguruma",
            ["hook", "--project-inbox", "--consumer-agent", "claude-code"], databasePath,
            JsonSerializer.Serialize(new { hook_event_name = "UserPromptSubmit", cwd = repository.FullName }), server);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput.Trim());
    }

    [Fact]
    public async Task AgentHook_WhenAgentAndProjectInboxAreBothSpecified_Fails()
    {
        var databasePath = Path.Combine(_directory, "project-hook-conflict.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        await using var server = await StartMcpServerAsync(databasePath);

        var result = await RunAsync("itoguruma",
            ["hook", "--project-inbox", "--agent", "recipient", "--consumer-agent", "claude-code"], databasePath,
            "{\"hook_event_name\":\"UserPromptSubmit\"}", server);

        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public async Task AgentCli_WhenProcessesSendConcurrently_PersistsEveryMessage()
    {
        const int messageCount = 12;
        var databasePath = Path.Combine(_directory, "process-stress.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        await service.RegisterAgentAsync("sender", "test");
        await service.RegisterAgentAsync("recipient", "test");
        await using var server = await StartMcpServerAsync(databasePath);
        var sends = await Task.WhenAll(Enumerable.Range(0, messageCount).Select(index =>
            RunAsync("itoguruma",
            [
                "send", "--from", "sender", "--to", "recipient", "--thread", "process-stress",
                "--provider", "codex", "--body", $"message-{index}",
                "--idempotency-key", $"process-{index}"
            ], databasePath, string.Empty, server)));

        Assert.All(sends, result => Assert.Equal(0, result.ExitCode));
        var messageIds = sends.Select(result =>
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            return document.RootElement.GetProperty("messageId").GetString();
        });
        Assert.Equal(messageCount, messageIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(messageCount, (await service.GetMessagesAsync("recipient", limit: messageCount)).Count);
    }

    [Fact]
    public async Task AgentCli_WhenMultipleRecipientsAndHistoryAreRequested_MatchesMcpCapabilities()
    {
        var databasePath = Path.Combine(_directory, "cli-symmetry.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        await service.RegisterAgentAsync("sender", "test");
        await service.RegisterAgentAsync("recipienta", "test");
        await service.RegisterAgentAsync("recipientb", "test");
        await using var server = await StartMcpServerAsync(databasePath);

        var send = await RunAsync("itoguruma",
        [
            "send", "--from", "sender", "--to", "recipienta", "--to", "recipientb",
            "--provider", "codex", "--thread", "symmetry", "--body", "shared message"
        ], databasePath, string.Empty, server);
        var history = await RunAsync("itoguruma",
            ["history", "--thread", "symmetry"], databasePath, string.Empty, server);

        Assert.Equal(0, send.ExitCode);
        Assert.Equal(0, history.ExitCode);
        Assert.Single(await service.GetMessagesAsync("recipienta"));
        Assert.Single(await service.GetMessagesAsync("recipientb"));
        using var document = JsonDocument.Parse(history.StandardOutput);
        var message = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal("shared message", message.GetProperty("body").GetString());
        Assert.Equal("codex", message.GetProperty("provider").GetString());
    }

    [Fact]
    public async Task AgentCli_WhenProjectIdIsInvalid_ReturnsRegisteredProjectCandidates()
    {
        var databasePath = Path.Combine(_directory, "cli-invalid-project.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        await service.RegisterAgentAsync("sender", "test");
        await service.AddProjectAsync(new("moyai", "Moyai", "project-inbox-moyai"));
        await using var server = await StartMcpServerAsync(databasePath);

        var result = await RunAsync("itoguruma",
        [
            "send", "--from", "sender", "--to", "moyai-codex-root",
            "--provider", "codex", "--thread", "invalid-project", "--body", "blocked"
        ], databasePath, string.Empty, server);

        Assert.Equal(2, result.ExitCode);
        var errorPropertyIndex = result.StandardError.IndexOf("\"error_code\"", StringComparison.Ordinal);
        var jsonStart = errorPropertyIndex < 0 ? -1 : result.StandardError.LastIndexOf('{', errorPropertyIndex);
        Assert.True(jsonStart >= 0, result.StandardError);
        using var document = JsonDocument.Parse(result.StandardError[jsonStart..]);
        Assert.Equal(ProjectErrorCodes.InvalidProjectId,
            document.RootElement.GetProperty("error_code").GetString());
        var candidate = Assert.Single(document.RootElement.GetProperty("candidates").EnumerateArray());
        Assert.Equal("moyai", candidate.GetProperty("projectId").GetString());
    }

    [Fact]
    public async Task AgentCli_WhenAgentHistoryDryRunIsRequested_ReturnsPreviewWithoutConfirmation()
    {
        var databasePath = Path.Combine(_directory, "cli-agent-history.db");
        var service = new MessagingService(new SqliteMessageStore(databasePath));
        await service.InitializeAsync();
        await service.RegisterAgentAsync("target", "test");
        await service.RegisterAgentAsync("other", "test");
        await service.SendMessageAsync(new("target", ["other"], "keep", "cli-delete", "codex"));
        await using var server = await StartMcpServerAsync(databasePath);

        var result = await RunAsync("itoguruma",
            ["delete-agent-history", "--agent", "target", "--dry-run"], databasePath, string.Empty, server);

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.StandardOutput);
        Assert.True(document.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, document.RootElement.GetProperty("messageCount").GetInt32());
        Assert.Single(await service.GetConversationHistoryAsync("cli-delete"));
    }

    [Fact]
    public async Task AgentCli_WhenProviderIsMissing_RejectsSend()
    {
        var databasePath = Path.Combine(_directory, "cli-provider-missing.db");
        await using var server = await StartMcpServerAsync(databasePath);
        var result = await RunAsync("itoguruma",
            ["send", "--from", "sender", "--to", "recipient", "--thread", "missing", "--body", "blocked"],
            databasePath, string.Empty, server);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--provider", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentCli_WhenServerIsUnavailable_HandlesExceptionAtApplicationBoundary()
    {
        var result = await RunAsync("itoguruma", ["agents"], Path.Combine(_directory, "unavailable.db"),
            string.Empty, serverUrlOverride: "http://127.0.0.1:1/mcp");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("CommandFailure", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Itoguruma could not complete the command", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception.", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UserPromptSubmit")]
    [InlineData("Stop")]
    public async Task AgentHook_WhenServerIsUnavailable_DoesNotBlockTheClient(string eventName)
    {
        var repository = Directory.CreateDirectory(Path.Combine(_directory, "HookUnavailable" + eventName));
        Directory.CreateDirectory(Path.Combine(repository.FullName, ".git"));

        var result = await RunAsync("itoguruma",
            ["hook", "--project-inbox", "--consumer-agent", "claude-code"],
            Path.Combine(_directory, "hook-unavailable.db"),
            JsonSerializer.Serialize(new { hook_event_name = eventName, cwd = repository.FullName }),
            serverUrlOverride: "http://127.0.0.1:1/mcp");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput.Trim());
        Assert.Contains("HookServerUnavailable", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandFailure", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentCli_WhenVersionIsRequested_ReturnsRunningProductVersion()
    {
        var result = await RunAsync("itoguruma", ["version"], Path.Combine(_directory, "version.db"), string.Empty);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"itoguruma {ProductInfo.Version}", result.StandardOutput.Trim());
        Assert.False(File.Exists(Path.Combine(_directory, "version.db")));
    }

    [Fact]
    public async Task AgentCli_WhenHelpIsRequested_ListsClientConfigurationCommands()
    {
        var result = await RunAsync("itoguruma", ["--help"], Path.Combine(_directory, "help.db"), string.Empty);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("configure|unconfigure codex|claude", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpProxy_WhenStdioRequestIsReceived_ForwardsAuthenticatedStreamableHttpResponse()
    {
        var port = GetAvailablePort();
        var endpoint = $"http://127.0.0.1:{port}/mcp/";
        var token = Guid.NewGuid().ToString("N");
        var credentialTarget = $"Itoguruma/Tests/{Guid.NewGuid():N}";
        var credentialStore = new WindowsCredentialTokenStore(credentialTarget);
        var generationId = Guid.NewGuid().ToString("N");
        credentialStore.Save(new StoredAuthenticationToken(token, generationId));
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        listener.Start();
        var responseTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            Assert.Equal($"Bearer {token}", context.Request.Headers["Authorization"]);
            Assert.Equal(generationId, context.Request.Headers["X-Itoguruma-Token-Generation"]);
            context.Response.ContentType = "text/event-stream";
            await using var writer = new StreamWriter(context.Response.OutputStream);
            await writer.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n\n");
            await writer.FlushAsync();
            context.Response.Close();
        });
        try
        {
            var result = await RunAsync("Itoguruma.McpProxy",
                ["--url", endpoint, "--credential-target", credentialTarget],
                Path.Combine(_directory, "unused.db"), "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n");
            await responseTask;
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("\"result\":{}", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains(generationId, result.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain(token, result.StandardOutput + result.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            credentialStore.Delete();
        }
    }

    [Fact]
    public async Task McpProxy_WhenSseResponseRemainsOpen_ProcessesNextRequest()
    {
        var port = GetAvailablePort();
        var endpoint = $"http://127.0.0.1:{port}/mcp/";
        var token = Guid.NewGuid().ToString("N");
        var credentialTarget = $"Itoguruma/Tests/{Guid.NewGuid():N}";
        var credentialStore = new WindowsCredentialTokenStore(credentialTarget);
        credentialStore.Save(new StoredAuthenticationToken(token, Guid.NewGuid().ToString("N")));
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        listener.Start();
        var responseTask = Task.Run(async () =>
        {
            var first = await listener.GetContextAsync();
            first.Response.ContentType = "text/event-stream";
            first.Response.SendChunked = true;
            await using var firstWriter = new StreamWriter(first.Response.OutputStream);
            await firstWriter.WriteAsync("data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\n\n");
            await firstWriter.FlushAsync();

            var second = await listener.GetContextAsync();
            second.Response.ContentType = "application/json";
            await using var secondWriter = new StreamWriter(second.Response.OutputStream);
            await secondWriter.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{}}");
            await secondWriter.FlushAsync();
            second.Response.Close();
            first.Response.Close();
        });
        try
        {
            var input = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\"}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\"}\n";
            var result = await RunAsync("Itoguruma.McpProxy",
                ["--url", endpoint, "--credential-target", credentialTarget],
                Path.Combine(_directory, "unused.db"), input);
            await responseTask;
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("\"id\":1", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("\"id\":2", result.StandardOutput, StringComparison.Ordinal);
        }
        finally
        {
            credentialStore.Delete();
        }
    }

    [Fact]
    public async Task McpProxy_WhenServerReturnsError_ReportsErrorAndContinuesProcessing()
    {
        var port = GetAvailablePort();
        var endpoint = $"http://127.0.0.1:{port}/mcp/";
        var token = Guid.NewGuid().ToString("N");
        var credentialTarget = $"Itoguruma/Tests/{Guid.NewGuid():N}";
        var credentialStore = new WindowsCredentialTokenStore(credentialTarget);
        credentialStore.Save(new StoredAuthenticationToken(token, Guid.NewGuid().ToString("N")));
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        listener.Start();
        var responseTask = Task.Run(async () =>
        {
            var failed = await listener.GetContextAsync();
            failed.Response.StatusCode = 500;
            failed.Response.Close();
            var succeeded = await listener.GetContextAsync();
            succeeded.Response.ContentType = "application/json";
            await using var writer = new StreamWriter(succeeded.Response.OutputStream);
            await writer.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{}}");
            await writer.FlushAsync();
            succeeded.Response.Close();
        });
        try
        {
            var input = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\"}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n";
            var result = await RunAsync("Itoguruma.McpProxy",
                ["--url", endpoint, "--credential-target", credentialTarget],
                Path.Combine(_directory, "unused.db"), input);
            await responseTask;
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("\"id\":1", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("HTTP 500", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("\"id\":2", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("\"result\":{}", result.StandardOutput, StringComparison.Ordinal);
        }
        finally
        {
            credentialStore.Delete();
        }
    }

    [Fact]
    public async Task McpProxy_WhenRequestSpansLines_ForwardsOneCompleteJsonRequest()
    {
        var port = GetAvailablePort();
        var endpoint = $"http://127.0.0.1:{port}/mcp/";
        var token = Guid.NewGuid().ToString("N");
        var credentialTarget = $"Itoguruma/Tests/{Guid.NewGuid():N}";
        var credentialStore = new WindowsCredentialTokenStore(credentialTarget);
        credentialStore.Save(new StoredAuthenticationToken(token, Guid.NewGuid().ToString("N")));
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        listener.Start();
        var responseTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            using var reader = new StreamReader(context.Request.InputStream);
            var request = await reader.ReadToEndAsync();
            using var document = JsonDocument.Parse(request);
            Assert.Equal("tools/call", document.RootElement.GetProperty("method").GetString());
            Assert.Equal("first\nsecond", document.RootElement.GetProperty("params").GetProperty("body").GetString());
            context.Response.ContentType = "application/json";
            await using var writer = new StreamWriter(context.Response.OutputStream);
            await writer.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{}}");
            await writer.FlushAsync();
            context.Response.Close();
        });
        try
        {
            var input = "{\n  \"jsonrpc\": \"2.0\",\n  \"id\": 3,\n  \"method\": \"tools/call\",\n" +
                "  \"params\": { \"body\": \"first\\nsecond\" }\n}\n";
            var result = await RunAsync("Itoguruma.McpProxy",
                ["--url", endpoint, "--credential-target", credentialTarget],
                Path.Combine(_directory, "unused.db"), input);
            await responseTask;
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("\"id\":3", result.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("\"result\":{}", result.StandardOutput, StringComparison.Ordinal);
        }
        finally
        {
            credentialStore.Delete();
        }
    }

    [Fact]
    public async Task McpProxy_WhenRequestContainsJapanese_ForwardsUtf8Body()
    {
        var port = GetAvailablePort();
        var endpoint = $"http://127.0.0.1:{port}/mcp/";
        var token = Guid.NewGuid().ToString("N");
        var credentialTarget = $"Itoguruma/Tests/{Guid.NewGuid():N}";
        var credentialStore = new WindowsCredentialTokenStore(credentialTarget);
        credentialStore.Save(new StoredAuthenticationToken(token, Guid.NewGuid().ToString("N")));
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        listener.Start();
        var responseTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            using var document = JsonDocument.Parse(await reader.ReadToEndAsync());
            Assert.Equal("再起動後のテスト送信です。", document.RootElement
                .GetProperty("params").GetProperty("arguments").GetProperty("body").GetString());
            context.Response.ContentType = "application/json";
            await using var writer = new StreamWriter(context.Response.OutputStream, Encoding.UTF8);
            await writer.WriteAsync("{\"jsonrpc\":\"2.0\",\"id\":4,\"result\":{}}");
            await writer.FlushAsync();
            context.Response.Close();
        });
        try
        {
            var input = "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\"," +
                "\"params\":{\"name\":\"send_message\",\"arguments\":{\"body\":\"再起動後のテスト送信です。\"}}}\n";
            var result = await RunAsync("Itoguruma.McpProxy",
                ["--url", endpoint, "--credential-target", credentialTarget],
                Path.Combine(_directory, "unused.db"), input);
            await responseTask;
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("\"id\":4", result.StandardOutput, StringComparison.Ordinal);
        }
        finally
        {
            credentialStore.Delete();
        }
    }

    [Fact]
    public void Installer_WhenConfiguringClients_UsesCredentialProxyAndFallbackPaths()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));

        Assert.Contains("$packageProxyRelativePath", installer, StringComparison.Ordinal);
        Assert.Contains("configure codex --url $mcpUrl --proxy-path $proxyPath", installer, StringComparison.Ordinal);
        Assert.Contains("configure claude --url $mcpUrl --proxy-path $proxyPath", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("--bearer-token-env-var", installer, StringComparison.Ordinal);
        Assert.Contains("npm\\claude.cmd", installer, StringComparison.Ordinal);
        Assert.Contains(".local\\bin\\claude.exe", installer, StringComparison.Ordinal);
        Assert.Contains("OpenAI\\Codex\\bin", installer, StringComparison.Ordinal);

        foreach (var document in new[] { "MCP_SETUP.md", "MCP_SETUP.ja.md" })
        {
            var content = File.ReadAllText(Path.Combine(repositoryRoot, document));
            Assert.Contains("mcp-proxy", content, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Installer_WhenUpgrading_MergesExistingSettingsInsteadOfOverwritingThem()
    {
        var installer = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "Install-Itoguruma.ps1"));

        Assert.DoesNotContain("-Destination (Join-Path $configRoot \"appsettings.json\")", installer, StringComparison.Ordinal);
        var readIndex = installer.IndexOf("$existingSettings = Read-ExistingSettings", StringComparison.Ordinal);
        var mergeIndex = installer.IndexOf("Merge-Settings $settings $existingSettings", StringComparison.Ordinal);
        var writeIndex = installer.IndexOf("[System.IO.File]::WriteAllText($settingsPath", StringComparison.Ordinal);
        Assert.True(readIndex >= 0 && mergeIndex > readIndex && writeIndex > mergeIndex,
            "The installer must read the existing settings, merge them, and only then write appsettings.json.");
        Assert.Contains("Where-Object { $_.Name -ine \"appsettings.json\" }", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void Installer_WhenTokenIsAlreadyConfigured_DoesNotRotateIt()
    {
        var installer = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "Install-Itoguruma.ps1"));
        var statusIndex = installer.IndexOf("$authStatus = @(& $cliPath auth status)", StringComparison.Ordinal);
        var guardIndex = installer.IndexOf(
            "if (!($authStatus | Where-Object { $_ -like \"Generation ID:*\" })) {", StringComparison.Ordinal);
        var rotateIndex = installer.IndexOf("\"ROTATE\" | & $cliPath auth rotate", StringComparison.Ordinal);

        Assert.True(statusIndex >= 0, "The installer must read the current authentication status.");
        Assert.True(guardIndex > statusIndex, "Rotation must be guarded by the configured-token check.");
        Assert.True(rotateIndex > guardIndex, "The installer must rotate only inside the configured-token guard.");
        Assert.Equal(rotateIndex, installer.LastIndexOf("auth rotate", StringComparison.Ordinal) - "\"ROTATE\" | & $cliPath ".Length);
    }

    [Fact]
    public void Installer_WhenConfiguringHooks_UsesCliAndClientSpecificEvents()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));
        var claudeExample = File.ReadAllText(Path.Combine(repositoryRoot, ".claude", "settings.example.json"));
        var codexExample = File.ReadAllText(Path.Combine(repositoryRoot, ".codex", "hooks.example.json"));
        using var claudeJson = JsonDocument.Parse(claudeExample);
        using var codexJson = JsonDocument.Parse(codexExample);

        Assert.Contains("configure codex", installer, StringComparison.Ordinal);
        Assert.Contains("configure claude", installer, StringComparison.Ordinal);

        var claudeHooks = claudeJson.RootElement.GetProperty("hooks");
        Assert.True(claudeHooks.TryGetProperty("UserPromptSubmit", out _));
        Assert.False(claudeHooks.TryGetProperty("SessionStart", out _));
        Assert.False(claudeHooks.TryGetProperty("Stop", out _));
        var codexHooks = codexJson.RootElement.GetProperty("hooks");
        Assert.True(codexHooks.TryGetProperty("SessionStart", out _));
        Assert.True(codexHooks.TryGetProperty("UserPromptSubmit", out _));
        Assert.True(codexHooks.TryGetProperty("Stop", out _));
    }

    [Fact]
    public void Uninstaller_WhenRemovingProduct_UsesCliToRemoveClientSettings()
    {
        var uninstaller = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "scripts", "Uninstall-Itoguruma.ps1"));
        Assert.Contains("unconfigure $client", uninstaller, StringComparison.Ordinal);
        Assert.Contains("@(\"codex\", \"claude\")", uninstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void Installer_WhenStoppingExistingServer_WaitsForCompleteProcessExit()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));

        Assert.Contains("[int]$ServerStopTimeoutSeconds = 30", installer, StringComparison.Ordinal);
        Assert.Contains("$installedServers.Count -eq 0", installer, StringComparison.Ordinal);
        Assert.Contains("did not stop within $ServerStopTimeoutSeconds seconds", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("Wait-Process -Timeout 10 -ErrorAction SilentlyContinue", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void Installer_WhenStartingServer_UsesCurrentConfiguredEnvironment()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));

        // The scheduled task starts the server in the normal sign-in context; a direct start is only the fallback.
        var taskStart = installer.IndexOf("Start-ScheduledTask -TaskName $taskName", StringComparison.Ordinal);
        var fallbackStart = installer.IndexOf("$serverProcess = Start-Process", StringComparison.Ordinal);
        Assert.True(taskStart >= 0 && taskStart < fallbackStart);
        Assert.Contains("$serverReady = Wait-ServerHealth -Attempts 240", installer, StringComparison.Ordinal);
        // The default task priority 7 runs the server below normal priority and delays its first response.
        Assert.Contains("New-ScheduledTaskSettingsSet `\n        -Priority 4 `",
            installer.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue\n        Get-Process -Name \"Itoguruma.Server\"",
            installer.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("-FilePath $serverPath", installer, StringComparison.Ordinal);
        Assert.Contains("if ($serverProcess.HasExited)", installer, StringComparison.Ordinal);
        Assert.Contains("$viewerPath = Join-Path $destinationRoot", installer, StringComparison.Ordinal);
        Assert.Contains("-FilePath $viewerPath", installer, StringComparison.Ordinal);
        Assert.Contains("-ArgumentList \"--tray\"", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerAndUninstaller_StopRunningViewerBeforeTouchingBinaries()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));
        var uninstaller = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Uninstall-Itoguruma.ps1"));

        const string viewerQuery = "Get-Process -Name \"itoguruma-viewer\"";
        var installerStop = installer.IndexOf(viewerQuery, StringComparison.Ordinal);
        var installerCopy = installer.IndexOf("Copy-Item -Path (Join-Path $extractRoot \"*\")", StringComparison.Ordinal);
        var installerRestart = installer.IndexOf("-FilePath $viewerPath", StringComparison.Ordinal);
        Assert.True(installerStop >= 0 && installerStop < installerCopy && installerCopy < installerRestart);
        Assert.Contains("Where-Object { $viewerPaths -contains $_.Path }", installer, StringComparison.Ordinal);
        Assert.Contains("Itoguruma Viewer process did not stop within", installer, StringComparison.Ordinal);

        var uninstallerStop = uninstaller.IndexOf(viewerQuery, StringComparison.Ordinal);
        var uninstallerRemove = uninstaller.IndexOf("Remove-Item -LiteralPath $managedPath", StringComparison.Ordinal);
        Assert.True(uninstallerStop >= 0 && uninstallerStop < uninstallerRemove);
        Assert.Contains("Where-Object { $_.Path -ieq $viewerPath }", uninstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void Installer_SupportsConfigurableAndRecordedInstallDirectory()
    {
        var repositoryRoot = FindRepositoryRoot();
        var package = File.ReadAllText(Path.Combine(repositoryRoot, "installer", "Package.wxs"));
        var installCommand = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma-Msi.cmd"));
        var uninstallCommand = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Uninstall-Itoguruma-Msi.cmd"));
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));

        // The MSI reads the recorded root, defaults to C:\Itoguruma, and records the chosen root.
        Assert.Contains("<Property Id=\"ITOGURUMA_INSTALL_DIR\" Secure=\"yes\" />", package, StringComparison.Ordinal);
        Assert.Contains("Name=\"InstallDirectory\" Type=\"raw\"", package, StringComparison.Ordinal);
        Assert.Contains("Value=\"C:\\Itoguruma\"", package, StringComparison.Ordinal);
        Assert.Contains("Name=\"InstallDirectory\"\n                           Type=\"string\" Value=\"[ITOGURUMA_INSTALL_DIR]\"",
            package.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        // The upgrade backup copies from the previous root, never from a hard-coded drive.
        Assert.Contains("cp &apos;[ITOGURUMA_PREVIOUS_INSTALL_DIR]&apos; $b", package, StringComparison.Ordinal);
        Assert.DoesNotContain("cp C:\\Itoguruma $b", package, StringComparison.Ordinal);
        Assert.Contains("&quot;[ITOGURUMA_INSTALL_DIR]&quot; &quot;[ITOGURUMA_PREVIOUS_INSTALL_DIR]&quot;", package, StringComparison.Ordinal);
        Assert.Contains("Uninstall-Itoguruma.ps1&quot; &quot;[ITOGURUMA_PREVIOUS_INSTALL_DIR]&quot;", package, StringComparison.Ordinal);

        Assert.Contains("-InstallDirectory \"%INSTALL_DIRECTORY%\" -PreviousInstallDirectory \"%PREVIOUS_INSTALL_DIRECTORY%\"",
            installCommand, StringComparison.Ordinal);
        Assert.Contains("-InstallDirectory \"%INSTALL_DIRECTORY%\"", uninstallCommand, StringComparison.Ordinal);

        // Relocation migrates user data, re-points the database, drops old PATH entries, and removes old binaries.
        Assert.Contains("[string]$PreviousInstallDirectory = \"\"", installer, StringComparison.Ordinal);
        Assert.Contains("elseif ($isRelocation)", installer, StringComparison.Ordinal);
        Assert.Contains("$settings.Itoguruma.DatabasePath = $destinationRoot +", installer, StringComparison.Ordinal);
        Assert.Contains("StartsWith($previousBinRoot", installer, StringComparison.Ordinal);
        Assert.Contains("Join-Path $previousRoot \"bin\\server\\Itoguruma.Server.exe\"", installer, StringComparison.Ordinal);
        Assert.Contains("Set-ItemProperty -Path $runKey -Name \"ItogurumaViewer\" -Value $viewerStartupCommand", installer, StringComparison.Ordinal);
        var healthCheck = installer.IndexOf("if (!$serverReady -or $null -eq $serverProcess)", StringComparison.Ordinal);
        var oldBinaryCleanup = installer.IndexOf("$previousItem = Join-Path $previousRoot $item.Name", StringComparison.Ordinal);
        Assert.True(healthCheck >= 0 && healthCheck < oldBinaryCleanup);
    }

    [Fact]
    public void Uninstaller_PreservesUserDataAndSkipsUpgradeRemoval()
    {
        var repositoryRoot = FindRepositoryRoot();
        var uninstaller = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Uninstall-Itoguruma.ps1"));
        var package = File.ReadAllText(Path.Combine(repositoryRoot, "installer", "Package.wxs"));
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));

        Assert.Contains("$managedPaths", uninstaller, StringComparison.Ordinal);
        Assert.Contains("Get-ScheduledTask -TaskName \"ItogurumaViewer\"", uninstaller, StringComparison.Ordinal);
        Assert.Contains("-Name \"ItogurumaViewer\" -ErrorAction SilentlyContinue", uninstaller, StringComparison.Ordinal);
        Assert.Contains("User data is intentionally retained", uninstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove-Item -LiteralPath $destinationRoot -Recurse", uninstaller, StringComparison.Ordinal);
        Assert.Contains("NOT UPGRADINGPRODUCTCODE", package, StringComparison.Ordinal);
        Assert.Contains("BackupUserData", package, StringComparison.Ordinal);
        Assert.Contains("Id=\"WixQuietExecCmdLine\"", package, StringComparison.Ordinal);
        Assert.Contains("Before=\"RemoveExistingProducts\"", package, StringComparison.Ordinal);
        Assert.Contains("Itoguruma Upgrade Backup", installer, StringComparison.Ordinal);
        Assert.Contains("foreach ($name in @(\"data\", \"config\", \"logs\"))", installer, StringComparison.Ordinal);
        Assert.Contains("auth rotate", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("$b\\auth", package, StringComparison.Ordinal);
        Assert.DoesNotContain("SetEnvironmentVariable($name, $null", uninstaller, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_WhenDatabaseIsAlreadyInUse_SecondProcessExits()
    {
        var databasePath = Path.Combine(_directory, "single-instance.db");
        await using var first = await StartMcpServerAsync(databasePath);
        var secondStartInfo = CreateMcpServerStartInfo(databasePath, first.ServerUrl, first.CredentialTarget);
        using var second = Process.Start(secondStartInfo) ?? throw new InvalidOperationException("Process did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await second.WaitForExitAsync(timeout.Token);

        Assert.Equal(1, second.ExitCode);
    }

    [Fact]
    public async Task McpServer_WhenLogDirectoryCannotBeCreated_HandlesExceptionAtApplicationBoundary()
    {
        var invalidLogDirectory = Path.Combine(_directory, "log-file");
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(invalidLogDirectory, "not a directory");
        var startInfo = CreateMcpServerStartInfo(
            Path.Combine(_directory, "startup-failure.db"),
            $"http://127.0.0.1:{GetAvailablePort()}",
            Guid.NewGuid().ToString("N"));
        var logOptionIndex = startInfo.ArgumentList.IndexOf("--log-dir");
        startInfo.ArgumentList[logOptionIndex + 1] = invalidLogDirectory;
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process did not start.");
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await process.WaitForExitAsync(timeout.Token);
        var error = await standardError;

        Assert.Equal(1, process.ExitCode);
        Assert.Contains("[FatalStartup]", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_WhenAuthenticationTokenIsMissing_RecordsFailureInLogDirectory()
    {
        var logDirectory = Path.Combine(_directory, "startup-failure-logs");
        var startInfo = CreateMcpServerStartInfo(
            Path.Combine(_directory, "missing-token.db"),
            $"http://127.0.0.1:{GetAvailablePort()}",
            $"Itoguruma.Tests/{Guid.NewGuid():N}");
        var logOptionIndex = startInfo.ArgumentList.IndexOf("--log-dir");
        startInfo.ArgumentList[logOptionIndex + 1] = logDirectory;
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(1, process.ExitCode);
        var fatalLog = Assert.Single(Directory.GetFiles(logDirectory, "itoguruma-server-fatal-*.log"));
        var content = await File.ReadAllTextAsync(fatalLog);
        Assert.Contains("[FatalStartup]", content, StringComparison.Ordinal);
        Assert.Contains("Itoguruma:AuthenticationToken is required.", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_WhenTemporaryFolderIsMissing_StartsWithFallbackAndLogsIt()
    {
        var missing = Path.Combine(_directory, "missing-temp");
        await using var server = await StartMcpServerAsync(Path.Combine(_directory, "missing-temp.db"), missing);

        var log = await ReadSharedLogAsync(Assert.Single(Directory.GetFiles(Path.Combine(_directory, "logs"), "itoguruma-server-*.log")));

        Assert.Contains("The temporary folder is not available", log, StringComparison.Ordinal);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void ReleaseBuild_KeepsNativeLibrariesOutsideExecutables()
    {
        var repositoryRoot = FindRepositoryRoot();
        var build = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Build-Release.ps1"));
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "Install-Itoguruma.ps1"));

        Assert.Contains("-p:IncludeNativeLibrariesForSelfExtract=false", build, StringComparison.Ordinal);
        Assert.Contains("\"bin\\server\\e_sqlite3.dll\"", installer, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private static string Request(int id, string method, object parameters) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });

    private static string ToolRequest(int id, string name, object arguments) =>
        Request(id, "tools/call", new { name, arguments });

    private static JsonElement StructuredData(JsonDocument response)
    {
        return response.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("data");
    }

    private async Task<ProcessResult> RunMcpAsync(IReadOnlyList<string> requests, string databasePath)
    {
        await using var server = await StartMcpServerAsync(databasePath);
        using var client = new HttpClient { BaseAddress = new Uri(server.ServerUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.AuthenticationToken);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Itoguruma-Token-Generation", server.GenerationId);
        var output = new List<JsonDocument>();
        foreach (var request in requests)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/mcp");
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            message.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-11-25");
            message.Content = new StringContent(request, System.Text.Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(message);
            response.EnsureSuccessStatusCode();
            output.Add(ParseMcpResponse(await response.Content.ReadAsStringAsync()));
        }

        return new(0, string.Empty, string.Empty, output);
    }

    private async Task<RunningMcpServer> StartMcpServerAsync(string databasePath, string? temporaryDirectory = null)
    {
        Directory.CreateDirectory(_directory);
        var serverUrl = $"http://127.0.0.1:{GetAvailablePort()}";
        var authenticationToken = Guid.NewGuid().ToString("N");
        var generationId = Guid.NewGuid().ToString("N");
        var credentialTarget = $"Itoguruma/Tests/{Guid.NewGuid():N}";
        var credentialStore = new WindowsCredentialTokenStore(credentialTarget);
        credentialStore.Save(new StoredAuthenticationToken(authenticationToken, generationId));
        var startInfo = CreateMcpServerStartInfo(databasePath, serverUrl, credentialTarget);
        if (temporaryDirectory is not null)
        {
            startInfo.Environment["TMP"] = temporaryDirectory;
            startInfo.Environment["TEMP"] = temporaryDirectory;
        }
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process did not start.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        var server = new RunningMcpServer(process, standardOutput, standardError, serverUrl, authenticationToken, generationId, credentialTarget, credentialStore);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(serverUrl) };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                try
                {
                    using var response = await client.GetAsync("/health", timeout.Token);
                    if (response.StatusCode == HttpStatusCode.OK) return server;
                }
                catch (HttpRequestException)
                {
                }
                await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            }
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private static ProcessStartInfo CreateMcpServerStartInfo(
        string databasePath,
        string serverUrl,
        string credentialTarget)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(FindApplicationAssembly("Itoguruma.Server"));
        startInfo.ArgumentList.Add("--Itoguruma:DatabasePath");
        startInfo.ArgumentList.Add(databasePath);
        startInfo.ArgumentList.Add("--Itoguruma:ServerUrl");
        startInfo.ArgumentList.Add(serverUrl);
        startInfo.ArgumentList.Add("--credential-target");
        startInfo.ArgumentList.Add(credentialTarget);
        startInfo.ArgumentList.Add("--log-dir");
        startInfo.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(databasePath)!, "logs"));
        return startInfo;
    }

    private static JsonDocument ParseMcpResponse(string responseBody)
    {
        const string dataPrefix = "data: ";
        var json = responseBody.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith(dataPrefix, StringComparison.Ordinal))?[dataPrefix.Length..]
            ?? responseBody;
        return JsonDocument.Parse(json);
    }

    private static async Task<string> ReadSharedLogAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static int GetAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<ProcessResult> RunAsync(
        string application,
        IReadOnlyList<string> arguments,
        string databasePath,
        string standardInput,
        RunningMcpServer? server = null,
        string? serverUrlOverride = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        var usesServer = application == "itoguruma"
            && arguments.FirstOrDefault() is not ("-h" or "--help" or "version" or "--version" or "auth" or "configure" or "unconfigure");
        var ownsServer = usesServer && server is null && serverUrlOverride is null;
        if (ownsServer) server = await StartMcpServerAsync(databasePath);
        var isolatedCredentialTarget = usesServer && server is null && serverUrlOverride is not null
            ? $"Itoguruma/Tests/{Guid.NewGuid():N}"
            : null;
        var isolatedCredentialStore = isolatedCredentialTarget is null
            ? null
            : new WindowsCredentialTokenStore(isolatedCredentialTarget);
        var assemblyPath = FindApplicationAssembly(application);
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(assemblyPath);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        if (usesServer)
        {
            startInfo.ArgumentList.Add("--url");
            startInfo.ArgumentList.Add(serverUrlOverride ?? $"{server!.ServerUrl}/mcp");
            var credentialTarget = server?.CredentialTarget ?? isolatedCredentialTarget;
            if (credentialTarget is not null)
            {
                startInfo.ArgumentList.Add("--credential-target");
                startInfo.ArgumentList.Add(credentialTarget);
            }
        }

        try
        {
            isolatedCredentialStore?.Save(new StoredAuthenticationToken(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")));
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process did not start.");
            await process.StandardInput.WriteAsync(standardInput);
            process.StandardInput.Close();
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            return new(process.ExitCode, await standardOutput, await standardError, []);
        }
        finally
        {
            isolatedCredentialStore?.Delete();
            if (ownsServer && server is not null) await server.DisposeAsync();
        }
    }

    private static string FindApplicationAssembly(string application)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new InvalidOperationException("Build configuration was not found.");
        var repositoryRoot = FindRepositoryRoot();
        var projectDirectory = application == "itoguruma"
            ? Path.Combine(repositoryRoot, "src", "Itoguruma.Cli")
            : Path.Combine(repositoryRoot, "src", application);
        var path = Path.Combine(projectDirectory, "bin", configuration, "net8.0", $"{application}.dll");
        return File.Exists(path) ? path : throw new FileNotFoundException("Application assembly was not found.", path);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Itoguruma.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private sealed record ProcessResult(
        int ExitCode,
        string StandardOutput,
        string StandardError,
        IReadOnlyList<JsonDocument> Output);

    private sealed class RunningMcpServer(
        Process process,
        Task<string> standardOutput,
        Task<string> standardError,
        string serverUrl,
        string authenticationToken,
        string generationId,
        string credentialTarget,
        WindowsCredentialTokenStore credentialStore) : IAsyncDisposable
    {
        public string ServerUrl { get; } = serverUrl;
        public string AuthenticationToken { get; } = authenticationToken;
        public string GenerationId { get; } = generationId;
        public string CredentialTarget { get; } = credentialTarget;

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            await standardOutput;
            await standardError;
            process.Dispose();
            credentialStore.Delete();
        }
    }
}
