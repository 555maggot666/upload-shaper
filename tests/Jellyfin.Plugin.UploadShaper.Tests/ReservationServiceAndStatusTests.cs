using Xunit;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class ReservationServiceAndStatusTests
{
    private const string Url = "http://meter.test/upload";

    private static ReservationService Service(Action<PluginConfiguration>? configure = null, UploadMeter? meter = null)
    {
        var config = new PluginConfiguration();
        configure?.Invoke(config);
        var service = new ReservationService(NullLogger<ReservationService>.Instance, meter ?? new UploadMeter(), new DownloadMeter());
        service.ApplyConfiguration(config);
        return service;
    }

    [Theory]
    [InlineData(Url, Url)]
    [InlineData("  http://meter.test/upload ", Url)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Applying_the_configuration_sets_the_measurement_url(string? configured, string? expected)
    {
        var meter = new UploadMeter();
        Service(c => c.MeasurementUrl = configured!, meter);
        Assert.Equal(expected, meter.Url);
    }

    [Fact]
    public void Disabled_invalid_or_failing_configuration_stops_the_measurement()
    {
        var meter = new UploadMeter();
        var service = Service(c => c.MeasurementUrl = Url, meter);

        service.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = Url, Enabled = false });
        Assert.Null(meter.Url);

        service.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = Url });
        service.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = Url, GraceSeconds = -1 });
        Assert.Null(meter.Url);

        service.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = Url });
        service.ApplyConfiguration(null!);
        Assert.Null(meter.Url);
    }

    [Fact]
    public void Configured_window_is_used_for_the_average()
    {
        var meter = new UploadMeter();
        Service(c =>
        {
            c.MeasurementUrl = Url;
            c.AveragingWindowSeconds = 10;
        }, meter);

        meter.Record(Url, 10 * T.M, T.T0, T.T0);
        meter.Record(Url, 20 * T.M, T.T0.AddSeconds(30), T.T0.AddSeconds(30));

        Assert.Equal(20 * T.M, meter.Read(T.T0.AddSeconds(30)).AverageBps);
    }

    [Fact]
    public void Grant_and_release_are_logged_once_each()
    {
        var log = new ListLogger<ReservationService>();
        var service = new ReservationService(log, new UploadMeter(), new DownloadMeter(), () => T.T0);
        service.ApplyConfiguration(new PluginConfiguration { GraceSeconds = 0 });

        service.Acquire(T.Req(1, sourceMbps: 12));
        service.Acquire(T.Req(1, sourceMbps: 12));
        service.BeginRelease(T.Sess(1), null);
        service.Snapshot();

        Assert.Equal(
            new[]
            {
                "Upload Shaper: Stream limit granted: user user1, device device1, title item1, 10 Mbps (CappedAtHighest), 27 Mbps available at start",
                "Upload Shaper: Stream limit released (Stopped): user user1, device device1, title item1, 10 Mbps, 0 Mbps still reserved",
            },
            log.Entries.Select(e => e.Message));
    }

    [Fact]
    public void Unreadable_ids_of_unlimited_users_are_logged_as_a_warning()
    {
        var log = new ListLogger<ReservationService>();
        var service = new ReservationService(log, new UploadMeter(), new DownloadMeter());
        var id = Guid.NewGuid();

        service.ApplyConfiguration(new PluginConfiguration { UnlimitedDownloadUserIds = new[] { id.ToString("B"), "anna" } });

        var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.EndsWith(": anna", warning.Message);
        Assert.True(service.DownloadPolicy.IsUnlimited(id));
    }

    private static IEnumerable<(Guid, string, int?)> NoUsers() => Array.Empty<(Guid, string, int?)>();

    [Fact]
    public void Invalid_configuration_is_inactive_and_reports_errors()
    {
        var service = Service(c => c.UploadCapacityMbps = 0);
        Assert.False(service.Active);
        Assert.NotEmpty(service.ConfigErrors);
        Assert.Null(service.Acquire(T.Req(1)));
    }

    [Fact]
    public void Disabled_plugin_does_not_acquire()
    {
        var service = Service(c => c.Enabled = false);
        Assert.False(service.Active);
        Assert.Empty(service.ConfigErrors);
        Assert.Null(service.Acquire(T.Req(1)));
    }

    [Fact]
    public void Disabled_plugin_does_not_limit_downloads()
    {
        Assert.NotNull(Service().DownloadTarget());
        Assert.Null(Service(c => c.Enabled = false).DownloadTarget());
    }

    [Fact]
    public void Open_download_is_not_other_upload_within_exactly_the_measured_span()
    {
        var now = T.T0;
        var upload = new UploadMeter();
        var downloads = new DownloadMeter();
        var service = new ReservationService(NullLogger<ReservationService>.Instance, upload, downloads, () => now);
        service.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = Url });
        downloads.LimitedCount = 1;
        for (var second = 0; second < 10; second++)
        {
            downloads.Record(2_500_000, false, now); // 20 Mbps
            now = now.AddSeconds(1);
        }

        upload.Record(Url, 20 * T.M, now, now);

        // 27 minus the download minimum of 4 leaves room for the highest limit; counted as other upload only 7 would be free.
        Assert.Equal(10, service.Acquire(T.Req(1, sourceMbps: 12))!.Mbps());

        // The download ends after the sample: the measurement still contains all of it.
        downloads.LimitedCount = 0;
        now = now.AddSeconds(30);
        Assert.Equal(0, service.Snapshot()!.Usage.OtherBps);
    }

    [Theory]
    [InlineData(null, 19)]
    [InlineData(20, 7)] // the measurement contains the 8 Mbps
    [InlineData(2, 19)] // it does not yet
    public void Unlimited_download_lowers_what_streams_get_without_reserving_a_minimum(int? measuredMbps, long availableMbps)
    {
        var now = T.T0;
        var upload = new UploadMeter();
        var downloads = new DownloadMeter();
        var service = new ReservationService(NullLogger<ReservationService>.Instance, upload, downloads, () => now);
        service.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = Url });
        for (var second = 0; second < 10; second++)
        {
            downloads.Record(1_000_000, true, now); // 8 Mbps
            now = now.AddSeconds(1);
        }

        if (measuredMbps is { } measured)
        {
            upload.Record(Url, measured * T.M, now, now);
        }

        Assert.Equal(0, service.Snapshot()!.Usage.DownloadMinBps);
        Assert.Equal(availableMbps * T.M, service.Acquire(T.Req(1))!.Reservation!.AvailableAtStartBps);
    }

    [Fact]
    public void Invalid_configuration_after_valid_keeps_existing_reservations_but_stops_granting()
    {
        var service = Service();
        Assert.Equal(AcquireOutcome.Granted, service.Acquire(T.Req(1))!.Outcome);
        service.ApplyConfiguration(new PluginConfiguration { UploadCapacityMbps = -1 });
        Assert.Null(service.Acquire(T.Req(2)));
        Assert.Single(service.Snapshot()!.Reservations);
    }

    [Fact]
    public void Reconcile_releases_sessions_that_stopped_playing()
    {
        var time = new ManualTime();
        var service = new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter(), time.GetUtcNow, time);
        service.ApplyConfiguration(new PluginConfiguration { GraceSeconds = 0 });
        service.Acquire(T.Req(1));
        service.Confirm(T.Sess(1), null);
        service.Sweep(() => T.Playing());
        time.Advance(AllocatorSettings.MinOrphanGrace);
        Assert.Empty(service.Snapshot()!.Reservations);
    }

    [Fact]
    public void Becoming_inactive_and_resuming_are_logged_once_each()
    {
        var log = new ListLogger<ReservationService>();
        var time = new ManualTime();
        var service = new ReservationService(log, new UploadMeter(), new DownloadMeter(), time.GetUtcNow, time);
        service.ApplyConfiguration(new PluginConfiguration());
        service.Acquire(T.Req(1, sourceMbps: 12));
        service.Acquire(T.Req(2, sourceMbps: 4));
        service.Confirm(T.Sess(1), null);
        service.Confirm(T.Sess(1), null, time.GetUtcNow());
        time.Advance(TimeSpan.FromMinutes(10));
        service.Confirm(T.Sess(2), null);
        for (var i = 0; i < 2; i++)
        {
            service.Sweep(() => T.Paused(time.GetUtcNow(), (1, 1)).Concat(T.Playing((2, 1))).ToDictionary(p => p.Key, p => p.Value));
            service.Snapshot();
        }

        service.Confirm(T.Sess(1), null);
        service.Confirm(T.Sess(1), null);

        Assert.Equal(
            new[]
            {
                "Upload Shaper: Stream inactive after 10 min paused: user user1, device device1, title item1, 10 Mbps, 4 Mbps still reserved",
                "Upload Shaper: Stream resumed: user user1, device device1, title item1, 10 Mbps, 14 Mbps reserved in total",
            },
            log.Entries.Select(e => e.Message).Where(m => !m.StartsWith("Upload Shaper: Stream limit granted", StringComparison.Ordinal)));
        Assert.Equal(0, log.Count(LogLevel.Warning));
    }

    [Fact]
    public void An_inactive_plugin_takes_nothing_over_until_it_is_enabled()
    {
        var service = Service(c => c.Enabled = false);
        var lookups = 0;
        var stream = T.Stream(1) with { SourceBps = () => { lookups++; return 8 * T.M; } };

        service.Adopt(stream);
        service.Sweep(() => new Dictionary<SessionKey, PlayingStream> { [stream.Session] = stream });
        Assert.Empty(service.Snapshot()!.Reservations);
        Assert.Equal(0, lookups);

        service.ApplyConfiguration(new PluginConfiguration());
        service.Sweep(() => new Dictionary<SessionKey, PlayingStream> { [stream.Session] = stream });
        Assert.Equal(8 * T.M, Assert.Single(service.Snapshot()!.Reservations).ReservedBps);
    }

    [Fact]
    public void A_failing_source_lookup_reserves_the_highest_limit_and_warns_once()
    {
        var log = new ListLogger<ReservationService>();
        var service = new ReservationService(log, new UploadMeter(), new DownloadMeter());
        service.ApplyConfiguration(new PluginConfiguration());

        foreach (var n in new[] { 1, 2 })
        {
            service.Adopt(T.Stream(n) with { SourceBps = () => throw new InvalidOperationException("broken library") });
        }

        Assert.Equal(new[] { 10 * T.M, 10 * T.M }, service.Snapshot()!.Reservations.Select(t => t.ReservedBps));
        Assert.Contains("it is treated as unknown", Assert.Single(log.Entries, e => e.Level == LogLevel.Warning).Message);
        Assert.Null(service.RuntimeError);
    }

    [Fact]
    public void A_stream_without_a_limit_is_logged_with_an_unknown_limit()
    {
        var log = new ListLogger<ReservationService>();
        var time = new ManualTime();
        var service = new ReservationService(log, new UploadMeter(), new DownloadMeter(), time.GetUtcNow, time);
        service.ApplyConfiguration(new PluginConfiguration { GraceSeconds = 0 });

        service.Adopt(T.Stream(1));
        service.Adopt(T.Stream(1));
        service.Confirm(T.Sess(1), null, time.GetUtcNow());
        time.Advance(TimeSpan.FromMinutes(10));
        service.Snapshot();
        service.Confirm(T.Sess(1), null);
        service.BeginRelease(T.Sess(1), null);

        Assert.Equal(
            new[]
            {
                "Upload Shaper: Running stream taken over: user user1, device device1, title item1, limit unknown, 10 Mbps reserved, source bitrate unknown",
                "Upload Shaper: Stream inactive after 10 min paused: user user1, device device1, title item1, limit unknown, 0 Mbps still reserved",
                "Upload Shaper: Stream resumed: user user1, device device1, title item1, limit unknown, 10 Mbps reserved in total",
                "Upload Shaper: Stream limit released (Stopped): user user1, device device1, title item1, limit unknown, 0 Mbps still reserved",
            },
            log.Entries.Select(e => e.Message));
    }

    [Fact]
    public void Valid_to_valid_configuration_keeps_reservations_and_applies_new_settings()
    {
        var service = Service();
        service.Acquire(T.Req(1));
        service.ApplyConfiguration(new PluginConfiguration { UploadCapacityMbps = 50 });
        var snapshot = service.Snapshot()!;
        Assert.Single(snapshot.Reservations);
        Assert.Equal(50 * T.M, snapshot.Usage.CapacityBps);
        Assert.True(service.Active);
    }

    [Fact]
    public void Disabled_to_enabled_activates()
    {
        var service = Service(c => c.Enabled = false);
        Assert.False(service.Active);
        service.ApplyConfiguration(new PluginConfiguration());
        Assert.True(service.Active);
        Assert.Equal(AcquireOutcome.Granted, service.Acquire(T.Req(1))!.Outcome);
    }

    [Fact]
    public void Invalid_to_valid_activates_and_clears_errors()
    {
        var service = Service(c => c.UploadCapacityMbps = 0);
        Assert.False(service.Active);
        service.ApplyConfiguration(new PluginConfiguration());
        Assert.True(service.Active);
        Assert.Empty(service.ConfigErrors);
    }

    [Fact]
    public void Failing_configuration_sets_runtime_error_and_deactivates_until_a_valid_one_arrives()
    {
        var service = Service();
        service.ApplyConfiguration(null!);
        Assert.False(service.Active);
        Assert.NotNull(service.RuntimeError);
        Assert.Null(service.Acquire(T.Req(1)));

        service.ApplyConfiguration(new PluginConfiguration());
        Assert.Null(service.RuntimeError);
        Assert.True(service.Active);
    }

    [Fact]
    public void Sweep_failure_sets_runtime_error_and_a_successful_sweep_clears_it()
    {
        var service = Service();
        service.Sweep(() => throw new InvalidOperationException("broken"));
        Assert.Contains("broken", service.RuntimeError);
        Assert.True(service.Active);

        service.Sweep(() => T.Playing());
        Assert.Null(service.RuntimeError);
    }

    [Fact]
    public void Successful_sweep_does_not_clear_an_initialization_failure()
    {
        var service = Service();
        service.ReportInitializationFailure("Plugin instance is missing");
        service.Sweep(() => T.Playing());
        Assert.Equal("Plugin instance is missing", service.RuntimeError);
    }

    [Fact]
    public void Repeated_identical_sweep_failures_are_logged_once()
    {
        var log = new ListLogger<ReservationService>();
        var service = new ReservationService(log, new UploadMeter(), new DownloadMeter());
        service.ApplyConfiguration(new PluginConfiguration());
        for (var i = 0; i < 5; i++)
        {
            service.Sweep(() => throw new InvalidOperationException("broken"));
        }

        Assert.Equal(1, log.Count(LogLevel.Warning));
    }

    [Fact]
    public void Log_throttle_lets_the_same_key_through_once_per_minute()
    {
        var now = T.T0;
        var throttle = new LogThrottle(() => now);
        Assert.True(throttle.ShouldLog("a"));
        Assert.False(throttle.ShouldLog("a"));
        Assert.True(throttle.ShouldLog("b"));
        now += TimeSpan.FromSeconds(59);
        Assert.False(throttle.ShouldLog("a"));
        now += TimeSpan.FromSeconds(1);
        Assert.True(throttle.ShouldLog("a"));
    }

    [Fact]
    public void Log_throttle_does_not_stay_silent_after_the_clock_jumps_back()
    {
        var now = T.T0;
        var throttle = new LogThrottle(() => now);
        Assert.True(throttle.ShouldLog("a"));
        now -= TimeSpan.FromHours(1);
        Assert.True(throttle.ShouldLog("a"));
        Assert.False(throttle.ShouldLog("a"));
    }

    [Fact]
    public void Status_shows_streams_and_release_countdown()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 3));
        service.Confirm(T.Sess(1), null);
        var playing = BuildStatus(service);
        var playingStream = Assert.Single(playing.Streams);
        Assert.Null(playingStream.ReleasingInSeconds);
        Assert.Equal("Active", playingStream.State);
        Assert.Equal(3, playing.Upload!.StreamsMbps);
        Assert.Equal(24, playing.Upload.AvailableMbps);
        Assert.Equal(30, playing.Upload.CapacityMbps);
        Assert.Equal(10, playing.HighestLimitMbps);

        service.BeginRelease(T.Sess(1), null);
        var releasing = Assert.Single(BuildStatus(service).Streams);
        Assert.InRange(releasing.ReleasingInSeconds!.Value, 25, 30);
        Assert.Equal("Releasing", releasing.State);
        Assert.Equal(4, releasing.LimitMbps);
        Assert.Equal(3, releasing.ReservedMbps);
    }

    [Fact]
    public void Status_of_pending_stream_has_state_pending_and_no_countdown()
    {
        var service = Service();
        service.Acquire(T.Req(1));
        var stream = Assert.Single(BuildStatus(service).Streams);
        Assert.Equal("Pending", stream.State);
        Assert.Null(stream.ReleasingInSeconds);
    }

    [Fact]
    public void Status_is_active_for_valid_enabled_config_and_inactive_otherwise()
    {
        var healthy = BuildStatus(Service());
        Assert.True(healthy.Active);
        Assert.True(healthy.Enabled);
        Assert.Null(healthy.RuntimeError);

        var disabled = BuildStatus(Service(c => c.Enabled = false));
        Assert.False(disabled.Active);
        Assert.False(disabled.Enabled);
        Assert.Null(disabled.RuntimeError);

        var invalid = BuildStatus(Service(c => c.UploadCapacityMbps = 0));
        Assert.False(invalid.Active);
        Assert.NotEmpty(invalid.ConfigErrors);
    }

    [Fact]
    public void Status_without_applied_configuration_is_inactive_with_runtime_error_not_healthy_defaults()
    {
        var status = BuildStatus(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()));
        Assert.False(status.Active);
        Assert.False(status.Enabled);
        Assert.NotNull(status.RuntimeError);
        Assert.Equal(0, status.HighestLimitMbps);
        Assert.Null(status.Upload);
        Assert.Empty(status.Streams);
    }

    [Fact]
    public void Status_reports_initialization_failure_as_runtime_error()
    {
        var service = new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter());
        service.ReportInitializationFailure("Plugin instance is missing");
        var status = BuildStatus(service);
        Assert.False(status.Active);
        Assert.Equal("Plugin instance is missing", status.RuntimeError);
    }

    [Fact]
    public void Status_warns_when_jellyfin_limits_are_below_the_highest_stream_limit()
    {
        var service = Service();
        var users = new (string Name, int? Limit)[] { ("anna", 5_000_000), ("ben", null), ("cleo", 0), ("dan", 10_000_000), ("eve", 8_500_000) }
            .Select(u => (Guid.NewGuid(), u.Name, u.Limit));
        var status = BuildStatus(service, 8_000_000, users);
        Assert.Equal(
            new[] { ("Global", (string?)null, 8d), ("User", "anna", 5d), ("User", "eve", 8.5d) },
            status.Warnings.Select(w => (w.Kind, w.Name, w.LimitMbps)).ToArray());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(0, true)]
    [InlineData(10_000_000, false)]
    [InlineData(20_000_000, false)]
    public void A_low_global_limit_only_matters_to_users_without_their_own(int? userLimit, bool warns)
    {
        var users = new (Guid, string, int?)[] { (Guid.NewGuid(), "anna", userLimit), (Guid.NewGuid(), "ben", 12_000_000) };
        var status = BuildStatus(Service(), 4_000_000, users);
        Assert.Equal(warns ? new[] { "Global" } : Array.Empty<string>(), status.Warnings.Select(w => w.Kind).ToArray());
    }

    [Fact]
    public void Status_without_limits_has_no_warnings()
    {
        var status = BuildStatus(Service(), 0, NoUsers());
        Assert.Empty(status.Warnings);
    }

    [Fact]
    public void Status_of_invalid_config_lists_errors_and_uses_raw_values_for_the_highest_limit()
    {
        var service = Service(c =>
        {
            c.UploadCapacityMbps = 0;
            c.LimitsMbps = new double[] { 6, 12 };
        });
        var status = BuildStatus(service, 8_000_000, new (Guid, string, int?)[] { (Guid.NewGuid(), "anna", null) });
        Assert.NotEmpty(status.ConfigErrors);
        Assert.Empty(status.Streams);
        Assert.Equal(12, status.HighestLimitMbps);
        Assert.Single(status.Warnings);
    }

    [Fact]
    public void A_failing_calculation_does_not_break_the_status()
    {
        var broken = false;
        var log = new ListLogger<ReservationService>();
        var meter = new DownloadMeter();
        var service = new ReservationService(
            log,
            new UploadMeter(),
            meter,
            () => broken ? throw new InvalidOperationException("broken clock") : DateTimeOffset.UtcNow);
        service.ApplyConfiguration(new PluginConfiguration());
        using var throttle = new DownloadThrottle(service, meter, NullLogger<DownloadThrottle>.Instance);
        using var download = throttle.Open(Guid.NewGuid());
        StatusResponse Status() => UploadShaperController.BuildStatus(
            service, 0, NoUsers(), _ => null, Array.Empty<PlaybackSession>(), DateTimeOffset.UtcNow, throttle.Status());
        broken = true;

        var failed = Status();
        Status();

        Assert.Null(failed.Upload);
        Assert.Equal("Could not calculate the upload use: broken clock", failed.RuntimeError);
        Assert.True(failed.Downloads!.Failing);
        Assert.Null(Assert.Single(failed.Downloads.Items).BudgetMbps);
        // Once, not on every refresh of the page.
        Assert.Equal(1, log.Count(LogLevel.Warning));

        broken = false;
        var healed = Status();
        Assert.NotNull(healed.Upload);
        Assert.Null(healed.RuntimeError);
    }

    private static StatusResponse BuildStatus(ReservationService service) => BuildStatus(service, 0, NoUsers());

    private static StatusResponse BuildStatus(ReservationService service, int globalLimitBps, IEnumerable<(Guid, string, int?)> users) =>
        UploadShaperController.BuildStatus(service, globalLimitBps, users, _ => null, Array.Empty<PlaybackSession>(), DateTimeOffset.UtcNow);
}
