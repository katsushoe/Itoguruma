using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Itoguruma.Core;

/// <summary>Hataori MCPの<c>task_get</c>で実行責任タスクを照会します。</summary>
public sealed class HataoriTaskRegistry(HttpClient httpClient, Uri endpoint, ILogger<HataoriTaskRegistry> logger)
    : ITaskRegistry
{
    /// <summary>1回の照会に許す最大時間です（ADR 0009）。</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public async Task<ResponsibleTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "task_get", arguments = new { taskId } }
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        string body;
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(request, Encoding.UTF8, "application/json")
            };
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var response = await httpClient.SendAsync(message, timeout.Token);
            response.EnsureSuccessStatusCode();
            body = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "[Hataori][TaskGet][Unavailable] Task {TaskId} lookup failed at {Endpoint}", taskId, endpoint);
            throw new TaskRegistryUnavailableException($"Hataori could not be queried at {endpoint}.", exception);
        }
        return Parse(body, taskId);
    }

    /// <summary>JSONまたはServer-Sent Eventsで返るJSON-RPC応答からTaskを取り出します。</summary>
    internal static ResponsibleTaskInfo? Parse(string body, string taskId)
    {
        var json = ExtractJson(body);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _) || !root.TryGetProperty("result", out var result))
                throw new TaskRegistryUnavailableException($"Hataori returned a JSON-RPC error for task {taskId}.");
            // Hataoriは存在しないTaskをisError=trueで返します。
            if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True) return null;
            var text = result.GetProperty("content")[0].GetProperty("text").GetString()
                ?? throw new TaskRegistryUnavailableException($"Hataori returned an empty task for {taskId}.");
            using var taskDocument = JsonDocument.Parse(text);
            var task = taskDocument.RootElement;
            return new ResponsibleTaskInfo(
                task.GetProperty("taskId").GetString() ?? taskId,
                task.GetProperty("agentId").GetString() ?? string.Empty,
                task.GetProperty("status").GetString() ?? string.Empty);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException
            or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new TaskRegistryUnavailableException($"Hataori returned an unexpected response for task {taskId}.", exception);
        }
    }

    private static string ExtractJson(string body)
    {
        var trimmed = body.TrimStart();
        if (trimmed.StartsWith('{')) return trimmed;
        // text/event-stream: 最後の data 行がJSON-RPC応答です。
        var data = body.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .LastOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal));
        return data is null
            ? throw new TaskRegistryUnavailableException("Hataori returned a response without JSON data.")
            : data["data:".Length..].Trim();
    }
}
