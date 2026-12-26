using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;
using static Jellyfin.Plugin.UploadShaper.Tests.T;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class RestartTests
{
    private const string Old = "a";
    private const string New = "b";

    private readonly ManualTime _time = new();
    private readonly List<(ReservationInfo Info, ReleaseReason Reason)> _released = new();
    private ReservationAllocator _allocator = null!;

    private DateTimeOffset Now => _time.GetUtcNow();

    private static RestartResult? Result(PendingRestart restart) =>
        restart.Completion.IsCompleted ? restart.Completion.Result : null;

    private void Create(int graceSeconds = 30, long? saverMbps = null)
    {
        _allocator = new ReservationAllocator(Saver(graceSeconds, saverMbps), _time);
        _allocator.Released += (info, reason) => _released.Add((info, reason));
    }

    private static AllocatorSettings Saver(int graceSeconds, long? saverMbps) =>
        Settings(grace: TimeSpan.FromSeconds(graceSeconds)) with { FixedLimitBps = saverMbps * 500_000 };

    private AcquireResult Request(int item = 1) => _allocator.Acquire(Req(1, item), Now);

    private void Report(string? id, bool started = false) =>
        _allocator.Confirm(Sess(1), Item(1), Now, playSessionId: id, started: started);

    private void Stop(string? id) => _allocator.BeginRelease(Sess(1), Item(1), Now, playSessionId: id);

    private void Sweep(bool playing) =>
        _allocator.Reconcile(playing ? Playing((1, 1)) : Playing(), Now);

    private ReservationInfo Only() => Assert.Single(_allocator.Snapshot(Now).Reservations);

    /// <summary>A confirmed stream of item 1 that plays for a minute.</summary>
    private void Play(string? id = Old)
    {
        Request();
        Report(id, started: true);
        _time.Advance(TimeSpan.FromMinutes(1));
    }

    private PendingRestart Begin() => _allocator.BeginRestart(Sess(1), Item(1))!;

    [Theory]
    [InlineData(30, "active")]
    [InlineData(30, "releasing")]
    [InlineData(0, "active")]
    [InlineData(0, "releasing")]
    public void A_restart_gets_a_new_allocation_with_the_settings_of_now(int grace, string state)
    {
        Create(grace);
        Play();
        _allocator.UpdateSettings(Saver(grace, saverMbps: 5));
        Begin();
        if (state == "releasing")
        {
            Stop(Old);
        }

        var saver = Request();

        Assert.Equal((AcquireOutcome.Granted, 2_500_000L, LimitReason.BandwidthSaver), (saver.Outcome, saver.LimitBps, saver.Reservation!.Reason));
        Assert.Equal(2_500_000, Only().ReservedBps);
        var released = Assert.Single(_released);
        Assert.Equal(10 * M, released.Info.LimitBps);
        Assert.Equal(state == "releasing" && grace == 0 ? ReleaseReason.Stopped : ReleaseReason.Replaced, released.Reason);

        // And back to the normal calculation.
        Report(New, started: true);
        _allocator.UpdateSettings(Saver(grace, saverMbps: null));
        Begin();
        Assert.Equal(10, Request().Mbps());
    }

    public static TheoryData<string, int, bool> Orders()
    {
        var data = new TheoryData<string, int, bool>();
        foreach (var order in new[] { "stop,info,start", "info,stop,start", "info,start,stop" })
        {
            foreach (var grace in new[] { 30, 0 })
            {
                data.Add(order, grace, false);
                data.Add(order, grace, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Orders))]
    public void In_every_order_the_new_reservation_stays_and_counts_once(string order, int grace, bool progressOfOld)
    {
        Create(grace);
        Play();
        _allocator.UpdateSettings(Saver(grace, saverMbps: 5));
        var restart = Begin();
        var requested = false;

        foreach (var step in order.Split(','))
        {
            switch (step)
            {
                case "stop":
                    Stop(Old);
                    break;
                case "info":
                    Request();
                    requested = true;
                    break;
                default:
                    Report(New, started: true);
                    break;
            }

            // The old player may report until the end, also after the new one has started.
            if (progressOfOld && requested)
            {
                Report(Old);
            }
        }

        var snapshot = _allocator.Snapshot(10 * M, Now);
        var reservation = Assert.Single(snapshot.Reservations);
        Assert.Equal((2_500_000L, ReservationState.Active, (DateTimeOffset?)null), (reservation.LimitBps, reservation.State, reservation.ExpiresAt));
        Assert.Equal((2_500_000L, 0L), (snapshot.Usage.ReservedBps, snapshot.Usage.OtherBps));
        Assert.Equal(RestartResult.Confirmed, Result(restart));
        Assert.False(_allocator.IsRestarting(Sess(1)));

        // A late stop of the old play changes nothing; the stop of the new one releases.
        Stop(Old);
        Assert.Equal(ReservationState.Active, Only().State);
        Stop(New);
        Assert.Equal(grace == 0 ? 0 : 1, _allocator.Snapshot(Now).Reservations.Count(r => r.State == ReservationState.Releasing));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public void A_sweep_between_the_request_and_the_old_stop_confirms_nothing(int grace)
    {
        Create(grace);
        Play();
        var restart = Begin();
        Request();

        Sweep(playing: true);
        Stop(Old);
        Sweep(playing: false);

        Assert.Null(Result(restart));
        Assert.Single(_allocator.Snapshot(Now).Reservations);
        Report(New, started: true);
        Assert.Equal(ReservationState.Active, Only().State);
        Assert.Equal(RestartResult.Confirmed, Result(restart));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public void A_stop_without_an_id_and_a_late_start_of_the_old_play_change_nothing(int grace)
    {
        Create(grace);
        Play();
        var restart = Begin();
        Request();

        Stop(null);
        Report(Old, started: true);
        Report(null);
        _allocator.Confirm(Sess(1), null, Now, playSessionId: New, started: true);

        Assert.Equal(ReservationState.Pending, Only().State);
        Assert.Null(Result(restart));
    }

    [Theory]
    [InlineData(Old, null)]
    [InlineData(null, New)]
    [InlineData(null, null)]
    public void Without_two_ids_to_compare_only_a_start_confirms(string? old, string? next)
    {
        Create();
        Play(old);
        var restart = Begin();
        Request();

        Report(next);
        Stop(old);
        Assert.Equal(ReservationState.Pending, Only().State);
        Assert.Null(Result(restart));

        Report(next, started: true);
        Assert.Equal(ReservationState.Active, Only().State);
        Assert.Equal(RestartResult.Confirmed, Result(restart));
    }

    [Fact]
    public void Progress_with_another_id_confirms_without_a_start()
    {
        Create();
        Play();
        var restart = Begin();
        Request();

        Report(New);

        Assert.Equal(RestartResult.Confirmed, Result(restart));
    }

    [Fact]
    public void The_stop_of_the_new_play_releases_also_before_its_start()
    {
        Create();
        Play();
        Begin();
        Request();

        Stop(New);

        Assert.Equal((ReservationState.Releasing, Now + Grace), (Only().State, Only().ExpiresAt));
    }

    [Fact]
    public void A_lost_session_releases_while_the_new_play_is_awaited()
    {
        Create();
        Play();
        Begin();
        Request();

        _allocator.BeginRelease(Sess(1), null, Now, lost: true);

        _time.Advance(AllocatorSettings.MinOrphanGrace);
        Assert.Empty(_allocator.Snapshot(Now).Reservations);
        Assert.Equal(ReleaseReason.Orphaned, _released[^1].Reason);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public void An_ignored_restart_leaves_everything_as_it_was(int grace)
    {
        Create(grace);
        Play();
        _allocator.Confirm(Sess(1), Item(1), Now, Now, Old);
        var before = Only();
        var version = _allocator.Version;

        var restart = Begin();
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            _allocator.Confirm(Sess(1), Item(1), Now, Now, Old);
        }

        Assert.Null(Result(restart));
        Assert.Equal(RestartResult.NoRequest, _allocator.EndRestart(restart));
        Assert.False(_allocator.IsRestarting(Sess(1)));
        Assert.Equal(before with { PausedFor = TimeSpan.FromSeconds(15) }, Only());
        Assert.Equal(version, _allocator.Version);
        Assert.Empty(_released);

        // A request that comes late is an ordinary one, also with other settings.
        _allocator.UpdateSettings(Saver(grace, saverMbps: 5));
        var seek = Request();
        Assert.Equal((AcquireOutcome.Reused, 10), (seek.Outcome, seek.Mbps()));
    }

    [Fact]
    public void A_request_without_a_report_keeps_the_new_reservation_under_the_pending_rules()
    {
        Create();
        Play();
        var restart = Begin();
        Request();
        Assert.Equal(AcquireOutcome.Reused, Request().Outcome);

        _time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(RestartResult.NotReported, _allocator.EndRestart(restart));
        Assert.Equal(RestartResult.NotReported, _allocator.EndRestart(restart));
        Assert.Equal(ReservationState.Pending, Only().State);

        _time.Advance(TimeSpan.FromSeconds(105));
        Assert.Empty(_allocator.Snapshot(Now).Reservations);
        Assert.Equal(ReleaseReason.Expired, _released[^1].Reason);
    }

    [Fact]
    public void A_start_after_the_restart_has_ended_still_counts()
    {
        Create();
        Play();
        var restart = Begin();
        Request();
        _allocator.EndRestart(restart);
        Stop(Old);
        Report(Old);

        Report(New, started: true);

        Assert.Equal(ReservationState.Active, Only().State);
        Assert.Equal(RestartResult.NotReported, Result(restart));
    }

    [Fact]
    public void A_second_restart_after_an_unreported_one_still_knows_the_old_play()
    {
        Create();
        Play();
        var first = Begin();
        Request();
        _allocator.EndRestart(first);

        var second = Begin();
        Assert.Equal(AcquireOutcome.Granted, Request().Outcome);
        Stop(Old);
        Report(Old);

        Assert.Equal(ReservationState.Pending, Only().State);
        Report("c");
        Assert.Equal(RestartResult.Confirmed, Result(second));
    }

    [Fact]
    public void A_late_start_of_an_earlier_restart_does_not_confirm_the_next_one()
    {
        Create();
        Play();
        var first = Begin();
        Request();
        _allocator.EndRestart(first);
        var second = Begin();

        Report(New, started: true);

        Assert.Null(Result(second));
        Assert.Equal(RestartResult.NoRequest, _allocator.EndRestart(second));
    }

    [Fact]
    public void A_request_for_another_item_leaves_the_restart_unrequested()
    {
        Create();
        Play();
        var restart = Begin();

        Request(item: 2);
        _allocator.Confirm(Sess(1), Item(2), Now, playSessionId: New, started: true);

        Assert.Null(Result(restart));
        Assert.Equal(RestartResult.NoRequest, _allocator.EndRestart(restart));
    }

    [Fact]
    public void Only_one_restart_per_session_is_pending()
    {
        Create();
        Play();
        var restart = Begin();

        Assert.Null(_allocator.BeginRestart(Sess(1), Item(1)));
        Assert.NotNull(_allocator.BeginRestart(Sess(2), Item(1)));
        Assert.True(_allocator.IsRestarting(Sess(1)));

        _allocator.EndRestart(restart);
        Assert.NotNull(_allocator.BeginRestart(Sess(1), Item(1)));
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(30, true)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    public void A_stop_wins_over_a_pending_restart(int grace, bool requested)
    {
        Create(grace);
        Play();
        var restart = Begin();
        if (requested)
        {
            Request();
        }

        _allocator.RequestStop(Sess(1), Now);

        Assert.Equal(RestartResult.Stopped, Result(restart));
        Assert.Equal(RestartResult.Stopped, _allocator.EndRestart(restart));
        Assert.False(_allocator.IsRestarting(Sess(1)));

        // The client only stops the old play: that ends the reservation at once.
        Stop(Old);
        Assert.Empty(_allocator.Snapshot(Now).Reservations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_stop_the_next_request_is_a_new_grant(bool requested)
    {
        Create();
        Play();
        Begin();
        if (requested)
        {
            Request();
        }

        _allocator.RequestStop(Sess(1), Now);
        _allocator.UpdateSettings(Saver(30, saverMbps: 5));

        Assert.Equal((AcquireOutcome.Granted, 2_500_000L), (Request().Outcome, Only().LimitBps));
    }

    [Fact]
    public void A_session_key_survives_the_round_trip_with_special_characters()
    {
        var key = new SessionKey(Sess(1).UserId, "a+b|c d/ü\"");

        Assert.Equal("00000001000000000000000000000000|a+b|c d/ü\"", key.ToString());
        Assert.True(SessionKey.TryParse(key.ToString(), out var parsed));
        Assert.Equal(key, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000001000000000000000000000000")]
    [InlineData("00000001000000000000000000000000|")]
    [InlineData("|device")]
    [InlineData("user|device")]
    public void A_malformed_session_key_is_rejected(string? text)
    {
        Assert.False(SessionKey.TryParse(text, out var key));
        Assert.Equal(default, key);
    }
}
