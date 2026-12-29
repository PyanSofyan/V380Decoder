using System.Diagnostics;
using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class MjpegLifecycleTests
{
    [Theory]
    [InlineData(null, 5)]
    [InlineData("", 5)]
    [InlineData("5", 5)]
    [InlineData("30", 30)]
    [InlineData("0", 0)]
    [InlineData("-1", 5)]
    [InlineData("3601", 5)]
    [InlineData("garbage", 5)]
    public void IdleTimeoutUsesSafeDefaultAndAcceptsZero(string input, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), SnapshotManager.ParseMjpegIdleTimeout(input));

    [Fact]
    public void LastSubscriberSchedulesStopAndStaleTimerCannotStopANewViewer()
    {
        var clock = new ManualClock();
        using var snapshots = new SnapshotManager(new FFmpegInstallation("unused", true, true, false), TimeSpan.FromSeconds(5), clock);
        Assert.False(snapshots.IsMjpegActive);
        Action<byte[]> callback = _ => { };
        using var first = snapshots.Subscribe(callback);
        using var second = snapshots.Subscribe(callback);
        Assert.True(snapshots.IsMjpegActive);
        Assert.Equal(2, snapshots.MjpegSubscriberCount);

        first.Dispose();
        first.Dispose(); // an identical callback's other lease must survive
        Assert.Equal(1, snapshots.MjpegSubscriberCount);
        Assert.Empty(clock.Timers);
        second.Dispose();
        Assert.True(snapshots.IsMjpegActive);
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(clock.Timers).Due);

        using var third = snapshots.Subscribe(callback);
        Assert.True(clock.Timers[0].Disposed);
        clock.Timers[0].FireEvenIfDisposed(); // a callback may already be queued
        Assert.True(snapshots.IsMjpegActive);
        third.Dispose();
        Assert.Equal(2, clock.Timers.Count);
        clock.Timers[0].FireEvenIfDisposed();
        Assert.True(snapshots.IsMjpegActive);
        clock.Timers[1].FireEvenIfDisposed();
        Assert.False(snapshots.IsMjpegActive);
        Assert.Equal(0, snapshots.MjpegSubscriberCount);
    }

    [Fact]
    public void ZeroGraceAndDisposalReleaseLeasesWithoutLeavingTimers()
    {
        var clock = new ManualClock();
        using var snapshots = new SnapshotManager(new FFmpegInstallation("unused", true, true, false), TimeSpan.Zero, clock);
        using var viewer = snapshots.Subscribe(_ => { });
        Assert.True(snapshots.IsMjpegActive);
        viewer.Dispose();
        Assert.False(snapshots.IsMjpegActive);
        Assert.Empty(clock.Timers);
        using var next = snapshots.Subscribe(_ => { });
        snapshots.Dispose();
        Assert.False(snapshots.IsMjpegActive);
        Assert.Equal(0, snapshots.MjpegSubscriberCount);
        Assert.Throws<ObjectDisposedException>(() => snapshots.Subscribe(_ => { }));
    }

    [Fact]
    public async Task RealMjpegIsSharedAndStopsEvenWithoutMoreCameraFrames()
    {
        var clock = new ManualClock();
        using var snapshots = new SnapshotManager(FFmpegResolver.Current, TimeSpan.FromSeconds(5), clock);
        byte[] hevc = VideoPayloadDecoderTests.BuildHevcAccessUnit();
        snapshots.UpdateFrame(hevc, 64, 64, true, VideoCodec.H265);
        Assert.False(snapshots.IsMjpegActive);
        Assert.Equal(0, snapshots.MjpegProcessId);
        Assert.NotNull(await snapshots.GetSnapshotAsync()); // independent, one-shot snapshot
        Assert.Equal(0, snapshots.MjpegProcessId);

        var firstFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = snapshots.Subscribe(jpeg => firstFrame.TrySetResult(jpeg));
        using var second = snapshots.Subscribe(jpeg => secondFrame.TrySetResult(jpeg));
        Task<byte[]> snapshotDuringStartup = snapshots.GetSnapshotAsync(timeoutMs: 10000);
        for (int i = 0; i < 160 && !(firstFrame.Task.IsCompleted && secondFrame.Task.IsCompleted); i++)
        {
            snapshots.UpdateFrame(hevc, 64, 64, true, VideoCodec.H265);
            await Task.Delay(20);
        }
        byte[] a = await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        byte[] b = await secondFrame.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(SnapshotManager.IsJpeg(a));
        Assert.True(SnapshotManager.IsJpeg(b));
        Assert.True(SnapshotManager.IsJpeg(await snapshotDuringStartup));
        int pid = snapshots.MjpegProcessId;
        Assert.True(pid > 0);
        using var process = Process.GetProcessById(pid);
        first.Dispose();
        Assert.Equal(pid, snapshots.MjpegProcessId);
        second.Dispose();
        Assert.Equal(pid, snapshots.MjpegProcessId);
        clock.Timers.Single().FireEvenIfDisposed();
        // No further UpdateFrame: the idle timeout itself must wake the worker.
        await WaitUntilAsync(() => snapshots.MjpegProcessId == 0);
        Assert.True(process.HasExited);
        Assert.False(snapshots.IsMjpegActive);

        using var again = snapshots.Subscribe(_ => { });
        Assert.True(snapshots.IsMjpegActive);
        snapshots.UpdateFrame(hevc, 64, 64, true, VideoCodec.H265);
        await WaitUntilAsync(() => snapshots.MjpegProcessId != 0);
        Assert.NotEqual(pid, snapshots.MjpegProcessId);
        snapshots.ResetStream();
        await WaitUntilAsync(() => snapshots.MjpegProcessId == 0);
        Assert.True(snapshots.IsMjpegActive); // viewers remain subscribed through reconnect
    }

    internal static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private sealed class ManualClock : TimeProvider
    {
        internal List<ManualTimer> Timers { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new ManualTimer(callback, state, dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object state, TimeSpan due) : ITimer
    {
        internal TimeSpan Due => due;
        internal bool Disposed { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        internal void FireEvenIfDisposed() => callback(state);
    }
}
