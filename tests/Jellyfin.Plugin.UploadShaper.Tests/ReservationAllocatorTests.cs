using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;
using static Jellyfin.Plugin.UploadShaper.Tests.T;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>Allocation with 30 Mbps capacity, 3 Mbps reserve and limits 10/6/4 unless stated otherwise.</summary>
public class ReservationAllocatorTests
{
    private static long? Bps(double? mbps) => (long?)(mbps * M);

    private static AcquireResult Grant(ReservationAllocator a, int session, double? sourceMbps, double? measuredMbps, DateTimeOffset now) =>
        a.Acquire(Req(session) with { SourceBps = Bps(sourceMbps) }, Bps(measuredMbps), now);

    private static void AssertGrant(AcquireResult result, long limitMbps, LimitReason reason, double availableMbps)
    {
        Assert.Equal(AcquireOutcome.Granted, result.Outcome);
        Assert.Equal(limitMbps, result.Mbps());
        Assert.Equal(reason, result.Reservation!.Reason);
        Assert.Equal(Bps(availableMbps), result.Reservation.AvailableAtStartBps);
    }

    [Fact]
    public void Idle_streams_one_after_another_all_within_the_window()
    {
        var a = new ReservationAllocator(Settings());

        AssertGrant(Grant(a, 1, 12, 0, T0), 10, LimitReason.CappedAtHighest, 27);
        AssertGrant(Grant(a, 2, 8, 0, T0), 10, LimitReason.FitsSource, 17);
        AssertGrant(Grant(a, 3, 5, 0, T0), 6, LimitReason.FitsSource, 9);
        AssertGrant(Grant(a, 4, 12, 0, T0), 4, LimitReason.LimitedByAvailable, 4);
        AssertGrant(Grant(a, 5, 3, 0, T0), 4, LimitReason.MinimumApplied, 0);

        Assert.Equal(30 * M, a.Snapshot(0, T0).Usage.UsedBps);
    }

    [Theory]
    [InlineData(19.7, 3.0, 4, LimitReason.FitsSource, 7.3)]
    [InlineData(19.7, 5.0, 6, LimitReason.FitsSource, 7.3)]
    [InlineData(19.7, 7.0, 10, LimitReason.FitsSource, 7.3)]
    [InlineData(19.7, 12.0, 6, LimitReason.LimitedByAvailable, 7.3)]
    [InlineData(19.7, null, 6, LimitReason.BitrateUnknown, 7.3)]
    [InlineData(25.0, 1.0, 4, LimitReason.FitsSource, 2.0)]
    [InlineData(25.0, 2.0, 4, LimitReason.FitsSource, 2.0)]
    [InlineData(25.0, 3.0, 4, LimitReason.MinimumApplied, 2.0)]
    [InlineData(25.0, 5.0, 4, LimitReason.MinimumApplied, 2.0)]
    [InlineData(25.0, 7.0, 4, LimitReason.MinimumApplied, 2.0)]
    [InlineData(25.0, 12.0, 4, LimitReason.MinimumApplied, 2.0)]
    [InlineData(25.0, null, 4, LimitReason.MinimumApplied, 2.0)]
    public void Measured_upload_with_no_active_stream(double measured, double? source, long limit, LimitReason reason, double available) =>
        AssertGrant(Grant(new ReservationAllocator(Settings()), 1, source, measured, T0), limit, reason, available);

    [Fact]
    public void Stream_older_than_the_window_is_covered_by_the_measurement()
    {
        var a = new ReservationAllocator(Settings());
        AssertGrant(Grant(a, 1, 12, null, T0), 10, LimitReason.CappedAtHighest, 27);
        a.Confirm(Sess(1), null, T0);

        AssertGrant(Grant(a, 2, 12, 18, T0.AddSeconds(61)), 6, LimitReason.LimitedByAvailable, 9);
    }

    [Fact]
    public void Second_start_counts_the_first_stream_on_top_of_foreign_upload()
    {
        var a = new ReservationAllocator(Settings());
        AssertGrant(Grant(a, 1, 12, 15, T0), 10, LimitReason.CappedAtHighest, 12);

        var usage = a.Snapshot(15 * M, T0).Usage;
        Assert.Equal((10 * M, 15 * M, 2 * M), (usage.ReservedBps, usage.OtherBps, usage.AvailableBps));

        AssertGrant(Grant(a, 2, 12, 15, T0), 4, LimitReason.MinimumApplied, 2);
    }

    [Fact]
    public void Without_measurement_only_reservations_count()
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 12, null, T0);

        AssertGrant(Grant(a, 2, 12, null, T0), 10, LimitReason.CappedAtHighest, 17);
    }

    [Fact]
    public void Pending_stream_that_never_played_is_not_part_of_the_measurement()
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 12, 0, T0);

        var usage = a.Snapshot(10 * M, T0.AddSeconds(60)).Usage;
        Assert.Equal((10 * M, 7 * M), (usage.OtherBps, usage.AvailableBps));

        // Replaced without ever playing: nothing to subtract afterwards either.
        a.Acquire(Req(1, item: 2), T0.AddSeconds(60));
        Assert.Equal(10 * M, a.Snapshot(10 * M, T0.AddSeconds(90)).Usage.OtherBps);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(30)]
    [InlineData(90)]
    public void Next_episode_gets_the_highest_limit_again(int delaySeconds) =>
        AssertLimitAfterAStreamEnded(session: 1, delaySeconds, Grace);

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void Another_user_gets_the_freed_upload_right_after_the_release(int graceSeconds) =>
        AssertLimitAfterAStreamEnded(session: 2, graceSeconds, TimeSpan.FromSeconds(graceSeconds));

    // 10 Mbps of foreign upload all the time, plus a 10 Mbps stream from 0 to 95 s.
    // The source reports the average of the last 10 s every 10 s; the next request comes delaySeconds after the stop.
    private static void AssertLimitAfterAStreamEnded(int session, int delaySeconds, TimeSpan grace)
    {
        const int stop = 95;
        const string url = "http://meter.test/upload";
        var meter = new UploadMeter();
        meter.Configure(url, TimeSpan.FromSeconds(60));
        var a = new ReservationAllocator(Settings(grace: grace));
        var next = -60;

        MeasuredUpload Read(int second)
        {
            for (; next <= second; next += 10)
            {
                var played = Math.Clamp(Math.Min(next, stop) - Math.Max(next - 10, 0), 0, 10);
                meter.Record(url, (10 * M) + (10 * M * played / 10), T0.AddSeconds(next), T0.AddSeconds(next));
            }

            return meter.Read(T0.AddSeconds(second)).Average!;
        }

        Assert.Equal(10, a.Acquire(Req(1), Read(0), default, T0).Mbps());
        a.Confirm(Sess(1), null, T0);
        var stoppedAt = T0.AddSeconds(stop);
        Read(stop);
        a.BeginRelease(Sess(1), Item(1), stoppedAt);

        var now = stoppedAt.AddSeconds(delaySeconds);
        var result = a.Acquire(Req(session, item: 2), Read(stop + delaySeconds), default, now);

        Assert.Equal(AcquireOutcome.Granted, result.Outcome);
        Assert.Equal(10, result.Mbps());
        Assert.InRange(result.Reservation!.AvailableAtStartBps, (17 * M) - 10, (17 * M) + 10);
    }

    [Fact]
    public void Stopped_stream_counts_only_until_the_stop()
    {
        var a = new ReservationAllocator(Settings(grace: TimeSpan.FromSeconds(90)));
        Grant(a, 1, 12, null, T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), null, T0.AddSeconds(60));
        a.BeginRelease(Sess(1), null, T0.AddSeconds(80)); // a second stop does not move the end

        // [30, 90] contains the stream for half the time: 8 other + 5.
        var usage = a.Snapshot(13 * M, T0.AddSeconds(90)).Usage;
        Assert.Equal((10 * M, 8 * M), (usage.ReservedBps, usage.OtherBps));

        // Still the same once the grace period removed the reservation.
        var later = a.Snapshot(Measured(13 * M, T0.AddSeconds(90)), default, T0.AddSeconds(150)).Usage;
        Assert.Equal((0, 8 * M), (later.ReservedBps, later.OtherBps));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stream_that_continues_after_a_stop_counts_until_now(bool reused)
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 12, null, T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), null, T0.AddSeconds(10));
        if (reused)
        {
            a.Acquire(Req(1), T0.AddSeconds(20));
        }

        a.Confirm(Sess(1), null, T0.AddSeconds(20));

        // Measured 0 to 60 s: played 10 s before the stop and 40 s after the restart, the pause does not count.
        Assert.Equal((18 * M) - (10 * M * 50 / 60), a.Snapshot(18 * M, T0.AddSeconds(60)).Usage.OtherBps);
        var later = a.Snapshot(18 * M, T0.AddSeconds(90));
        Assert.Equal(8 * M, later.Usage.OtherBps);
        Assert.Equal(T0, Assert.Single(later.Reservations).Since);
    }

    [Fact]
    public void Stream_requested_again_but_never_started_counts_only_until_the_stop()
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 12, null, T0);
        a.Confirm(Sess(1), null, T0);
        a.BeginRelease(Sess(1), null, T0.AddSeconds(10));
        a.Acquire(Req(1), T0.AddSeconds(20));

        // 10 of the measured 60 s.
        Assert.Equal(16_333_333, a.Snapshot(18 * M, T0.AddSeconds(60)).Usage.OtherBps);
        Assert.Equal(18 * M, a.Snapshot(18 * M, T0.AddSeconds(90)).Usage.OtherBps);

        // The new request expired 120 s after it was made.
        var expired = a.Snapshot(18 * M, T0.AddSeconds(140));
        Assert.Empty(expired.Reservations);
        Assert.Equal(18 * M, expired.Usage.OtherBps);
    }

    [Fact]
    public void Finished_download_is_not_other_upload_and_other_is_never_negative()
    {
        var a = new ReservationAllocator(Settings());

        var finished = a.Snapshot(Measured(10 * M, T0), new DownloadLoad(10 * M, 0), T0).Usage;
        Assert.Equal((0, 27 * M), (finished.OtherBps, finished.AvailableBps));

        var tooMuch = a.Snapshot(Measured(10 * M, T0), new DownloadLoad(12 * M, 0), T0).Usage;
        Assert.Equal(0, tooMuch.OtherBps);
    }

    [Theory]
    [InlineData(null, 0, 8, 0, 8)] // no measurement: the current rate
    [InlineData(15, 0, 8, 8, 15)] // the measurement contains it: counted once, not twice
    [InlineData(10, 0, 8, 0, 18)] // new, next to unrelated upload which is already measured: both count
    [InlineData(14, 0, 8, 4, 18)] // half of the measured time in the measurement
    [InlineData(18, 0, 0, 8, 18)] // ended: stays counted until it leaves the measured time span
    [InlineData(30, 0, 0, 133, 30)] // a buffering proxy still uploads what it took at line rate
    [InlineData(null, 0, 100, 0, 30)] // a buffering proxy takes data faster than the upload
    [InlineData(2, 0, 100, 0, 30)]
    [InlineData(32, 0, 8, 0, 32)] // the measurement above the capacity is kept
    [InlineData(20, 5, 8, 8, 15)] // limited and unlimited together
    [InlineData(10, 5, 8, 8, 8)]
    public void Unlimited_downloads_are_other_upload(int? measured, long limited, long unlimited, long unlimitedAverage, long other)
    {
        var usage = new ReservationAllocator(Settings())
            .Snapshot(Measured(measured * M, T0), new DownloadLoad(limited * M, 0, unlimited * M, unlimitedAverage * M), T0).Usage;

        Assert.Equal((other * M, Math.Max(0, 27 - other) * M), (usage.OtherBps, usage.AvailableBps));
    }

    [Fact]
    public void Open_download_keeps_its_minimum_free_of_new_streams()
    {
        var a = new ReservationAllocator(Settings());

        Assert.Equal(23 * M, a.Acquire(Req(1), null, new DownloadLoad(0, 4 * M), T0).Reservation!.AvailableAtStartBps);
    }

    private static readonly DownloadSettings Downloads = new(4 * M, 20 * M);

    private static long Target(ReservationAllocator a, double? measuredMbps, DateTimeOffset now) =>
        a.Snapshot(Bps(measuredMbps), now).Usage.DownloadTarget(Downloads) / M;

    [Fact]
    public void Download_budget_shrinks_with_each_stream_and_grows_after_the_grace_period()
    {
        var a = new ReservationAllocator(Settings());
        Assert.Equal(20, Target(a, null, T0));

        var load = new DownloadLoad(20 * M, 4 * M);
        Assert.Equal(10, a.Acquire(Req(1), Measured(20 * M, T0), load, T0).Mbps()); // the film is not held back by the download
        Assert.Equal(17, Target(a, null, T0));
        a.Acquire(Req(2), T0);
        Assert.Equal(7, Target(a, null, T0));
        a.Acquire(Req(3), T0);
        Assert.Equal(4, Target(a, null, T0));

        a.BeginRelease(Sess(2), null, T0);
        a.BeginRelease(Sess(3), null, T0);
        Assert.Equal(4, Target(a, null, T0.AddSeconds(29)));
        Assert.Equal(17, Target(a, null, T0 + Grace));
    }

    [Theory]
    [InlineData(12.0, 15)]
    [InlineData(25.0, 4)]
    [InlineData(null, 20)] // the measurement is gone: no other upload
    public void Download_budget_follows_other_upload(double? measured, long budget) =>
        Assert.Equal(budget, Target(new ReservationAllocator(Settings()), measured, T0));

    [Fact]
    public void Version_changes_with_grants_removals_and_settings()
    {
        var a = new ReservationAllocator(Settings());
        var start = a.Version;

        a.Acquire(Req(1), T0);
        var granted = a.Version;
        a.Acquire(Req(1), T0); // reused
        a.Snapshot(T0);
        Assert.True(granted > start);
        Assert.Equal(granted, a.Version);

        a.Snapshot(T0.AddSeconds(120)); // expired
        var removed = a.Version;
        a.UpdateSettings(Settings());
        Assert.True(removed > granted);
        Assert.True(a.Version > removed);
    }

    [Fact]
    public void Reuse_keeps_limit_start_reason_and_available_value()
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 12, 19.7, T0);
        a.Confirm(Sess(1), null, T0);

        var again = Grant(a, 1, 12, 0, T0.AddMinutes(5));

        Assert.Equal(AcquireOutcome.Reused, again.Outcome);
        Assert.Equal(6, again.Mbps());
        Assert.Equal(T0, again.Reservation!.Since);
        Assert.Equal(LimitReason.LimitedByAvailable, again.Reservation.Reason);
        Assert.Equal(Bps(7.3), again.Reservation.AvailableAtStartBps);
    }

    [Fact]
    public void Stop_of_the_new_play_releases_a_reused_reservation()
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 12, 19.7, T0);
        a.Confirm(Sess(1), null, T0, playSessionId: "a");
        Grant(a, 1, 12, 0, T0.AddSeconds(10));

        a.BeginRelease(Sess(1), null, T0.AddSeconds(11), playSessionId: "b"); // before any start or progress of "b"

        Assert.Empty(a.Snapshot(T0.AddSeconds(11) + Grace).Reservations);
    }

    [Fact]
    public void Stream_in_its_grace_period_stays_reserved()
    {
        var a = new ReservationAllocator(Settings(capacityMbps: 13, reserveMbps: 0));
        Grant(a, 1, null, null, T0);
        a.BeginRelease(Sess(1), null, T0);

        AssertGrant(Grant(a, 2, null, null, T0.AddSeconds(29)), 4, LimitReason.MinimumApplied, 3);
    }

    [Theory]
    [InlineData(3.0, LimitReason.FitsSource)]
    [InlineData(12.0, LimitReason.CappedAtHighest)]
    [InlineData(null, LimitReason.BitrateUnknown)]
    public void Single_configured_limit(double? source, LimitReason reason) =>
        AssertGrant(Grant(new ReservationAllocator(Settings(limits: new long[] { 8 })), 1, source, null, T0), 8, reason, 27);

    [Fact]
    public void Source_below_the_limit_reserves_only_its_own_bitrate()
    {
        var a = new ReservationAllocator(Settings());

        Assert.Equal(3 * M, Grant(a, 1, 3, null, T0).Reservation!.ReservedBps);
        Assert.Equal(10 * M, Grant(a, 2, null, null, T0).Reservation!.ReservedBps);
    }

    [Fact]
    public void Lan_is_not_required_and_reserves_nothing()
    {
        var a = new ReservationAllocator(Settings());

        var result = a.Acquire(Req(1, remote: false), T0);

        Assert.Equal(AcquireOutcome.NotRequired, result.Outcome);
        Assert.Null(result.LimitBps);
        Assert.Null(result.Reservation);
        Assert.Empty(a.Snapshot(T0).Reservations);
        Assert.Equal(0, a.Snapshot(T0).Usage.UsedBps);
    }

    [Fact]
    public async Task Many_parallel_requests_are_all_granted()
    {
        var a = new ReservationAllocator(Settings());

        var results = await Task.WhenAll(Enumerable.Range(1, 40).Select(i => Task.Run(() => a.Acquire(Req(i), T0))));

        Assert.All(results, r => Assert.Equal(AcquireOutcome.Granted, r.Outcome));
        Assert.Equal(2, results.Count(r => r.Mbps() == 10));
        Assert.Equal(1, results.Count(r => r.Mbps() == 6));
        Assert.Equal(37, results.Count(r => r.Mbps() == 4));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(15.0)]
    [InlineData(18.7)]
    public void Usage_segments_add_up_to_the_capacity(double? measured)
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, 8, null, T0);

        var u = a.Snapshot(Bps(measured), T0).Usage;

        Assert.Equal(u.UsedBps, u.ReservedBps + u.OtherBps);
        Assert.Equal(u.CapacityBps, u.UsedBps + u.SafetyReserveBps + u.AvailableBps);
    }

    [Fact]
    public void Updated_settings_leave_running_limits_and_apply_to_new_streams()
    {
        var a = new ReservationAllocator(Settings());
        Grant(a, 1, null, null, T0);

        a.UpdateSettings(Settings(capacityMbps: 14, reserveMbps: 2, limits: new long[] { 8, 2 }));

        var snapshot = a.Snapshot(T0);
        Assert.Equal(10 * M, Assert.Single(snapshot.Reservations).LimitBps);
        Assert.Equal(2 * M, snapshot.Usage.AvailableBps);
        Assert.Equal(2, a.Acquire(Req(2), T0).Mbps());
    }

    private static AllocatorSettings Saver() => Settings() with { FixedLimitBps = 2_500_000 };

    [Theory]
    [InlineData(12.0, 2.5)]
    [InlineData(2.0, 2.0)]
    [InlineData(null, 2.5)]
    public void The_bandwidth_saver_gives_every_new_stream_the_fixed_limit(double? source, double reserved)
    {
        var a = new ReservationAllocator(Saver());

        var reservation = Grant(a, 1, source, null, T0).Reservation!;

        Assert.Equal((2_500_000, Bps(reserved), LimitReason.BandwidthSaver), (reservation.LimitBps, (long?)reservation.ReservedBps, reservation.Reason));
    }

    [Fact]
    public void The_bandwidth_saver_never_refuses_a_stream_and_leaves_local_ones_alone()
    {
        var a = new ReservationAllocator(Saver());

        var full = Grant(a, 1, 12, 40, T0);
        Assert.Equal((AcquireOutcome.Granted, 2_500_000L, 0L), (full.Outcome, full.LimitBps!.Value, full.Reservation!.AvailableAtStartBps));
        Assert.Equal(AcquireOutcome.NotRequired, a.Acquire(Req(2, remote: false), T0).Outcome);
    }
}
