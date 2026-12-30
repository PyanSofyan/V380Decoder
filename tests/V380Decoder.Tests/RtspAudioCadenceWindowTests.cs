using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspAudioCadenceWindowTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;

    [Fact]
    public void SignedSurplusExpiresAfterExactly32IntervalsAndResetClearsWindow()
    {
        var window = new RtspAudioCadenceWindow(200 * Ms);
        Assert.Equal(-200 * Ms, window.Add(63 * Ms, 263 * Ms));
        Assert.False(window.IsFull);
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(-200 * Ms, window.Add(63 * Ms, 63 * Ms));
            Assert.False(window.IsFull);
        }

        Assert.Equal(-200 * Ms, window.Add(63 * Ms, 63 * Ms));
        Assert.True(window.IsFull);
        // The long gap leaves the rolling window rather than providing
        // unlimited credit for all future audio observations.
        Assert.Equal(20 * Ms, window.Add(63 * Ms, 43 * Ms));
        Assert.True(window.IsFull);
        Assert.Equal(-180 * Ms, window.SustainedBalanceTicks);

        window.Clear();
        Assert.Equal(0, window.BalanceTicks);
        Assert.Equal(0, window.SustainedBalanceTicks);
        Assert.False(window.IsFull);
        Assert.Equal(-40 * Ms, window.Add(63 * Ms, 103 * Ms));

        // A genuine gap can give the window more signed credit, but cannot
        // bank more than 200 ms of cumulative credit for the distant future.
        Assert.Equal(-540 * Ms, window.Add(63 * Ms, 563 * Ms));
        Assert.Equal(-200 * Ms, window.SustainedBalanceTicks);
        Assert.Equal(-539 * Ms, window.Add(64 * Ms, 63 * Ms));
        Assert.Equal(-199 * Ms, window.SustainedBalanceTicks);
    }
}
