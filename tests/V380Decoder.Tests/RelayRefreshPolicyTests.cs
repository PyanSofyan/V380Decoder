using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RelayRefreshPolicyTests
{
    internal sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void AdvanceSeconds(int seconds) => Interlocked.Add(ref ticks, seconds * 1000L);
    }

    [Theory]
    [InlineData(SourceStream.Lan, 5)]
    [InlineData(SourceStream.Cloud, 0)]
    public void DisabledAndLanNeverRediscover(SourceStream source, int minutes)
    {
        var clock = new ManualClock();
        int calls = 0;
        var policy = new RelayRefreshPolicy(source, minutes, clock, (_, _, _, _) =>
        {
            calls++;
            return Task.FromResult("127.0.0.2");
        });
        for (int i = 0; i < 10; i++)
        {
            policy.SessionStarted();
            clock.AdvanceSeconds(10);
            policy.SessionEnded(false);
        }
        clock.AdvanceSeconds(600);
        Assert.False(policy.MediaSilenceDue());
        Assert.Equal("127.0.0.1", policy.RefreshIfDue("127.0.0.1", 1, 8800, default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ValidMediaDelaysSilenceAndRefreshIsThrottledEvenWithoutMedia()
    {
        var clock = new ManualClock();
        int calls = 0;
        var policy = new RelayRefreshPolicy(SourceStream.Cloud, 5, clock, (id, port, current, ct) =>
        {
            Assert.Equal(123, id);
            Assert.Equal(8801, port);
            Assert.True(ct.CanBeCanceled);
            calls++;
            return Task.FromResult(current == "127.0.0.1" ? "127.0.0.2" : "127.0.0.3");
        });
        clock.AdvanceSeconds(299);
        Assert.False(policy.MediaSilenceDue());
        policy.MediaReceived();
        clock.AdvanceSeconds(299);
        Assert.Equal(RelayRefreshReason.None, policy.ReasonForReconnect());
        clock.AdvanceSeconds(1);
        Assert.True(policy.MediaSilenceDue());
        Assert.Equal(RelayRefreshReason.MediaSilence, policy.ReasonForReconnect());
        Assert.Equal("127.0.0.2", policy.RefreshIfDue("127.0.0.1", 123, 8801, default));
        Assert.False(policy.MediaSilenceDue());
        clock.AdvanceSeconds(299);
        Assert.Equal("127.0.0.2", policy.RefreshIfDue("127.0.0.2", 123, 8801, default));
        Assert.Equal(1, calls);
        clock.AdvanceSeconds(1);
        Assert.Equal("127.0.0.3", policy.RefreshIfDue("127.0.0.2", 123, 8801, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ShortProductiveSessionsTriggerRediscoveryOnlyAtReconnect()
    {
        var clock = new ManualClock();
        var policy = new RelayRefreshPolicy(SourceStream.Cloud, 5, clock,
            (_, _, _, _) => Task.FromResult("127.0.0.2"));
        clock.AdvanceSeconds(30);
        for (int i = 0; i < 5; i++)
        {
            policy.SessionStarted();
            clock.AdvanceSeconds(30);
            policy.MediaReceived();
            policy.SessionEnded(false);
        }
        Assert.False(policy.MediaSilenceDue());
        Assert.Equal(RelayRefreshReason.ShortSessions, policy.ReasonForReconnect());
        Assert.Equal("127.0.0.2", policy.RefreshIfDue("127.0.0.1", 1, 8800, default));
        Assert.Equal(RelayRefreshReason.None, policy.ReasonForReconnect());
        // After the cooldown, old relay failures do not force another lookup.
        clock.AdvanceSeconds(300);
        policy.MediaReceived();
        Assert.Equal(RelayRefreshReason.None, policy.ReasonForReconnect());
    }

    [Fact]
    public void GracePeriodIntentionalCancellationLongSessionsAndExpiredFailuresDoNotTrigger()
    {
        var clock = new ManualClock();
        var policy = new RelayRefreshPolicy(SourceStream.Cloud, 5, clock);
        for (int i = 0; i < 5; i++)
        {
            policy.SessionStarted();
            clock.AdvanceSeconds(10);
            policy.MediaReceived();
            policy.SessionEnded(false);
        }
        Assert.Equal(RelayRefreshReason.None, policy.ReasonForReconnect());
        clock.AdvanceSeconds(301);
        policy.MediaReceived();
        Assert.Equal(RelayRefreshReason.None, policy.ReasonForReconnect());
        for (int i = 0; i < 6; i++)
        {
            policy.SessionStarted();
            clock.AdvanceSeconds(10);
            policy.SessionEnded(true);
            policy.MediaReceived();
        }
        for (int i = 0; i < 5; i++)
        {
            policy.SessionStarted();
            clock.AdvanceSeconds(60);
            policy.SessionEnded(false);
            policy.MediaReceived();
        }
        Assert.Equal(RelayRefreshReason.None, policy.ReasonForReconnect());
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("127.0.0.1")]
    [InlineData("not-an-ip")]
    public void EmptyInvalidOrSameRelayRetainsCurrentAndDoesNotRetryImmediately(string response)
    {
        var clock = new ManualClock();
        int calls = 0;
        var policy = new RelayRefreshPolicy(SourceStream.Cloud, 1, clock, (_, _, _, _) =>
        {
            calls++;
            return Task.FromResult(response);
        });
        clock.AdvanceSeconds(60);
        for (int i = 0; i < 10; i++)
            Assert.Equal("127.0.0.1", policy.RefreshIfDue("127.0.0.1", 1, 8800, default));
        Assert.Equal(1, calls);
        clock.AdvanceSeconds(60);
        Assert.Equal("127.0.0.1", policy.RefreshIfDue("127.0.0.1", 1, 8800, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void LookupFailureRetainsCurrentAndCancellationPropagates()
    {
        var clock = new ManualClock();
        using var cancel = new CancellationTokenSource();
        int calls = 0;
        var policy = new RelayRefreshPolicy(SourceStream.Cloud, 1, clock, (_, _, _, token) =>
        {
            if (++calls == 1) throw new IOException("test");
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult("");
        });
        clock.AdvanceSeconds(60);
        Assert.Equal("127.0.0.1", policy.RefreshIfDue("127.0.0.1", 1, 8800, cancel.Token));
        Assert.Equal(1, calls);
        clock.AdvanceSeconds(60);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            policy.RefreshIfDue("127.0.0.1", 1, 8800, cancel.Token));
    }

    [Fact]
    public async Task DispatcherPrefersReachableAlternateUsesConfiguredPortAndSkipsInvalidDuplicates()
    {
        var result = new DispatchResult { code = 2000, data = [
            new() { ip = "127.0.0.1" }, new() { ip = "bad" }, new() { ip = "0.0.0.0" },
            new() { ip = "127.0.0.2" }, new() { ip = "127.0.0.2" }, new() { ip = "127.0.0.3" }
        ] };
        var calls = new List<string>();
        var next = await DispatchRelayServer.SelectReachableRelayAsync(result, 8801, "127.0.0.1",
            (ip, port, _) =>
            {
                Assert.Equal(8801, port);
                calls.Add(ip);
                return Task.FromResult(ip == "127.0.0.3");
            }, default);
        Assert.Equal("127.0.0.3", next);
        Assert.Equal(new[] { "127.0.0.2", "127.0.0.3" }, calls);
    }

    [Fact]
    public async Task NullDataNoAlternateAndCancelledProbeAreHandled()
    {
        Func<string, int, CancellationToken, Task<bool>> unexpected = (_, _, _) => throw new InvalidOperationException();
        Assert.Equal("", await DispatchRelayServer.SelectReachableRelayAsync(null, 8800, null, unexpected, default));
        Assert.Equal("", await DispatchRelayServer.SelectReachableRelayAsync(new DispatchResult { code = 2000 }, 8800, null, unexpected, default));
        var result = new DispatchResult { code = 2000, data = [new() { ip = "127.0.0.1" }] };
        Assert.Equal("", await DispatchRelayServer.SelectReachableRelayAsync(result, 8800, "127.0.0.1", unexpected, default));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DispatchRelayServer.SelectReachableRelayAsync(result, 8800, null, (_, _, _) =>
            {
                cancel.Cancel();
                return Task.FromResult(false);
            }, cancel.Token));
    }
}
