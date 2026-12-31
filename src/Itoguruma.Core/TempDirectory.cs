using System.Diagnostics;

namespace Itoguruma.Core;

/// <summary>起動時に使う一時フォルダーと、確定するまでの経過です。</summary>
public sealed record TempDirectoryResult(string Path, TimeSpan Waited, bool UsedFallback);

/// <summary>
/// 起動時に一時フォルダーを使える状態にします。
/// RAMディスクのようにサインイン後に用意される場所を指定していると、起動した時点ではまだ存在しないことがあります。
/// </summary>
public static class TempDirectory
{
    /// <summary>サインイン時の自動起動で、一時フォルダーができるまで待つ上限です。</summary>
    public static readonly TimeSpan LogonTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 一時フォルダーが使えるまで待ちます。上限を過ぎても使えなければ、Windows標準の一時フォルダーへ切り替えます。
    /// 切り替えはこのプロセスと、ここから起動する子プロセスだけに適用します。
    /// </summary>
    public static TempDirectoryResult EnsureAvailable(TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
            "Temp");
        var result = Resolve(Path.GetTempPath(), fallback, timeout, IsWritable, () => timer.Elapsed, Thread.Sleep);
        if (result.UsedFallback)
        {
            Directory.CreateDirectory(result.Path);
            Environment.SetEnvironmentVariable("TMP", result.Path);
            Environment.SetEnvironmentVariable("TEMP", result.Path);
        }
        return result;
    }

    /// <summary>使う一時フォルダーを決めます。確認方法・経過時間・待機は呼び出し側から受け取ります。</summary>
    internal static TempDirectoryResult Resolve(
        string current,
        string fallback,
        TimeSpan timeout,
        Func<string, bool> isUsable,
        Func<TimeSpan> elapsed,
        Action<TimeSpan> wait)
    {
        while (!isUsable(current))
        {
            if (elapsed() >= timeout) return new TempDirectoryResult(fallback, elapsed(), UsedFallback: true);
            wait(PollInterval);
        }
        return new TempDirectoryResult(current, elapsed(), UsedFallback: false);
    }

    /// <summary>フォルダーへ実際に書き込めるかを、閉じると消えるファイルで確認します。</summary>
    internal static bool IsWritable(string directory)
    {
        try
        {
            using var probe = new FileStream(
                Path.Combine(directory, Path.GetRandomFileName()),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 使えないことは戻り値で伝え、待機や切り替えの結果は呼び出し側がログへ記録します。
            return false;
        }
    }
}
