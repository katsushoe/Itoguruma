using System.Text.Json;
using System.Text.Json.Serialization;

namespace Itoguruma.Core;

/// <summary>CR payload（schema version 1または2）を表します。実行責任の2項目はversion 2で必須です。</summary>
public sealed record ChangeRequestPayload(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("cr_path")] string CrPath,
    [property: JsonPropertyName("source_project")] string SourceProject,
    [property: JsonPropertyName("target_project")] string TargetProject,
    [property: JsonPropertyName("priority")] string Priority,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("responsible_project")] string? ResponsibleProject = null,
    [property: JsonPropertyName("responsible_task")] string? ResponsibleTask = null);

/// <summary>CRファイルとpayloadの整合性検証結果です。</summary>
public sealed record ChangeRequestInspection(
    string CrPath,
    string SourceProject,
    string TargetProject,
    string Priority,
    string RecordedStatus,
    string CurrentStatus,
    bool StatusMatches,
    int SchemaVersion = 1,
    string? ResponsibleProject = null,
    string? ResponsibleTask = null,
    string ResponsibilityStatus = ChangeRequestResponsibilityStates.NotRequired,
    IReadOnlyList<string>? Warnings = null)
{
    /// <summary>ジャンクション等を解決した実体パスです。責任記録のキーに使い、出力には含めません。</summary>
    [JsonIgnore]
    public string CanonicalPath { get; init; } = CrPath;
}

/// <summary>検査結果に表示する実行責任の状態です。</summary>
public static class ChangeRequestResponsibilityStates
{
    /// <summary>schema version 1のため実行責任を検証していません。</summary>
    public const string NotRequired = "not_required";
    /// <summary>実行責任はまだ記録されていません（最初の送信で記録されます）。</summary>
    public const string Unbound = "unbound";
    /// <summary>記録済みの実行責任と一致します。</summary>
    public const string Bound = "bound";
    /// <summary>移管通知のACK待ちです。</summary>
    public const string TransferPending = "transfer_pending";
    /// <summary>記録済みの実行責任と異なります。</summary>
    public const string Conflict = "conflict";
}

/// <summary>共有CR領域にあるCRファイルを検証します。</summary>
public sealed class ChangeRequestValidator(string crRoot, TimeProvider? timeProvider = null)
{
    private const int LegacySchemaVersion = 1;
    private const int CurrentSchemaVersion = 2;
    /// <summary>schema version 1を受理する期限（この時刻以降は拒否）です。ADR 0009を参照します。</summary>
    public static readonly DateTimeOffset LegacySchemaCutoff = new(2027, 1, 1, 0, 0, 0, TimeSpan.FromHours(9));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private static readonly string[] RequiredHeadings = ["## 背景", "## 依頼内容", "## 完了条件", "## 受け取り結果"];
    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
        { "未着手", "対応中", "完了", "分割済み" };
    // ジャンクション等を解決した実体パスで比較し、同じ共有CR領域を別表記（例: F:のジャンクションとE:の実体）で指定しても受け付けます。
    private readonly string _crRoot = ResolveRealPath(Path.GetFullPath(
        string.IsNullOrWhiteSpace(crRoot) ? throw new ArgumentException("CR root is required.", nameof(crRoot)) : crRoot));

    /// <summary>CR payloadを解析し、ファイルと内容の整合性を検証します。</summary>
    public async Task<ChangeRequestInspection> InspectAsync(
        string? payloadJson,
        bool requireStatusMatch = true,
        CancellationToken cancellationToken = default)
    {
        var payload = ParsePayload(payloadJson);
        var warnings = ValidatePayload(payload);
        var (path, realPath) = ValidatePath(payload);
        var content = await File.ReadAllTextAsync(realPath, cancellationToken);
        var source = ReadField(content, "依頼元");
        var target = ReadField(content, "依頼先");
        var priority = ReadField(content, "優先度");
        var currentStatus = ReadField(content, "状態");
        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim()).ToHashSet(StringComparer.Ordinal);
        foreach (var heading in RequiredHeadings)
            if (!lines.Contains(heading))
                throw new ArgumentException($"CR file is missing required heading: {heading}", nameof(payloadJson));
        RequireEqual(payload.SourceProject, source, "source_project", "依頼元", payloadJson);
        RequireEqual(payload.TargetProject, target, "target_project", "依頼先", payloadJson);
        RequireEqual(payload.Priority, priority, "priority", "優先度", payloadJson);
        if (requireStatusMatch) RequireEqual(payload.Status, currentStatus, "status", "状態", payloadJson);
        if (payload.SchemaVersion == CurrentSchemaVersion)
        {
            RequireEqual(payload.ResponsibleProject!, ReadField(content, "実行責任Project"),
                "responsible_project", "実行責任Project", payloadJson);
            RequireEqual(payload.ResponsibleTask!, ReadField(content, "実行責任タスク"),
                "responsible_task", "実行責任タスク", payloadJson);
        }
        return new(path, source, target, priority, payload.Status, currentStatus,
            string.Equals(payload.Status, currentStatus, StringComparison.Ordinal),
            payload.SchemaVersion, payload.ResponsibleProject, payload.ResponsibleTask,
            Warnings: warnings)
        { CanonicalPath = realPath };
    }

    private static ChangeRequestPayload ParsePayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            throw new ArgumentException("change_request requires payload_json.", nameof(payloadJson));
        try
        {
            return JsonSerializer.Deserialize<ChangeRequestPayload>(payloadJson, JsonOptions)
                ?? throw new ArgumentException("change_request payload_json must be an object.", nameof(payloadJson));
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("change_request payload_json does not match the change_request schema.", nameof(payloadJson), exception);
        }
    }

    /// <summary>payloadの形式を検証し、利用者へ返す警告を返します。</summary>
    private IReadOnlyList<string> ValidatePayload(ChangeRequestPayload payload)
    {
        IReadOnlyList<string> warnings = [];
        if (payload.SchemaVersion == LegacySchemaVersion)
        {
            if (_timeProvider.GetUtcNow() >= LegacySchemaCutoff)
                throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.ResponsibilityRequired,
                    "change_request schema_version 1 is no longer accepted. Use schema_version 2 with responsible_project and responsible_task.");
            warnings = ["change_request schema_version 1 is accepted only until 2026-12-31 (JST). Use schema_version 2 with responsible_project and responsible_task."];
        }
        else if (payload.SchemaVersion == CurrentSchemaVersion)
        {
            if (string.IsNullOrWhiteSpace(payload.ResponsibleProject) || string.IsNullOrWhiteSpace(payload.ResponsibleTask))
                throw new ChangeRequestResponsibilityException(ChangeRequestErrorCodes.ResponsibilityRequired,
                    "change_request schema_version 2 requires responsible_project and responsible_task.");
        }
        else
        {
            throw new ArgumentException("Unsupported change_request schema_version.", nameof(payload));
        }
        RequireText(payload.CrPath, "cr_path");
        RequireText(payload.SourceProject, "source_project");
        RequireText(payload.TargetProject, "target_project");
        RequireText(payload.Priority, "priority");
        RequireText(payload.Status, "status");
        if (!AllowedStatuses.Contains(payload.Status))
            throw new ArgumentException("Unsupported change_request status.", nameof(payload));
        if (payload.TargetProject.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0
            || payload.TargetProject is "." or "..")
            throw new ArgumentException("target_project must be a single directory name.", nameof(payload));
        return warnings;
    }

    /// <summary>要求されたパス（報告用）と、ジャンクション等を解決した実体パス（検証・読取用）を返します。</summary>
    private (string RequestedPath, string RealPath) ValidatePath(ChangeRequestPayload payload)
    {
        if (!Path.IsPathFullyQualified(payload.CrPath))
            throw new ArgumentException("cr_path must be an absolute path.", nameof(payload));
        var requested = Path.GetFullPath(payload.CrPath);
        var path = ResolveRealPath(requested);
        var expectedDirectory = Path.GetFullPath(Path.Combine(_crRoot, "inbox", payload.TargetProject));
        var relative = Path.GetRelativePath(expectedDirectory, path);
        if (relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathFullyQualified(relative)
            || relative.Contains(Path.DirectorySeparatorChar)
            || relative.Contains(Path.AltDirectorySeparatorChar))
            throw new ArgumentException("cr_path must be directly under inbox/<target_project>.", nameof(payload));
        if (!string.Equals(Path.GetExtension(path), ".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("cr_path must reference a Markdown file.", nameof(payload));
        if (!File.Exists(path)) throw new ArgumentException("cr_path does not reference an existing file.", nameof(payload));
        var parent = Path.GetDirectoryName(path);
        if (!string.Equals(parent, expectedDirectory, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("cr_path target directory does not match target_project.", nameof(payload));
        // 解決後も再解析ポイントが残る場合（解決できないリンク）は拒否します。
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(expectedDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new ArgumentException("cr_path must not traverse a symbolic link or junction.", nameof(payload));
        return (requested, path);
    }

    /// <summary>
    /// パスの各要素をルートから順にたどり、シンボリックリンクとジャンクションを最終的な実体へ置き換えた絶対パスを返します。
    /// 存在しない要素以降はそのまま連結します。
    /// </summary>
    internal static string ResolveRealPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? throw new ArgumentException("Path must be rooted.", nameof(fullPath));
        var current = root;
        var parts = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || info.LinkTarget is null) continue;
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null) current = Path.GetFullPath(target.FullName);
        }
        return current;
    }

    private static string ReadField(string content, string name)
    {
        var prefix = $"- {name}:";
        var line = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        var value = line?[prefix.Length..].Trim();
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException($"CR file is missing required field: {name}", nameof(content))
            : value;
    }

    private static void RequireEqual(string expected, string actual, string payloadName, string fileName, string? payloadJson)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new ArgumentException($"change_request {payloadName} does not match CR field {fileName}.", nameof(payloadJson));
    }

    private static void RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{name} is required.", nameof(value));
    }
}
