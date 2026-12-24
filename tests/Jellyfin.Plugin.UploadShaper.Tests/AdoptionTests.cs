using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>
/// A stream that keeps playing must not lose its reservation, and one without a reservation is taken over. Defaults: 30 Mbps
/// upload, 3 reserve, limits 10/6/4, grace 30 seconds, paused streams released after 10 minutes.
/// </summary>
public class AdoptionTests
{
    private const long M = T.M;

    private readonly ManualTime _time = new();
    private readonly List<(ReservationInfo Reservation, ReleaseReason Reason)> _released = new();

    private DateTimeOffset Now => _time.GetUtcNow();

    private static AllocatorSettings Settings(int graceSeconds = 30) =>
        T.Settings(grace: TimeSpan.FromSeconds(graceSeconds)) with { ReleasePausedAfter = TimeSpan.FromMinutes(10) };

    private ReservationAllocator Allocator(int graceSeconds = 30)
    {
        var allocator = new ReservationAllocator(Settings(graceSeconds), _time);
        allocator.Released += (reservation, reason) => _released.Add((reservation, reason));
        return allocator;
    }

    private void Start(ReservationAllocator allocator, long sourceMbps = 12, int item = 1, string? playSessionId = null)
    {
        allocator.Acquire(T.Req(1, item, sourceMbps), Now);
        allocator.Confirm(T.Sess(1), T.Item(item), Now, playSessionId: playSessionId);
    }

    private void Wait(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    private ReservationInfo[] Reservations(ReservationAllocator allocator) => allocator.Snapshot(Now).Reservations.ToArray();

    private ReservationInfo? Adopt(ReservationAllocator allocator, long? sourceMbps = null, int item = 1, long? transcodeMbps = null,
        DateTimeOffset? reportedAt = null, string? playSessionId = null, DateTimeOffset? pausedSince = null) =>
        allocator.Adopt(
            T.Stream(1, item, pausedSince: pausedSince, reportedAt: reportedAt ?? Now, transcodeMbps: transcodeMbps, playSessionId: playSessionId),
            sourceMbps * M,
            Now);

    /// <summary>The sweep misses the session until the orphan wait is over.</summary>
    private void LoseByGap(ReservationAllocator allocator)
    {
        allocator.Reconcile(T.Playing(), Now);
        Wait(30);
        Assert.Empty(Reservations(allocator));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    public void A_late_stop_and_the_gap_after_it_keep_the_next_episode_reserved(int graceSeconds)
    {
        var allocator = Allocator(graceSeconds);
        Start(allocator, item: 2);
        Wait(100);
        var start = Now;
        void At(double seconds) => _time.Advance(start + TimeSpan.FromSeconds(seconds) - Now);

        allocator.Acquire(T.Req(1, 3, 12), Now);
        At(0.112);
        allocator.Confirm(T.Sess(1), T.Item(3), Now);
        At(1.484);
        allocator.BeginRelease(T.Sess(1), T.Item(2), Now);
        At(5.03);
        allocator.Reconcile(T.Playing(), Now);

        At(10.035);
        var reservation = Assert.Single(Reservations(allocator));
        Assert.Equal((T.Item(3), 10 * M), (reservation.ItemId, reservation.ReservedBps));

        At(13);
        allocator.Confirm(T.Sess(1), T.Item(3), Now);
        At(120);
        Assert.Equal(ReservationState.Active, Assert.Single(Reservations(allocator)).State);
        Assert.Equal((T.Item(2), ReleaseReason.Replaced), (Assert.Single(_released).Reservation.ItemId, _released[0].Reason));
    }

    [Theory]
    [InlineData(false, 5, 30)]
    [InlineData(false, 60, 60)]
    [InlineData(true, 5, 30)]
    [InlineData(true, 60, 60)]
    public void A_stream_that_only_disappeared_waits_at_least_30_seconds(bool lostSession, int graceSeconds, int wait)
    {
        var allocator = Allocator(graceSeconds);
        Start(allocator);

        if (lostSession)
        {
            allocator.BeginRelease(T.Sess(1), null, Now, lost: true);
        }
        else
        {
            allocator.Reconcile(T.Playing(), Now);
        }

        Wait(wait - 1);
        Assert.Single(Reservations(allocator));
        Wait(1);
        Assert.Empty(Reservations(allocator));
        Assert.Equal(ReleaseReason.Orphaned, Assert.Single(_released).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_real_stop_waits_only_the_configured_grace(bool orphanWaitRuns)
    {
        var allocator = Allocator(graceSeconds: 5);
        Start(allocator);
        if (orphanWaitRuns)
        {
            allocator.Reconcile(T.Playing(), Now);
        }

        allocator.BeginRelease(T.Sess(1), T.Item(1), Now);

        Wait(4);
        Assert.Single(Reservations(allocator));
        Wait(1);
        Assert.Empty(Reservations(allocator));
        Assert.Equal(ReleaseReason.Stopped, Assert.Single(_released).Reason);
    }

    [Theory]
    [InlineData("b", "a", false)]
    [InlineData("b", "b", true)]
    [InlineData("b", null, true)]
    [InlineData(null, "a", true)]
    public void A_stop_of_another_play_of_the_item_is_ignored(string? playing, string? stopped, bool releases)
    {
        var allocator = Allocator();
        Start(allocator, playSessionId: playing);
        // A report without an id does not forget the known one.
        allocator.Confirm(T.Sess(1), null, Now);

        allocator.BeginRelease(T.Sess(1), T.Item(1), Now, playSessionId: stopped);

        Assert.Equal(releases ? ReservationState.Releasing : ReservationState.Active, Assert.Single(Reservations(allocator)).State);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(30, true)]
    public void Without_a_wait_the_reservation_ends_with_the_stop_itself(int graceSeconds, bool requested)
    {
        var allocator = Allocator(graceSeconds);
        Start(allocator);
        if (requested)
        {
            allocator.RequestStop(T.Sess(1), Now);
        }

        allocator.BeginRelease(T.Sess(1), T.Item(1), Now);

        Assert.Equal(ReleaseReason.Stopped, Assert.Single(_released).Reason);
    }

    [Fact]
    public void A_wrongly_released_stream_gets_its_old_limit_back()
    {
        var allocator = Allocator();
        Start(allocator);
        var before = Assert.Single(Reservations(allocator));
        Wait(100);
        LoseByGap(allocator);
        allocator.UpdateSettings(Settings() with { FixedLimitBps = 2_500_000 });
        var version = allocator.Version;

        var adopted = Adopt(allocator, sourceMbps: 12);

        Assert.Equal(before, adopted);
        Assert.Equal(before, Assert.Single(Reservations(allocator)));
        Assert.NotEqual(version, allocator.Version);
        Assert.Equal(AcquireOutcome.Reused, allocator.Acquire(T.Req(1, sourceMbps: 12), Now).Outcome);
    }

    [Theory]
    [InlineData(6, 12, 6)]
    [InlineData(null, 12, 12)]
    [InlineData(null, null, 10)]
    public void A_stream_with_unknown_limit_reserves_what_it_sends(int? transcode, int? source, long reserved)
    {
        var allocator = Allocator();

        var reservation = Adopt(allocator, source, transcodeMbps: transcode)!;

        Assert.Equal(
            ((long?)null, LimitReason.AlreadyRunning, reserved * M, source * M, ReservationState.Active, Now, 0L),
            (reservation.LimitBps, reservation.Reason, reservation.ReservedBps, reservation.SourceBps, reservation.State, reservation.Since, reservation.AvailableAtStartBps));
        Assert.Null(reservation.ExpiresAt);
        Assert.Equal(reserved * M, allocator.Snapshot(Now).Usage.ReservedBps);
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(20, 10)]
    public void A_known_limit_caps_the_reservation(int transcode, long reserved)
    {
        var allocator = Allocator();
        Start(allocator);
        LoseByGap(allocator);

        var reservation = Adopt(allocator, transcodeMbps: transcode)!;

        Assert.Equal((10 * M, reserved * M), (reservation.LimitBps!.Value, reservation.ReservedBps));
    }

    [Fact]
    public void A_transcode_reported_later_corrects_the_reservation_also_after_a_resume()
    {
        var allocator = Allocator();
        Adopt(allocator, sourceMbps: 40);
        var version = allocator.Version;

        allocator.Reconcile(new Dictionary<SessionKey, PlayingStream> { [T.Sess(1)] = T.Stream(1, transcodeMbps: 6) }, Now);
        Assert.Equal(6 * M, Assert.Single(Reservations(allocator)).ReservedBps);
        Assert.NotEqual(version, allocator.Version);

        allocator.Confirm(T.Sess(1), null, Now, Now);
        Wait(600);
        Assert.Equal((ReservationState.Inactive, 0L), (Reservations(allocator)[0].State, Reservations(allocator)[0].ReservedBps));

        allocator.Confirm(T.Sess(1), null, Now);
        Assert.Equal((ReservationState.Active, 6 * M), (Reservations(allocator)[0].State, Reservations(allocator)[0].ReservedBps));
    }

    // 12 Mbps are measured: 8 of the stream and 4 of something else.
    [Theory]
    [InlineData("restart")]
    [InlineData("wrong release")]
    [InlineData("healed gap")]
    public void An_adopted_stream_is_not_counted_twice(string how)
    {
        var allocator = Allocator();
        if (how != "restart")
        {
            Start(allocator, sourceMbps: 8);
            Wait(100);
            allocator.Reconcile(T.Playing(), Now);
        }

        if (how == "healed gap")
        {
            Wait(20);
            allocator.Reconcile(T.Playing((1, 1)), Now);
        }
        else
        {
            Wait(40);
            Assert.Empty(Reservations(allocator));
            Adopt(allocator, sourceMbps: 8);
        }

        Wait(10);

        var usage = allocator.Snapshot(12 * M, Now).Usage;
        Assert.Equal((8 * M, 4 * M), (usage.ReservedBps, usage.OtherBps));
    }

    [Theory]
    [InlineData(3, ReservationState.Active, 10)]
    [InlineData(25, ReservationState.Inactive, 0)]
    public void A_paused_stream_takes_the_pause_of_the_server(int minutes, ReservationState state, long reserved)
    {
        var allocator = Allocator();

        Adopt(allocator, pausedSince: Now.AddMinutes(-minutes));

        var reservation = Assert.Single(Reservations(allocator));
        Assert.Equal((state, reserved * M, (TimeSpan?)TimeSpan.FromMinutes(minutes)), (reservation.State, reservation.ReservedBps, reservation.PausedFor));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_late_report_after_a_stop_does_not_adopt(bool withReservation)
    {
        var allocator = Allocator(graceSeconds: 5);
        if (withReservation)
        {
            Start(allocator);
        }

        var stopped = Now;
        allocator.BeginRelease(T.Sess(1), T.Item(1), stopped, playSessionId: "a");
        Wait(300);
        Assert.Empty(Reservations(allocator));

        // Jellyfin still shows it, but the client itself has not reported since shortly after the stop.
        Assert.Null(Adopt(allocator, reportedAt: stopped.AddSeconds(29)));
        Assert.Null(Adopt(allocator, reportedAt: stopped.AddSeconds(29), playSessionId: "a"));
        Assert.False(allocator.CanAdopt(T.Stream(1, reportedAt: stopped.AddSeconds(29))));
        Assert.True(allocator.CanAdopt(T.Stream(1, reportedAt: stopped.AddSeconds(30))));
        Assert.NotNull(Adopt(allocator, reportedAt: stopped.AddSeconds(30)));
    }

    [Theory]
    [InlineData(1, "b")]
    [InlineData(2, null)]
    public void Another_play_or_item_is_adopted_at_once_after_a_stop(int item, string? playSessionId)
    {
        var allocator = Allocator();
        allocator.BeginRelease(T.Sess(1), T.Item(1), Now, playSessionId: "a");

        Assert.NotNull(Adopt(allocator, item: item, playSessionId: playSessionId));
    }

    [Fact]
    public void A_lost_session_does_not_block_the_adoption()
    {
        var allocator = Allocator();
        Start(allocator);
        allocator.BeginRelease(T.Sess(1), null, Now, lost: true);
        Wait(30);
        Assert.Empty(Reservations(allocator));

        Assert.Equal(10 * M, Adopt(allocator)!.LimitBps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_session_told_to_stop_is_adopted_only_if_it_plays_on_and_without_its_old_limit(bool withReservation)
    {
        var allocator = Allocator();
        if (withReservation)
        {
            Start(allocator);
        }

        var requested = Now;
        allocator.RequestStop(T.Sess(1), requested);
        if (withReservation)
        {
            allocator.Reconcile(T.Playing(), Now);
        }

        Assert.Null(Adopt(allocator, item: 2, reportedAt: requested.AddSeconds(29)));
        Assert.Null(Adopt(allocator, reportedAt: requested.AddSeconds(29)));
        Wait(30);
        var reservation = Adopt(allocator)!;
        Assert.Null(reservation.LimitBps);
    }

    [Fact]
    public void A_new_request_lifts_the_block()
    {
        var allocator = Allocator();
        allocator.BeginRelease(T.Sess(1), null, Now);

        allocator.Acquire(T.Req(1, 2), Now);
        Wait(120);
        Assert.Empty(Reservations(allocator));

        Assert.NotNull(Adopt(allocator, reportedAt: T.T0));
    }

    [Fact]
    public void Lan_sessions_and_sessions_with_a_reservation_are_not_adopted()
    {
        var allocator = Allocator();
        Assert.False(allocator.CanAdopt(T.Stream(1, remote: false)));
        Assert.Null(allocator.Adopt(T.Stream(1, remote: false), null, Now));
        Assert.Empty(Reservations(allocator));

        allocator.Acquire(T.Req(1, 2), Now);
        Assert.Null(Adopt(allocator));
        Assert.Equal(T.Item(2), Assert.Single(Reservations(allocator)).ItemId);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData(2_500_000L, 2.5)]
    public void A_new_request_of_a_stream_with_unknown_limit_is_a_normal_allocation(long? saver, double limit)
    {
        var allocator = Allocator();
        Adopt(allocator, sourceMbps: 12);
        allocator.UpdateSettings(Settings() with { FixedLimitBps = saver });

        var result = allocator.Acquire(T.Req(1, sourceMbps: 12), Now);

        Assert.Equal((AcquireOutcome.Granted, (long?)(limit * M)), (result.Outcome, result.LimitBps));
        Assert.Single(Reservations(allocator));
        Assert.Equal(ReleaseReason.Replaced, Assert.Single(_released).Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stopped_reservation_past_its_grace_is_removed_instead_of_revived(bool byReport)
    {
        var allocator = Allocator(graceSeconds: 5);
        Start(allocator);
        allocator.BeginRelease(T.Sess(1), T.Item(1), Now);
        // Nothing has removed it yet.
        Wait(5);

        if (byReport)
        {
            allocator.Confirm(T.Sess(1), T.Item(1), Now);
            Assert.Equal(ReleaseReason.Stopped, Assert.Single(_released).Reason);
        }
        else
        {
            var removed = allocator.Reconcile(new Dictionary<SessionKey, PlayingStream> { [T.Sess(1)] = T.Stream(1, reportedAt: Now) }, Now);
            Assert.Single(removed);
        }

        Assert.Empty(Reservations(allocator));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_orphaned_reservation_past_its_wait_is_still_healed(bool byReport)
    {
        var allocator = Allocator();
        Start(allocator);
        allocator.Reconcile(T.Playing(), Now);
        Wait(31);

        if (byReport)
        {
            allocator.Confirm(T.Sess(1), T.Item(1), Now);
        }
        else
        {
            allocator.Reconcile(T.Playing((1, 1)), Now);
        }

        Assert.Equal(ReservationState.Active, Assert.Single(Reservations(allocator)).State);
        Assert.Empty(_released);
    }

    [Theory]
    [InlineData("late stop of the previous episode")]
    [InlineData("late stop after stop all")]
    [InlineData("request of another item")]
    public void A_stop_keeps_blocking_its_item(string later)
    {
        var allocator = Allocator(graceSeconds: 0);
        var stopped = Now;
        if (later == "late stop after stop all")
        {
            allocator.RequestStop(T.Sess(1), stopped);
        }
        else
        {
            allocator.BeginRelease(T.Sess(1), T.Item(3), stopped);
        }

        if (later == "request of another item")
        {
            allocator.Acquire(T.Req(1, 2), Now);
            Wait(120);
            Assert.Empty(Reservations(allocator));
        }
        else
        {
            allocator.BeginRelease(T.Sess(1), T.Item(2), Now);
        }

        Assert.False(allocator.CanAdopt(T.Stream(1, 3, reportedAt: stopped.AddSeconds(10))));
    }

    [Fact]
    public void A_reused_taken_over_stream_reserves_up_to_its_limit_again()
    {
        var allocator = Allocator();
        Start(allocator);
        LoseByGap(allocator);
        Adopt(allocator, transcodeMbps: 6);
        var version = allocator.Version;

        var result = allocator.Acquire(T.Req(1, sourceMbps: 12), Now);

        Assert.Equal((AcquireOutcome.Reused, 10 * M), (result.Outcome, result.Reservation!.ReservedBps));
        Assert.NotEqual(version, allocator.Version);

        // Also after it was inactive.
        allocator.Confirm(T.Sess(1), null, Now);
        allocator.Confirm(T.Sess(1), null, Now, Now);
        Wait(600);
        Assert.Equal(ReservationState.Inactive, Assert.Single(Reservations(allocator)).State);
        allocator.Confirm(T.Sess(1), null, Now);
        Assert.Equal(10 * M, Assert.Single(Reservations(allocator)).ReservedBps);
    }

    [Fact]
    public void Stop_all_also_forgets_the_limit_of_a_stream_without_a_reservation()
    {
        var allocator = Allocator();
        Start(allocator);
        LoseByGap(allocator);

        allocator.RequestStop(T.Sess(1), Now);
        Wait(30);

        Assert.Null(Adopt(allocator)!.LimitBps);
    }

    [Theory]
    [InlineData(5, 20)]
    [InlineData(60, 20)]
    public void A_real_stop_during_an_orphan_wait_counts_from_the_stop(int graceSeconds, int after)
    {
        var allocator = Allocator(graceSeconds);
        Start(allocator);
        Wait(100);
        allocator.Reconcile(T.Playing(), Now);
        Wait(after);

        allocator.BeginRelease(T.Sess(1), T.Item(1), Now);

        // It sent until the stop, so the measurement contains it for all of the last minute.
        if (graceSeconds == 60)
        {
            Assert.Equal(2 * M, allocator.Snapshot(12 * M, Now).Usage.OtherBps);
        }

        Wait(graceSeconds - 1);
        Assert.Single(Reservations(allocator));
        Wait(1);
        Assert.Empty(Reservations(allocator));
        Assert.Equal(ReleaseReason.Stopped, Assert.Single(_released).Reason);
    }

    [Theory]
    [InlineData(-1, ReservationState.Releasing)]
    [InlineData(0, ReservationState.Releasing)]
    [InlineData(1, ReservationState.Active)]
    public void A_sweep_that_read_the_sessions_before_the_stop_does_not_revive(int reportedAfterStop, ReservationState expected)
    {
        var allocator = Allocator();
        Start(allocator);
        var stopped = Now;
        allocator.BeginRelease(T.Sess(1), T.Item(1), stopped);
        Wait(2);

        allocator.Reconcile(
            new Dictionary<SessionKey, PlayingStream> { [T.Sess(1)] = T.Stream(1, reportedAt: stopped.AddSeconds(reportedAfterStop)) },
            Now);

        Assert.Equal(expected, Assert.Single(Reservations(allocator)).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pause_from_before_the_last_stop_does_not_count(bool stopAll)
    {
        var allocator = Allocator();
        var stopped = Now;
        if (stopAll)
        {
            allocator.RequestStop(T.Sess(1), stopped);
        }
        else
        {
            allocator.BeginRelease(T.Sess(1), T.Item(1), stopped);
        }

        Wait(40);
        Adopt(allocator, pausedSince: stopped.AddMinutes(-20));

        var reservation = Assert.Single(Reservations(allocator));
        Assert.Equal((ReservationState.Active, (TimeSpan?)TimeSpan.FromSeconds(40)), (reservation.State, reservation.PausedFor));
    }

    // 12 Mbps were measured before the stream started: none of it is the stream's.
    [Theory]
    [InlineData(true, false, 12)]
    [InlineData(true, true, 12)]
    [InlineData(false, false, 0)]
    public void A_stream_that_has_just_started_is_in_no_measurement_yet(bool justStarted, bool endedBefore, long otherMbps)
    {
        var allocator = Allocator();
        if (endedBefore)
        {
            Start(allocator, item: 2);
            allocator.BeginRelease(T.Sess(1), T.Item(2), Now);
            Wait(120);
            Assert.Empty(Reservations(allocator));
        }

        allocator.Adopt(T.Stream(1) with { JustStarted = justStarted }, 12 * M, Now);

        Assert.Equal(otherMbps * M, allocator.Snapshot(12 * M, Now).Usage.OtherBps);
    }

    [Fact]
    public void An_old_limit_is_forgotten_after_an_hour()
    {
        var allocator = Allocator();
        Start(allocator);
        LoseByGap(allocator);

        Wait(3601);
        Assert.Empty(Reservations(allocator));

        Assert.Null(Adopt(allocator)!.LimitBps);
    }
}
