using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class UploadMeterTests
{
    private const string Url = "http://meter.test/upload";
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private static DateTimeOffset At(int seconds) => T.T0.AddSeconds(seconds);

    private static UploadMeter Meter(int windowSeconds = 60)
    {
        var meter = new UploadMeter();
        meter.Configure(Url, TimeSpan.FromSeconds(windowSeconds));
        return meter;
    }

    private static void Record(UploadMeter meter, long mbps, int second) =>
        meter.Record(Url, mbps * T.M, At(second), At(second));

    [Fact]
    public void Without_url_the_meter_is_not_configured()
    {
        var meter = new UploadMeter();
        meter.Record(Url, T.M, At(0), At(0));

        Assert.Null(meter.Url);
        Assert.Equal(new UploadReading(MeasurementState.NotConfigured, null, null, null), meter.Read(At(0)));
    }

    [Fact]
    public void Configured_meter_waits_for_the_first_sample()
    {
        Assert.Equal(new UploadReading(MeasurementState.Waiting, null, null, null), Meter().Read(At(0)));
    }

    [Fact]
    public void Average_is_the_mean_of_all_samples_in_the_window()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        Record(meter, 20, 10);
        Record(meter, 21, 20);

        Assert.Equal(new UploadReading(MeasurementState.Valid, new(17 * T.M, At(-10), At(20)), 21 * T.M, At(20)), meter.Read(At(20)));
    }

    [Fact]
    public void Span_starts_one_poll_interval_before_the_oldest_sample_in_the_average()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        Record(meter, 20, 30);

        Assert.Equal(new MeasuredUpload(15 * T.M, At(-10), At(30)), meter.Read(At(60)).Average);
        Assert.Equal(new MeasuredUpload(20 * T.M, At(20), At(30)), meter.Read(At(61)).Average);
    }

    [Fact]
    public void Repeated_timestamp_counts_once()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.Record(Url, 40 * T.M, At(0), At(10));
        Record(meter, 20, 20);

        Assert.Equal(15 * T.M, meter.Read(At(20)).AverageBps);
    }

    [Fact]
    public void Sample_leaves_the_average_after_the_window()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        Record(meter, 20, 30);

        Assert.Equal(15 * T.M, meter.Read(At(60)).AverageBps);
        Assert.Equal(20 * T.M, meter.Read(At(61)).AverageBps);
    }

    [Fact]
    public void Short_window_falls_back_to_the_last_valid_sample()
    {
        var meter = Meter(windowSeconds: 20);
        Record(meter, 5, 0);
        Record(meter, 12, 1);

        var reading = meter.Read(At(41));

        Assert.Equal(MeasurementState.Valid, reading.State);
        Assert.Equal(new MeasuredUpload(12 * T.M, At(-9), At(1)), reading.Average);
    }

    [Fact]
    public void Sample_is_valid_at_60_seconds_and_stale_at_61()
    {
        var meter = Meter();
        Record(meter, 10, 0);

        Assert.Equal(MeasurementState.Valid, meter.Read(At(60)).State);
        Assert.Equal(new UploadReading(MeasurementState.Stale, null, 10 * T.M, At(0)), meter.Read(At(61)));
    }

    [Fact]
    public void Unreachable_is_tolerated_until_the_last_sample_is_too_old()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.RecordFailure(Url, MeasurementState.Unreachable);

        Assert.Equal(10 * T.M, meter.Read(At(60)).AverageBps);
        Assert.Equal(MeasurementState.Unreachable, meter.Read(At(61)).State);
    }

    [Fact]
    public void Unreachable_without_any_sample_is_reported_at_once()
    {
        var meter = Meter();
        meter.RecordFailure(Url, MeasurementState.Unreachable);

        Assert.Equal(MeasurementState.Unreachable, meter.Read(At(0)).State);
    }

    [Fact]
    public void Invalid_response_invalidates_at_once()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.RecordFailure(Url, MeasurementState.InvalidResponse);

        var reading = meter.Read(At(1));

        Assert.Equal(MeasurementState.InvalidResponse, reading.State);
        Assert.Null(reading.AverageBps);
    }

    [Fact]
    public void Usable_answer_with_the_same_timestamp_clears_the_error()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.RecordFailure(Url, MeasurementState.InvalidResponse);
        meter.Record(Url, 10 * T.M, At(0), At(10));

        Assert.Equal(MeasurementState.Valid, meter.Read(At(10)).State);
    }

    [Fact]
    public void Later_timeout_does_not_hide_unusable_data()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.RecordFailure(Url, MeasurementState.InvalidResponse); // t=10
        meter.RecordFailure(Url, MeasurementState.Unreachable);     // t=20

        var reading = meter.Read(At(20));

        Assert.Equal(MeasurementState.InvalidResponse, reading.State);
        Assert.Null(reading.AverageBps);
    }

    [Fact]
    public void Timestamp_jumping_back_starts_over()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        Record(meter, 30, 10);
        meter.Record(Url, 20 * T.M, At(5), At(20));

        Assert.Equal(new UploadReading(MeasurementState.Valid, new(20 * T.M, At(-5), At(5)), 20 * T.M, At(5)), meter.Read(At(20)));

        meter.Record(Url, 40 * T.M, At(25), At(25));

        Assert.Equal(30 * T.M, meter.Read(At(25)).AverageBps);
    }

    [Fact]
    public void Future_timestamp_ages_from_the_time_of_receipt()
    {
        var meter = Meter();
        meter.Record(Url, 10 * T.M, At(60), At(0));
        meter.Record(Url, 10 * T.M, At(60), At(30)); // repeated: does not renew

        Assert.Equal(At(0), meter.Read(At(30)).LatestAt);
        Assert.Equal(MeasurementState.Valid, meter.Read(At(60)).State);
        Assert.Equal(MeasurementState.Stale, meter.Read(At(61)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Host_clock_jumping_back_does_not_keep_a_sample_valid(bool recordAfterJump)
    {
        var meter = Meter();
        Record(meter, 10, 3600);
        if (recordAfterJump)
        {
            meter.Record(Url, 10 * T.M, At(3600), At(0)); // repeated value, first call after the jump
        }
        else
        {
            Assert.Equal(At(0), meter.Read(At(0)).LatestAt);
        }

        Assert.Equal(MeasurementState.Valid, meter.Read(At(60)).State);
        Assert.Equal(MeasurementState.Stale, meter.Read(At(61)).State);
    }

    [Fact]
    public void Future_timestamp_leaves_the_average_after_the_window()
    {
        var meter = Meter();
        meter.Record(Url, 10 * T.M, At(50), At(0));
        meter.Record(Url, 20 * T.M, At(70), At(30));

        Assert.Equal(15 * T.M, meter.Read(At(60)).AverageBps);
        Assert.Equal(20 * T.M, meter.Read(At(61)).AverageBps);
    }

    [Fact]
    public void Same_url_keeps_samples_and_errors()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.Configure(Url, Window);

        Assert.Equal(10 * T.M, meter.Read(At(0)).AverageBps);

        meter.RecordFailure(Url, MeasurementState.InvalidResponse);
        meter.Configure(Url, TimeSpan.FromSeconds(120));

        Assert.Equal(MeasurementState.InvalidResponse, meter.Read(At(0)).State);
    }

    [Fact]
    public void Url_change_drops_samples_errors_and_late_answers()
    {
        var meter = Meter();
        Record(meter, 10, 0);
        meter.RecordFailure(Url, MeasurementState.InvalidResponse);
        meter.Configure("http://other.test/upload", Window);

        Record(meter, 20, 5);
        meter.RecordFailure(Url, MeasurementState.Unreachable);

        Assert.Equal(new UploadReading(MeasurementState.Waiting, null, null, null), meter.Read(At(5)));
    }
}
