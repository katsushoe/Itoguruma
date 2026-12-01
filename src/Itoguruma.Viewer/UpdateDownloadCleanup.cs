namespace Itoguruma.Viewer;

/// <summary>起動時更新でダウンロードしたインストーラーの一時フォルダを片付けます。</summary>
internal static class UpdateDownloadCleanup
{
    /// <summary>ダウンロード用の一時フォルダ名の接頭辞です。</summary>
    public const string DirectoryPrefix = "itoguruma-update-";

    /// <summary>
    /// 以前の更新で残った一時フォルダを削除し、削除できた数を返します。
    /// msiexecは導入中にMSIを開いたままにするため、使用中のフォルダは残し、次回の確認で削除します。
    /// </summary>
    public static int DeleteStaleDirectories(string temporaryRoot)
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(temporaryRoot, DirectoryPrefix + "*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        var deleted = 0;
        foreach (var directory in directories)
        {
            // 8.3形式の短い名前で一致したフォルダは対象外にします。
            if (!Path.GetFileName(directory).StartsWith(DirectoryPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                Directory.Delete(directory, recursive: true);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return deleted;
    }
}
