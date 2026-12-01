using Itoguruma.Viewer;
using Xunit;

namespace Itoguruma.Tests;

public sealed class UpdateDownloadCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "itoguruma-cleanup-test-" + Guid.NewGuid().ToString("N"));

    public UpdateDownloadCleanupTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void DeletesLeftoverDownloadsAndKeepsOtherDirectories()
    {
        var leftover = CreateDirectoryWithFile(UpdateDownloadCleanup.DirectoryPrefix + "a1", "Itoguruma-0.3.55-win-x64.msi");
        var other = CreateDirectoryWithFile("other-update-a1", "keep.txt");

        var deleted = UpdateDownloadCleanup.DeleteStaleDirectories(_root);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void KeepsADownloadThatIsStillInUse()
    {
        var inUse = CreateDirectoryWithFile(UpdateDownloadCleanup.DirectoryPrefix + "b2", "Itoguruma-0.3.56-win-x64.msi");
        var leftover = CreateDirectoryWithFile(UpdateDownloadCleanup.DirectoryPrefix + "c3", "Itoguruma-0.3.55-win-x64.msi");

        int deleted;
        using (new FileStream(Path.Combine(inUse, "Itoguruma-0.3.56-win-x64.msi"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            deleted = UpdateDownloadCleanup.DeleteStaleDirectories(_root);
        }

        Assert.Equal(1, deleted);
        Assert.True(File.Exists(Path.Combine(inUse, "Itoguruma-0.3.56-win-x64.msi")));
        Assert.False(Directory.Exists(leftover));
    }

    [Fact]
    public void ReturnsZeroWhenTheTemporaryRootIsMissing() =>
        Assert.Equal(0, UpdateDownloadCleanup.DeleteStaleDirectories(Path.Combine(_root, "missing")));

    private string CreateDirectoryWithFile(string directoryName, string fileName)
    {
        var directory = Path.Combine(_root, directoryName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, fileName), "installer");
        return directory;
    }
}
