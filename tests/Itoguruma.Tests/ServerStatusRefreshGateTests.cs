using Itoguruma.Viewer;
using Xunit;

namespace Itoguruma.Tests;

public sealed class ServerStatusRefreshGateTests
{
    private static readonly DateTime Start = new(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AllowsTheFirstRefresh() =>
        Assert.True(new ServerStatusRefreshGate(TimeSpan.FromSeconds(2)).TryEnter(Start));

    [Fact]
    public void SkipsRefreshesWithinTheInterval()
    {
        var gate = new ServerStatusRefreshGate(TimeSpan.FromSeconds(2));
        Assert.True(gate.TryEnter(Start));
        Assert.False(gate.TryEnter(Start.AddMilliseconds(500)));
        Assert.False(gate.TryEnter(Start.AddMilliseconds(1999)));
    }

    [Fact]
    public void AllowsARefreshOnceTheIntervalHasPassed()
    {
        var gate = new ServerStatusRefreshGate(TimeSpan.FromSeconds(2));
        Assert.True(gate.TryEnter(Start));
        Assert.False(gate.TryEnter(Start.AddSeconds(1)));
        Assert.True(gate.TryEnter(Start.AddSeconds(2)));
        Assert.False(gate.TryEnter(Start.AddSeconds(3)));
    }

    [Fact]
    public void AllowsARefreshWhenTheClockMovesBackwards()
    {
        var gate = new ServerStatusRefreshGate(TimeSpan.FromSeconds(2));
        Assert.True(gate.TryEnter(Start));
        Assert.True(gate.TryEnter(Start.AddMinutes(-5)));
    }
}
