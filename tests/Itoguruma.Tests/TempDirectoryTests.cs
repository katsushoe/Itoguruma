using Itoguruma.Core;
using Xunit;

namespace Itoguruma.Tests;

public sealed class TempDirectoryTests
{
    private const string Current = @"R:\Temp";
    private const string Fallback = @"C:\Fallback";

    [Fact]
    public void Resolve_WhenCurrentIsUsable_ReturnsItWithoutWaiting()
    {
        var clock = new FakeClock();

        var result = TempDirectory.Resolve(Current, Fallback, TempDirectory.LogonTimeout, _ => true, () => clock.Now, clock.Wait);

        Assert.Equal(new TempDirectoryResult(Current, TimeSpan.Zero, UsedFallback: false), result);
        Assert.Equal(0, clock.Waits);
    }

    [Fact]
    public void Resolve_WhenCurrentBecomesUsable_WaitsAndReturnsIt()
    {
        var clock = new FakeClock();

        var result = TempDirectory.Resolve(
            Current, Fallback, TempDirectory.LogonTimeout, _ => clock.Now >= TimeSpan.FromSeconds(48), () => clock.Now, clock.Wait);

        Assert.Equal(new TempDirectoryResult(Current, TimeSpan.FromSeconds(48), UsedFallback: false), result);
    }

    [Fact]
    public void Resolve_WhenTimeoutPasses_ReturnsFallback()
    {
        var clock = new FakeClock();

        var result = TempDirectory.Resolve(Current, Fallback, TempDirectory.LogonTimeout, _ => false, () => clock.Now, clock.Wait);

        Assert.Equal(new TempDirectoryResult(Fallback, TimeSpan.FromSeconds(60), UsedFallback: true), result);
    }

    [Fact]
    public void Resolve_WhenNoWaitIsAllowed_ReturnsFallbackImmediately()
    {
        var clock = new FakeClock();

        var result = TempDirectory.Resolve(Current, Fallback, TimeSpan.Zero, _ => false, () => clock.Now, clock.Wait);

        Assert.True(result.UsedFallback);
        Assert.Equal(0, clock.Waits);
    }

    [Fact]
    public void IsWritable_WhenDirectoryIsMissing_ReturnsFalseAndLeavesNoProbeFileOtherwise()
    {
        var directory = Path.Combine(Path.GetTempPath(), "itoguruma-temp-tests", Guid.NewGuid().ToString("N"));
        Assert.False(TempDirectory.IsWritable(directory));

        Directory.CreateDirectory(directory);
        try
        {
            Assert.True(TempDirectory.IsWritable(directory));
            Assert.Empty(Directory.GetFileSystemEntries(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FakeClock
    {
        public TimeSpan Now { get; private set; }

        public int Waits { get; private set; }

        public void Wait(TimeSpan duration)
        {
            Waits++;
            Now += duration;
        }
    }
}
