using Microsoft.Win32;

namespace Itoguruma.Viewer;

/// <summary>
/// Windowsサインイン時のViewerの起動を登録します。
/// エクスプローラーがサインイン直後に異常終了すると <c>Run</c> キーのアプリは起動されないため、タスクで起動します。
/// タスクを登録できない環境でだけ <c>Run</c> キーを使います。
/// </summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "ItogurumaViewer";
    private static readonly StartupTask Task = new(ValueName);

    /// <summary>
    /// Viewerの起動時に、設定と登録を合わせます。以前の版の <c>Run</c> キーの登録はタスクへ移します。
    /// 利用者がWindows側（タスク スケジューラ、またはタスク マネージャーのスタートアップ）で無効にした登録は変えません。
    /// </summary>
    public static void Synchronize(bool enabled, string executablePath)
    {
        if (enabled)
        {
            if (IsRunValueDisabledByUser()) return;
            if (IsTaskCurrent(executablePath))
            {
                DeleteRunValue();
                return;
            }
        }
        SetEnabled(enabled, executablePath);
    }

    /// <summary>サインイン時の起動を登録または解除します。</summary>
    public static void SetEnabled(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            DeleteRunValue();
            Task.Delete();
            return;
        }
        try { Task.Register(executablePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 組織のポリシーなどでタスクを登録できない場合も、サインイン時の起動は維持します。
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            key.SetValue(ValueName, $"\"{Path.GetFullPath(executablePath)}\" {StartupTaskDefinition.Arguments}", RegistryValueKind.String);
            return;
        }
        DeleteRunValue();
    }

    private static bool IsTaskCurrent(string executablePath)
    {
        try { return Task.ReadXml() is { } xml && StartupTaskDefinition.Launches(xml, executablePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void DeleteRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static bool IsRunValueDisabledByUser()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is null) return false;
        using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKey);
        // 先頭バイトが奇数なら、タスク マネージャーで無効にされています。
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    }
}
