using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class DownloadMeterTests
{
    // 125_000 bytes per second = 1 Mbps.
    private const long OneMbpsSecond = 125_000;

    private static DateTimeOffset At(double seconds) => T.T0.AddSeconds(seconds);

    private static DownloadMeter Meter(int seconds, long mbps = 8)
    {
        var meter = new DownloadMeter();
        for (var i = 0; i < seconds; i++)
        {
            meter.Record(mbps * OneMbpsSecond, false, At(i));
        }

        return meter;
    }

    [Fact]
    public void Limited_and_unlimited_bytes_are_kept_apart()
    {
        var meter = new DownloadMeter();
        for (var second = 0; second < 5; second++)
        {
            meter.Record(8 * OneMbpsSecond, false, At(second));
            meter.Record(2 * OneMbpsSecond, true, At(second));
        }

        Assert.Equal(8 * T.M, meter.AverageBps(false, At(0), At(5)));
        Assert.Equal(2 * T.M, meter.AverageBps(true, At(0), At(5)));
        Assert.Equal((8 * T.M, 2 * T.M), (meter.RecentBps(false, At(5)), meter.RecentBps(true, At(5))));
    }

    [Fact]
    public void Recent_rate_covers_the_last_five_full_seconds()
    {
        var meter = Meter(10);
        meter.Record(100 * OneMbpsSecond, false, At(10.2)); // the running second

        Assert.Equal(8 * T.M, meter.RecentBps(false, At(10.9)));
        Assert.Equal((8 + 8 + 8 + 100) * T.M / 5, meter.RecentBps(false, At(12)));
        Assert.Equal(0, meter.RecentBps(false, At(20)));
    }

    [Fact]
    public void Recent_rate_does_not_start_before_the_given_second()
    {
        var history = new ByteHistory();
        history.Add(8 * OneMbpsSecond, At(8));
        history.Add(8 * OneMbpsSecond, At(9));

        Assert.Equal(8 * T.M * 2 / 5, history.RecentBps(At(10)));
        Assert.Equal(8 * T.M, history.RecentBps(At(10), At(8.7)));
        Assert.Equal(8 * T.M * 2 / 5, history.RecentBps(At(10), At(1)));
        Assert.Equal(0, history.RecentBps(At(10.5), At(10.1)));
    }

    [Fact]
    public void Average_covers_the_given_span()
    {
        var meter = Meter(10);

        Assert.Equal(8 * T.M, meter.AverageBps(false, At(0), At(10)));
        Assert.Equal(4 * T.M, meter.AverageBps(false, At(0), At(20)));
        Assert.Equal(0, meter.AverageBps(false, At(20), At(30)));
        Assert.Equal(0, meter.AverageBps(false, At(5), At(5)));
    }

    [Fact]
    public void Edge_buckets_count_in_proportion()
    {
        var meter = new DownloadMeter();
        meter.Record(8 * OneMbpsSecond, false, At(1));

        // Half of the second is inside a span of one second.
        Assert.Equal(4 * T.M, meter.AverageBps(false, At(1.5), At(2.5)));
        Assert.Equal(T.M, meter.AverageBps(false, At(-0.75), At(1.25)));
    }

    [Fact]
    public void Clock_jumping_back_folds_later_buckets_into_the_current_one()
    {
        var meter = new DownloadMeter();
        meter.Record(OneMbpsSecond, false, At(100));
        meter.Record(OneMbpsSecond, false, At(101));
        meter.Record(OneMbpsSecond, false, At(50));

        Assert.Equal(3 * T.M, meter.AverageBps(false, At(50), At(51)));
        Assert.Equal(0, meter.AverageBps(false, At(100), At(102)));
    }

    [Theory]
    [InlineData(10, 80)]
    [InlineData(60, 80)]
    [InlineData(300, 320)]
    public void History_is_kept_for_the_window_plus_a_margin(int window, int kept)
    {
        var meter = new DownloadMeter();
        meter.Configure(TimeSpan.FromSeconds(window));
        meter.Record(OneMbpsSecond, false, At(0));

        meter.Record(1, false, At(kept));
        Assert.Equal(T.M, meter.AverageBps(false, At(0), At(1)));

        meter.Record(1, false, At(kept + 1));
        Assert.Equal(0, meter.AverageBps(false, At(0), At(1)));
    }
}
