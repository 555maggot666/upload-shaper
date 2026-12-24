using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>
/// A stream paused for too long reserves nothing until it plays again. Defaults: 30 Mbps upload, 3 reserve, limits
/// 10/6/4, released after 10 minutes.
/// </summary>
public class PausedStreamTests
{
    private const long M = T.M;
    private static readonly TimeSpan After = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly ManualTime _time = new();
    private readonly List<(ReservationInfo Reservation, ReleaseReason Reason)> _released = new();
    private readonly List<ReservationInfo> _resumed = new();

    private DateTimeOffset Now => _time.GetUtcNow();

    private static AllocatorSettings Settings(TimeSpan? after, TimeSpan? grace = null) =>
        T.Settings(grace: grace) with { ReleasePausedAfter = after };

    private ReservationAllocator Allocator(AllocatorSettings? settings = null)
    {
        var allocator = new ReservationAllocator(settings ?? Settings(After), _time);
        allocator.Released += (reservation, reason) => _released.Add((reservation, reason));
        allocator.Resumed += _resumed.Add;
        return allocator;
    }

    /// <summary>A stream that plays; a 12 Mbps source gets 10.</summary>
    private void Start(ReservationAllocator allocator, int session, long sourceMbps = 12)
    {
        allocator.Acquire(T.Req(session, sourceMbps: sourceMbps), Now);
        Play(allocator, session);
    }

    private void Play(ReservationAllocator allocator, int session) => allocator.Confirm(T.Sess(session), null, Now);

    private void Pause(ReservationAllocator allocator, int session) => allocator.Confirm(T.Sess(session), null, Now, Now);

    private void Wait(TimeSpan time) => _time.Advance(time);

    private ReservationInfo Reservation(ReservationAllocator allocator, int session) =>
        allocator.Snapshot(Now).Reservations.Single(t => t.Session == T.Sess(session));

    private (ReservationState State, long Reserved) Held(ReservationAllocator allocator, int session)
    {
        var reservation = Reservation(allocator, session);
        return (reservation.State, reservation.ReservedBps / M);
    }

    [Theory]
    [InlineData("snapshot")]
    [InlineData("acquire")]
    [InlineData("reconcile")]
    public void A_stream_is_released_after_exactly_the_threshold(string evaluatedBy)
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        var version = allocator.Version;
        void Evaluate()
        {
            switch (evaluatedBy)
            {
                case "snapshot":
                    allocator.Snapshot(Now);
                    break;
                case "acquire":
                    allocator.Acquire(T.Req(2, remote: false), Now);
                    break;
                default:
                    allocator.Reconcile(T.Paused(Now, (1, 1)), Now);
                    break;
            }
        }

        Wait(After - Second);
        Evaluate();
        Assert.Empty(_released);
        Assert.Equal(version, allocator.Version);

        Wait(Second);
        Evaluate();
        var (reservation, reason) = Assert.Single(_released);
        Assert.Equal((ReleaseReason.Paused, (TimeSpan?)After), (reason, reservation.PausedFor));
        Assert.NotEqual(version, allocator.Version);
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
        Assert.Equal(10 * M, Reservation(allocator, 1).LimitBps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_resumed_stream_gets_its_old_limit_back_also_over_capacity(bool byReconciliation)
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After);
        allocator.Snapshot(Now);
        Start(allocator, 2);
        Start(allocator, 3);
        Start(allocator, 4);
        var others = allocator.Snapshot(Now).Reservations.Where(t => t.Session != T.Sess(1)).Select(t => (t.Session, t.LimitBps, t.ReservedBps)).ToList();
        var version = allocator.Version;

        for (var i = 0; i < 2; i++)
        {
            if (byReconciliation)
            {
                allocator.Reconcile(T.Playing((1, 1), (2, 1), (3, 1), (4, 1)), Now);
            }
            else
            {
                Play(allocator, 1);
            }
        }

        var resumed = Assert.Single(_resumed);
        Assert.Equal((T.Sess(1), 10 * M), (resumed.Session, resumed.ReservedBps));
        Assert.NotEqual(version, allocator.Version);
        Assert.Equal((ReservationState.Active, 10L), Held(allocator, 1));
        Assert.Null(Reservation(allocator, 1).PausedFor);
        var snapshot = allocator.Snapshot(Now);
        Assert.Equal((36 * M, 0L), (snapshot.Usage.ReservedBps, snapshot.Usage.AvailableBps));
        Assert.Equal(others, snapshot.Reservations.Where(t => t.Session != T.Sess(1)).Select(t => (t.Session, t.LimitBps, t.ReservedBps)));
    }

    [Fact]
    public void Playing_in_between_restarts_the_timer_and_repeated_reports_do_not()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(TimeSpan.FromMinutes(9));
        Play(allocator, 1);
        Pause(allocator, 1);

        for (var minute = 0; minute < 9; minute++)
        {
            Wait(TimeSpan.FromMinutes(1));
            Pause(allocator, 1);
        }

        Assert.Equal((ReservationState.Active, 10L), Held(allocator, 1));
        Wait(TimeSpan.FromMinutes(1));
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
    }

    [Fact]
    public void The_threshold_can_be_never_and_a_new_one_applies_to_running_pauses()
    {
        var allocator = Allocator(Settings(null));
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(TimeSpan.FromDays(1));
        Assert.Equal((ReservationState.Active, 10L), Held(allocator, 1));

        allocator.UpdateSettings(Settings(After));
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));

        // Already inactive streams stay so until they play.
        allocator.UpdateSettings(Settings(null));
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
    }

    [Fact]
    public void A_resumed_stream_below_its_limit_reserves_what_it_did_before()
    {
        var allocator = Allocator();
        Start(allocator, 1, sourceMbps: 2);
        var before = Reservation(allocator, 1);
        Pause(allocator, 1);
        Wait(After);
        allocator.Snapshot(Now);

        Play(allocator, 1);

        Assert.NotEqual(before.LimitBps, before.ReservedBps);
        Assert.Equal(before.ReservedBps, Reservation(allocator, 1).ReservedBps);
    }

    [Theory]
    [InlineData(true, ReservationState.Active, 10)]
    [InlineData(false, ReservationState.Inactive, 0)]
    public void A_stop_restarts_the_pause_timer_and_a_client_that_only_vanished_keeps_it(bool stopReported, ReservationState state, long reserved)
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After - Second);
        if (stopReported)
        {
            allocator.BeginRelease(T.Sess(1), null, Now);
        }
        else
        {
            allocator.Reconcile(T.Playing(), Now);
        }

        Assert.Equal(AcquireOutcome.Reused, allocator.Acquire(T.Req(1, sourceMbps: 12), Now).Outcome);
        Pause(allocator, 1);
        Wait(Second);

        Assert.Equal((state, reserved), Held(allocator, 1));
    }

    [Theory]
    [InlineData(599, 7, 6)]
    [InlineData(600, 17, 10)]
    public void Released_bandwidth_is_free_for_a_new_stream(int pausedSeconds, long free, long granted)
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Start(allocator, 2);
        Pause(allocator, 2);
        Wait(TimeSpan.FromSeconds(pausedSeconds));

        var result = allocator.Acquire(T.Req(3, sourceMbps: 12), Now);

        Assert.Equal((free * M, granted), (result.Reservation!.AvailableAtStartBps, result.Mbps()));
    }

    [Fact]
    public void The_download_budget_follows_release_and_resume()
    {
        var downloads = new DownloadSettings(4 * M, 20 * M);
        var allocator = Allocator();
        long Target() => allocator.Snapshot(Now).Usage.DownloadTarget(downloads) / M;
        Start(allocator, 1);
        Start(allocator, 2);
        Pause(allocator, 2);
        Assert.Equal(7, Target());

        Wait(After);
        Assert.Equal(17, Target());

        Start(allocator, 3);
        Play(allocator, 2);
        Assert.Equal(30 * M, allocator.Snapshot(Now).Usage.ReservedBps);
        Assert.Equal(4, Target());
    }

    [Fact]
    public void Asking_again_for_an_inactive_item_is_a_new_allocation()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After);

        var result = allocator.Acquire(T.Req(1, sourceMbps: 12), Now);

        Assert.Equal((AcquireOutcome.Granted, ReservationState.Pending, 10L), (result.Outcome, result.Reservation!.State, result.Mbps()));
        Assert.Equal(new[] { ReleaseReason.Paused, ReleaseReason.Replaced }, _released.Select(r => r.Reason));
    }

    [Fact]
    public void A_playing_report_before_the_request_keeps_the_old_limit()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After);
        allocator.Snapshot(Now);
        Play(allocator, 1);

        Assert.Equal(AcquireOutcome.Reused, allocator.Acquire(T.Req(1, sourceMbps: 12), Now).Outcome);
    }

    [Fact]
    public void A_seek_while_paused_keeps_the_limit_and_the_timer()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(TimeSpan.FromSeconds(570));

        Assert.Equal(AcquireOutcome.Reused, allocator.Acquire(T.Req(1, sourceMbps: 12), Now).Outcome);
        Wait(TimeSpan.FromMinutes(1));
        Assert.Equal((ReservationState.Pending, 10L), Held(allocator, 1));

        Pause(allocator, 1);
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void An_old_pause_of_the_session_does_not_age_a_new_reservation(int reservationSeconds)
    {
        var allocator = Allocator();
        allocator.Acquire(T.Req(1, sourceMbps: 12), Now);
        Wait(TimeSpan.FromSeconds(reservationSeconds));

        allocator.Reconcile(T.Paused(Now.AddMinutes(-25), (1, 1)), Now);

        Assert.Equal((ReservationState.Active, 10L), Held(allocator, 1));
        Assert.Equal(TimeSpan.FromSeconds(reservationSeconds), Reservation(allocator, 1).PausedFor);
        Assert.Empty(_released);
    }

    // Also covers a missing pause time: the caller then passes "now".
    [Theory]
    [InlineData(-6, 6)]
    [InlineData(0, 0)]
    [InlineData(60, 0)]
    public void A_stream_first_seen_paused_counts_from_the_time_of_the_server(int hintMinutes, int pausedMinutes)
    {
        var allocator = Allocator(Settings(After, grace: TimeSpan.FromHours(1)));
        allocator.Acquire(T.Req(1, sourceMbps: 12), Now);
        Wait(TimeSpan.FromMinutes(8));

        allocator.Confirm(T.Sess(1), null, Now, Now.AddMinutes(hintMinutes));

        Assert.Equal(TimeSpan.FromMinutes(pausedMinutes), Reservation(allocator, 1).PausedFor);
        Wait(After - TimeSpan.FromMinutes(pausedMinutes));
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
    }

    [Fact]
    public void The_pause_time_of_the_server_is_ignored_once_the_stream_played()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Wait(TimeSpan.FromMinutes(5));

        allocator.Confirm(T.Sess(1), null, Now, Now.AddMinutes(-5));

        Assert.Equal(TimeSpan.Zero, Reservation(allocator, 1).PausedFor);
    }

    [Fact]
    public void A_paused_session_without_a_reservation_is_ignored()
    {
        var allocator = Allocator();

        Pause(allocator, 1);
        allocator.Reconcile(T.Paused(Now, (1, 1)), Now);

        Assert.Empty(allocator.Snapshot(Now).Reservations);
        Assert.Empty(_resumed);
    }

    [Theory]
    [InlineData(true, ReleaseReason.Stopped)]
    [InlineData(false, ReleaseReason.Orphaned)]
    public void A_client_that_is_gone_while_inactive_is_removed_after_the_grace_period(bool stopReported, ReleaseReason expected)
    {
        var allocator = Allocator();
        void Gone()
        {
            if (stopReported)
            {
                allocator.BeginRelease(T.Sess(1), null, Now);
            }

            allocator.Reconcile(T.Playing(), Now);
        }

        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After);
        allocator.Snapshot(Now);

        Gone();
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
        Wait(T.Grace - Second);
        Gone();
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
        Wait(Second);

        Assert.Empty(allocator.Snapshot(Now).Reservations);
        Assert.Equal(expected, _released[^1].Reason);
    }

    [Fact]
    public void An_inactive_stream_that_plays_within_the_grace_period_counts_again()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After);
        allocator.Snapshot(Now);
        allocator.BeginRelease(T.Sess(1), null, Now);

        Play(allocator, 1);
        Wait(T.Grace);

        Assert.Equal((ReservationState.Active, 10L), Held(allocator, 1));
        Assert.Null(Reservation(allocator, 1).ExpiresAt);
    }

    [Fact]
    public void A_lost_session_keeps_the_pause_timer()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After - Second);

        allocator.BeginRelease(T.Sess(1), null, Now, lost: true);
        Pause(allocator, 1);
        Wait(Second);

        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));
    }

    [Fact]
    public void A_requested_stop_removes_an_inactive_stream_without_grace()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);
        Wait(After);
        allocator.Snapshot(Now);

        allocator.RequestStop(T.Sess(1), Now);
        allocator.BeginRelease(T.Sess(1), null, Now);

        Assert.Empty(allocator.Snapshot(Now).Reservations);
    }

    // The measurement is 5 Mbps of other upload plus the stream while it really sends; released after 20 seconds, so
    // that pause and resume lie within the averaging window of one minute.
    [Fact]
    public void Release_and_resume_keep_the_other_upload_right()
    {
        var allocator = Allocator(Settings(TimeSpan.FromSeconds(20)));
        long Other(int streamSeconds) =>
            allocator.Snapshot((long)Math.Round(5 * M + (10 * M * streamSeconds / 60d)), Now).Usage.OtherBps;
        Start(allocator, 1);
        Wait(TimeSpan.FromSeconds(60));
        Pause(allocator, 1);

        Wait(TimeSpan.FromSeconds(20));
        Assert.Equal(5 * M, Other(streamSeconds: 40));
        Wait(TimeSpan.FromSeconds(20));
        Assert.Equal(5 * M, Other(streamSeconds: 20));

        Play(allocator, 1);
        Wait(TimeSpan.FromSeconds(30));
        Assert.Equal(5 * M, Other(streamSeconds: 30));
    }

    [Fact]
    public void In_bandwidth_saver_mode_a_resumed_stream_keeps_its_old_limit()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        allocator.UpdateSettings(Settings(After) with { FixedLimitBps = 2_500_000 });
        Pause(allocator, 1);
        Wait(After);
        Assert.Equal((ReservationState.Inactive, 0L), Held(allocator, 1));

        Play(allocator, 1);

        Assert.Equal((ReservationState.Active, 10L), Held(allocator, 1));
        Assert.Equal(2_500_000, allocator.Acquire(T.Req(2, sourceMbps: 12), Now).LimitBps);
    }

    [Fact]
    public void A_jump_of_the_wall_clock_releases_nothing()
    {
        var allocator = Allocator();
        Start(allocator, 1);
        Pause(allocator, 1);

        var reservation = Assert.Single(allocator.Snapshot(Now.AddHours(1)).Reservations);

        Assert.Equal((ReservationState.Active, 10 * M), (reservation.State, reservation.ReservedBps));
        Assert.Empty(_released);
    }
}
