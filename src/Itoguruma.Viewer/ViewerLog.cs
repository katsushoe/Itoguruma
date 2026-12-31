using System.Globalization;
using System.Text;

namespace Itoguruma.Viewer;

/// <summary>Viewerの起動に関する記録を、インストール先のログフォルダーへ追記します。</summary>
internal static class ViewerLog
{
    public static void Write(string logDirectory, char level, string message)
    {
        try
        {
            var now = DateTimeOffset.Now;
            Directory.CreateDirectory(logDirectory);
            File.AppendAllText(
                Path.Combine(logDirectory, string.Create(CultureInfo.InvariantCulture, $"itoguruma-viewer-{now:yyyyMMdd}.log")),
                string.Create(CultureInfo.InvariantCulture, $"{now:yyyy-MM-ddTHH:mm:ss.fffzzz} [{level}] {message}{Environment.NewLine}"),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 記録できないことを理由に、Viewerの起動は止めません。
            System.Diagnostics.Trace.TraceWarning(exception.Message);
        }
    }
}
