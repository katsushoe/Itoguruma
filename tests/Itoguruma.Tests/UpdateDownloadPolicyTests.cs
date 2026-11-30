using Itoguruma.Viewer;
using Xunit;

namespace Itoguruma.Tests;

public sealed class UpdateDownloadPolicyTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(271_790_080L)] // Itoguruma-0.3.53-win-x64.msi（旧上限250 MiBでは更新できなかった大きさ）
    [InlineData(1024L * 1024 * 1024)]
    public void AcceptsInstallersUpToTheLimit(long bytes) =>
        Assert.True(UpdateDownloadPolicy.IsWithinLimit(bytes));

    [Theory]
    [InlineData(-1L)]
    [InlineData(1024L * 1024 * 1024 + 1)]
    public void RejectsNegativeOrOversizedInstallers(long bytes) =>
        Assert.False(UpdateDownloadPolicy.IsWithinLimit(bytes));
}
