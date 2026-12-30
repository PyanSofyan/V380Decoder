using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspAudioClockHistoryTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const ulong Epoch = 1_700_000_000_000;

    private static string[] Rows(RtspAudioClockHistory history) =>
        history.Describe().Split(" history=")[1].Split(';');

    [Fact]
    public void KeepsOnlyLast32ObservationsInChronologicalOrder()
    {
        var history = new RtspAudioClockHistory();
        for (int i = 0; i < 40; i++)
            history.Add(Epoch + (ulong)(i * 20), i * 20 * Ms, (uint)(300 + i),
                (300 + i) * 1250L, 0, 0, true, CameraClockReason.None);

        Assert.Equal(32, history.Count);
        Assert.StartsWith("count=32 columns=", history.Describe());
        string[] rows = Rows(history);
        Assert.Equal(32, rows.Length);
        Assert.Equal(Enumerable.Range(308, 32), rows.Select(row => int.Parse(row.Split(',')[0])));
        Assert.Equal("308,38.5,20,20,0,0,camera,None", rows[0]);
        Assert.Equal("339,42.375,20,20,0,0,camera,None", rows[^1]);
        Assert.DoesNotContain(Epoch.ToString(), history.Describe());
    }

    [Fact]
    public void UnknownZeroOutOfRangeAndBackwardTimestampsAreNotFabricated()
    {
        var history = new RtspAudioClockHistory();
        void Add(ulong? source, long receipt) =>
            history.Add(source, receipt * Ms, 505, 631250, 0, null,
                false, CameraClockReason.None);

        Add(Epoch, 0);
        Add(Epoch - 2, 1);
        Add(0, 2);
        Add(null, 3);
        Add(Epoch, 4);
        Add(ulong.MaxValue, 5);
        var rows = Rows(history);
        Assert.Equal("505,63.125,na,na,0,na,receipt,None", rows[0]);
        Assert.Equal("505,63.125,-2,1,0,na,receipt,None", rows[1]);
        for (int i = 2; i < rows.Length; i++)
            Assert.Equal("505,63.125,na,1,0,na,receipt,None", rows[i]);
        Assert.DoesNotContain(ulong.MaxValue.ToString(), history.Describe());

        history.Clear();
        Assert.Equal(0, history.Count);
        Add(Epoch + 100, 100);
        Assert.Equal("505,63.125,na,na,0,na,receipt,None", Assert.Single(Rows(history)));
    }
}
