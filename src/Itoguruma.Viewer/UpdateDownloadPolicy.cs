namespace Itoguruma.Viewer;

/// <summary>起動時更新でダウンロードするインストーラーの大きさの上限を定めます。</summary>
internal static class UpdateDownloadPolicy
{
    /// <summary>
    /// インストーラーとして受け取る最大バイト数（1 GiB）です。
    /// 0.3.53のMSIは約259 MiBで、旧上限の250 MiBを超えて更新できなかったため、十分な余裕を持たせています。
    /// </summary>
    public const long MaximumInstallerBytes = 1024L * 1024 * 1024;

    /// <summary>指定したバイト数が上限以内であればtrueを返します。</summary>
    public static bool IsWithinLimit(long bytes) => bytes is >= 0 and <= MaximumInstallerBytes;
}
