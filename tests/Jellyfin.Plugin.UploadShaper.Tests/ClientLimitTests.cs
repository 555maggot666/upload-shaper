using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;
using static Jellyfin.Plugin.UploadShaper.Tests.T;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>
/// The client's maximum decides the limit step and the reservation. Defaults: 30 Mbps upload, 3 reserve, limits 10/6/4,
/// grace 30 seconds; the source has 8.24 Mbps unless said otherwise.
/// </summary>
public class ClientLimitTests
{
    private const long Source = 8_240_000;
    private const string Old = "a";
    private const string New = "b";

    private readonly ManualTime _time = new();
    private readonly List<(ReservationInfo Info, ReleaseReason Reason)> _released = new();
    private ReservationAllocator _allocator = null!;

    public ClientLimitTests() => Create(Settings());

    private DateTimeOffset Now => _time.GetUtcNow();

    private void Create(AllocatorSettings settings)
    {
        _allocator = new ReservationAllocator(settings, _time);
        _allocator.Released += (info, reason) => _released.Add((info, reason));
    }

    private static long Bps(double mbps) => (long)Math.Round(mbps * M);

    private static long? Bps(double? mbps) => mbps is { } value ? Bps(value) : null;

    private AcquireResult Request(double? wish = null, double? source = 8.24, long? measuredBps = null) =>
        _allocator.Acquire(Req(1) with { SourceBps = Bps(source), ClientMaxBps = Bps(wish) }, measuredBps, Now);

    private void Report(bool? direct = null, string? id = null, bool started = false, int item = 1, bool paused = false) =>
        _allocator.Confirm(Sess(1), Item(item), Now, paused ? Now : null, id, started, direct);

    private void Wait(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    private ReservationInfo Only() => Assert.Single(_allocator.Snapshot(Now).Reservations);

    private (long? Limit, long Reserved, LimitReason Reason) State()
    {
        var info = Only();
        return (info.LimitBps, info.ReservedBps, info.Reason);
    }

    private long Reserved() => Only().ReservedBps;

    // Source and client maximum in Mbps, "free" is the free upload when the request arrives.
    [Theory]
    [InlineData(8.24, 4d, 27, 4, 4, LimitReason.FitsClientLimit)]
    [InlineData(8.24, 5d, 27, 6, 5, LimitReason.FitsClientLimit)]
    [InlineData(8.24, 2147.483647, 27, 10, 8.24, LimitReason.FitsSource)]
    [InlineData(8.24, null, 27, 10, 8.24, LimitReason.FitsSource)]
    [InlineData(3d, 4d, 27, 4, 3, LimitReason.FitsSource)]
    [InlineData(12d, 20d, 27, 10, 10, LimitReason.CappedAtHighest)]
    [InlineData(null, 5d, 27, 6, 5, LimitReason.FitsClientLimit)]
    [InlineData(8.24, 5d, 4.5, 4, 4, LimitReason.LimitedByAvailable)]
    [InlineData(8.24, 5d, 0, 4, 4, LimitReason.MinimumApplied)]
    public async Task The_client_maximum_decides_limit_reservation_and_reason(
        double? source, double? wish, double free, int limit, double reserved, LimitReason reason)
    {
        var h = new FilterHarness();
        // Other streams take the rest of the 27 Mbps; each gets and reserves its source of at most 10.
        for (var (used, i) = (Bps(27 - free), 10); used > 0; used -= 10 * M, i++)
        {
            h.Reservations.Acquire(Req(i) with { SourceBps = Math.Min(used, 10 * M) });
        }

        Assert.Equal(Bps(free), h.Reservations.Snapshot()!.Usage.AvailableBps);
        h.Lookup.SourceBps = Bps(source);

        var sent = await Send(h, (int?)Bps(wish));

        var info = Assert.Single(h.Reservations.Snapshot()!.Reservations, r => r.ItemName == "Movie");
        Assert.Equal((limit * M, Bps(reserved), reason), (info.LimitBps, info.ReservedBps, info.Reason));
        Assert.Equal(Math.Min(Bps(wish) ?? int.MaxValue, limit * M), sent);
    }

    /// <returns>The maximum that goes on to Jellyfin.</returns>
    private static async Task<int> Send(FilterHarness h, int? wish, string deviceId = "dev1")
    {
        var context = FilterHarness.Context(deviceId: deviceId, query: wish);
        await h.RunAsync(context);
        return Assert.IsType<int>(context.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Each_new_maximum_during_playback_is_sent_and_reserved()
    {
        var h = new FilterHarness();
        h.Lookup.SourceBps = Source;

        foreach (var (wish, sent, limit, reserved) in new (int, int, long, long)[]
        {
            (4_000_000, 4_000_000, 4 * M, 4 * M),
            // A seek.
            (4_000_000, 4_000_000, 4 * M, 4 * M),
            // Automatic: the higher step needs a new allocation.
            (int.MaxValue, 10_000_000, 10 * M, Source),
            // Equal to the source.
            (8_240_000, 8_240_000, 10 * M, Source),
            // Lowered: the limit stays.
            (4_000_000, 4_000_000, 10 * M, 4 * M),
        })
        {
            Assert.Equal(sent, await Send(h, wish));
            var info = Assert.Single(h.Reservations.Snapshot()!.Reservations);
            Assert.Equal((limit, reserved), (info.LimitBps, info.ReservedBps));
            h.Reservations.Confirm(Sess(1), Item(1));
        }
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(8.24)]
    [InlineData(1000d)]
    public void A_maximum_that_lowers_nothing_is_ignored(double wish)
    {
        Request(wish);

        Assert.Equal((10 * M, Source, LimitReason.FitsSource), State());
        Assert.Null(Only().ClientMaxBps);
    }

    [Fact]
    public void A_huge_maximum_with_an_unknown_source_has_no_effect()
    {
        Request(1000, source: null);

        Assert.Equal((10 * M, 10 * M, LimitReason.BitrateUnknown), State());
        Assert.Null(Only().ClientMaxBps);
    }

    [Fact]
    public async Task Two_clients_of_4_Mbps_leave_19_for_the_others()
    {
        var h = new FilterHarness();
        h.Lookup.SourceBps = Source;

        Assert.Equal(4_000_000, await Send(h, 4_000_000, "first"));
        Assert.Equal(4_000_000, await Send(h, 4_000_000, "second"));

        Assert.Equal(19 * M, h.Reservations.Snapshot()!.Usage.AvailableBps);
        Assert.Equal(10_000_000, await Send(h, null, "third"));
    }

    [Theory]
    [InlineData(2_000_000, 2_000_000)]
    [InlineData(4_000_000, 2_500_000)]
    public async Task The_saver_limit_stays_in_front(int wish, int sent)
    {
        var h = new FilterHarness(c => (c.BandwidthSaver, c.BandwidthSaverStreamMbps) = (true, 2.5));
        h.Lookup.SourceBps = Source;

        foreach (var (asked, expected) in new[] { (wish, sent), (int.MaxValue, 2_500_000) })
        {
            Assert.Equal(expected, await Send(h, asked));
            var info = Assert.Single(h.Reservations.Snapshot()!.Reservations);
            Assert.Equal((Bps(2.5), expected, LimitReason.BandwidthSaver), (info.LimitBps, info.ReservedBps, info.Reason));
        }
    }

    [Fact]
    public void The_same_maximum_keeps_everything_also_with_less_free_upload_and_other_limits()
    {
        Request(5);
        Report();
        _allocator.UpdateSettings(Settings(limits: new long[] { 12, 9, 5 }));
        var version = _allocator.Version;

        var again = Request(5, measuredBps: 27 * M);

        Assert.Equal(AcquireOutcome.Reused, again.Outcome);
        Assert.Equal((6 * M, 5 * M, LimitReason.FitsClientLimit), State());
        Assert.Equal(version, _allocator.Version);
    }

    [Fact]
    public void A_higher_maximum_within_the_step_only_raises_the_reservation()
    {
        Request(5);

        Assert.Equal(AcquireOutcome.Reused, Request(5.5).Outcome);
        Assert.Equal((6 * M, Bps(5.5), LimitReason.FitsClientLimit), State());
    }

    [Fact]
    public void A_maximum_raised_to_a_higher_step_is_a_new_allocation()
    {
        Request(4);
        Report();

        var raised = Request();

        Assert.Equal(AcquireOutcome.Granted, raised.Outcome);
        Assert.Equal((10 * M, Source, LimitReason.FitsSource), State());
        var released = Assert.Single(_released);
        Assert.Equal((4 * M, ReleaseReason.Replaced), (released.Info.LimitBps, released.Reason));
    }

    [Fact]
    public void A_lowered_maximum_keeps_the_limit_and_raising_it_again_is_a_new_allocation()
    {
        Request();
        Report();

        Assert.Equal(AcquireOutcome.Reused, Request(4).Outcome);
        Assert.Equal((10 * M, 4 * M, LimitReason.FitsClientLimit), State());

        Assert.Equal(AcquireOutcome.Granted, Request().Outcome);
        Assert.Equal((10 * M, Source, LimitReason.FitsSource), State());
        Assert.Equal(ReleaseReason.Replaced, Assert.Single(_released).Reason);
    }

    [Fact]
    public void Dropping_the_maximum_within_the_highest_step_gives_the_capped_reason()
    {
        Request(8, source: 12);

        Assert.Equal(AcquireOutcome.Reused, Request(source: 12).Outcome);
        Assert.Equal((10 * M, 10 * M, LimitReason.CappedAtHighest), State());
    }

    [Fact]
    public void The_minimum_limit_keeps_its_reason()
    {
        Request(4, measuredBps: 27 * M);

        Assert.Equal(AcquireOutcome.Reused, Request(3).Outcome);
        Assert.Equal((4 * M, 3 * M, LimitReason.MinimumApplied), State());
    }

    [Theory]
    [InlineData(8.24, 4d, 0, 4, 8.24)]
    [InlineData(8.24, 5d, 20, 6, 6)]
    [InlineData(12d, 4d, 0, 4, 10)]
    [InlineData(8.24, null, 0, 10, 8.24)]
    [InlineData(12d, null, 22, 4, 4)]
    [InlineData(null, 4d, 0, 4, 10)]
    public void A_directly_played_stream_reserves_its_source(double? source, double? wish, int otherMbps, int limit, double direct)
    {
        Request(wish, source, otherMbps * M);

        Report(direct: true);

        Assert.Equal((limit * M, Bps(direct)), (Only().LimitBps, Reserved()));
    }

    [Fact]
    public void A_switch_to_a_transcode_goes_back_to_the_maximum()
    {
        Request(4);
        Report(direct: true);

        Report(direct: false);

        Assert.Equal(4 * M, Reserved());

        // A report without a method changes nothing.
        Report();
        Assert.Equal(4 * M, Reserved());
    }

    [Fact]
    public void The_method_may_be_known_only_by_the_reconciliation()
    {
        Request(4);

        _allocator.Reconcile(Playing((1, 1)).ToDictionary(p => p.Key, p => p.Value with { Direct = true }), Now);

        Assert.Equal(Source, Reserved());
    }

    [Fact]
    public void Reports_of_another_item_or_a_replaced_play_do_not_set_the_method()
    {
        Request(4);
        Report(id: Old, started: true);
        Report(direct: true, item: 2);
        Assert.Equal(4 * M, Reserved());

        _allocator.BeginRestart(Sess(1), Item(1));
        Request(4);
        Report(direct: true, id: Old);

        Assert.Equal(4 * M, Reserved());
    }

    [Fact]
    public void A_maximum_lowered_while_played_directly_counts_from_the_transcode_report()
    {
        Request();
        Report(direct: true);

        Request(4);

        Assert.Equal(Source, Reserved());
        Report(direct: false);
        Assert.Equal(4 * M, Reserved());
    }

    private long Other(double streamAverageMbps) =>
        _allocator.Snapshot(Bps(5 + streamAverageMbps), Now).Usage.OtherBps;

    [Fact]
    public void A_maximum_lowered_while_playing_leaves_the_other_upload_right()
    {
        Request();
        Report();
        Wait(90);
        Request(4);
        Wait(30);

        // Half of the measured minute at 8.24, half at 4.
        Assert.Equal(5 * M, Other((8.24 + 4) / 2));
    }

    [Fact]
    public void A_maximum_lowered_after_a_stop_leaves_the_other_upload_right()
    {
        Request();
        Report();
        Wait(90);
        _allocator.BeginRelease(Sess(1), Item(1), Now);
        Wait(10);
        Request(4);
        Wait(5);
        Report();
        Wait(15);

        Assert.Equal(5 * M, Other((8.24 * 30 + 4 * 15) / 60));
    }

    [Fact]
    public void A_maximum_lowered_while_paused_leaves_the_other_upload_right()
    {
        Create(Settings() with { ReleasePausedAfter = TimeSpan.FromSeconds(20) });
        Request();
        Report();
        Wait(90);
        Report(paused: true);
        Wait(10);
        Request(4);
        Report(paused: true);
        Wait(20);

        Assert.Equal(ReservationState.Inactive, Only().State);
        Assert.Equal(5 * M, Other(8.24 / 2));
    }

    [Fact]
    public void A_method_known_late_counts_from_the_start()
    {
        Request(4);
        Report();
        Wait(90);
        Report(direct: true);
        Wait(30);

        Assert.Equal(5 * M, Other(8.24));
    }

    [Fact]
    public void A_switched_method_counts_from_the_switch()
    {
        Request(4);
        Report(direct: false);
        Wait(90);
        Report(direct: true);
        Wait(30);

        Assert.Equal(5 * M, Other((4 + 8.24) / 2));
    }

    [Fact]
    public void An_inactive_stream_resumes_with_the_corrected_reservation_and_the_grace_keeps_it()
    {
        Create(Settings() with { ReleasePausedAfter = TimeSpan.FromMinutes(10) });
        var resumed = new List<long>();
        _allocator.Resumed += info => resumed.Add(info.ReservedBps);
        Request(4);
        Report(direct: false);
        Report(paused: true);
        Wait(600);
        Assert.Equal(0, Reserved());

        Report(direct: true, paused: true);
        Assert.Equal((ReservationState.Inactive, 0L), (Only().State, Reserved()));

        Report();
        Assert.Equal(Source, Reserved());
        Assert.Equal(Source, Assert.Single(resumed));

        _allocator.BeginRelease(Sess(1), Item(1), Now);
        Assert.Equal((ReservationState.Releasing, Source), (Only().State, Reserved()));
    }

    /// <summary>Removes the stream of item 1 by the orphan wait and takes it over again.</summary>
    private void LoseAndAdopt(bool? direct = null, long? transcodeBps = null, long? sourceBps = null)
    {
        _allocator.Reconcile(Playing(), Now);
        Wait(30);
        Assert.Empty(_allocator.Snapshot(Now).Reservations);
        _allocator.Adopt(Stream(1, reportedAt: Now) with { Direct = direct, TranscodeBps = transcodeBps }, sourceBps, Now);
    }

    [Theory]
    [InlineData(false, 3d, 3)]
    [InlineData(true, null, 8.24)]
    [InlineData(null, null, 4)]
    public void A_stream_taken_over_again_keeps_limit_and_maximum(bool? direct, double? transcode, double reserved)
    {
        Request(4);
        Report();

        LoseAndAdopt(direct, Bps(transcode));

        Assert.Equal((4 * M, Bps(reserved), LimitReason.FitsClientLimit), State());
        Assert.Equal(4 * M, Only().ClientMaxBps);
    }

    [Fact]
    public void A_taken_over_direct_play_follows_a_later_switch()
    {
        Request(4);
        Report();
        LoseAndAdopt(direct: true);

        Report(direct: false);

        Assert.Equal(4 * M, Reserved());
    }

    [Fact]
    public void A_source_that_is_only_known_at_the_takeover_drops_a_maximum_above_it()
    {
        Request(9, source: null);
        Report();

        LoseAndAdopt(sourceBps: Source);

        Assert.Equal((10 * M, Source, LimitReason.FitsSource), State());
        Assert.Null(Only().ClientMaxBps);
    }

    [Fact]
    public void A_taken_over_transcode_keeps_its_rate_with_the_next_report()
    {
        Request(4);
        Report();
        LoseAndAdopt(direct: false, transcodeBps: 3 * M);

        Report(direct: false);

        Assert.Equal(3 * M, Reserved());
    }

    [Fact]
    public void A_direct_play_keeps_its_reservation_when_the_limits_are_lowered()
    {
        Request(4);
        Report(direct: true);
        _allocator.UpdateSettings(Settings(limits: new long[] { 5, 4, 3 }));

        Assert.Equal(AcquireOutcome.Reused, Request(4).Outcome);
        Assert.Equal(Source, Reserved());

        Report();
        LoseAndAdopt(direct: true);
        Assert.Equal(Source, Reserved());
    }

    [Fact]
    public void Raised_limits_do_not_turn_a_kept_limit_that_covers_the_maximum_into_limited()
    {
        Request(4);
        Report(direct: true);
        _allocator.UpdateSettings(Settings(limits: new long[] { 12, 8 }));

        Assert.Equal(AcquireOutcome.Reused, Request(3.9).Outcome);
        Assert.Equal((4 * M, Source, LimitReason.FitsClientLimit), State());
    }

    [Fact]
    public void Lowered_limits_do_not_turn_a_kept_limit_that_covers_the_maximum_into_capped()
    {
        Request();
        _allocator.UpdateSettings(Settings(limits: new long[] { 5, 4, 3 }));

        Assert.Equal(AcquireOutcome.Reused, Request(7).Outcome);
        Assert.Equal((10 * M, 7 * M, LimitReason.FitsClientLimit), State());
    }

    [Fact]
    public void Raised_limits_do_not_turn_a_capped_stream_into_limited_by_available()
    {
        Create(Settings(limits: new long[] { 5, 4, 3 }));
        Request();
        _allocator.UpdateSettings(Settings(limits: new long[] { 12, 8 }));

        Assert.Equal(AcquireOutcome.Reused, Request(7).Outcome);
        Assert.Equal((5 * M, 5 * M, LimitReason.CappedAtHighest), State());
    }

    [Fact]
    public void A_kept_limit_keeps_the_maximum_of_an_unknown_source_when_the_limits_are_lowered()
    {
        Request(5, source: null);
        Report();
        _allocator.UpdateSettings(Settings(limits: new long[] { 4, 3 }));

        Assert.Equal(AcquireOutcome.Reused, Request(5, source: null).Outcome);
        Assert.Equal((6 * M, 5 * M, LimitReason.FitsClientLimit), State());

        Report();
        LoseAndAdopt();
        Assert.Equal((6 * M, 5 * M, LimitReason.FitsClientLimit), State());
        Assert.Equal(5 * M, Only().ClientMaxBps);
    }

    [Theory]
    [InlineData(true, null, 8.24)]
    [InlineData(false, 3d, 3)]
    public void A_stream_without_a_limit_reserves_what_it_sends(bool direct, double? transcode, double reserved)
    {
        _allocator.Adopt(Stream(1) with { Direct = direct, TranscodeBps = Bps(transcode) }, Source, Now);

        Report(direct: !direct);

        Assert.Equal((null, Bps(reserved), LimitReason.AlreadyRunning), State());
    }

    [Fact]
    public void A_restart_counts_the_new_maximum()
    {
        Request(4);
        Report(id: Old, started: true);
        _allocator.BeginRestart(Sess(1), Item(1));

        Assert.Equal(AcquireOutcome.Granted, Request().Outcome);
        Assert.Equal((10 * M, Source, LimitReason.FitsSource), State());
    }

    [Fact]
    public async Task A_maximum_raised_during_a_restart_still_waits_for_the_new_play()
    {
        Request(4);
        Report(id: Old, started: true);
        var restart = _allocator.BeginRestart(Sess(1), Item(1))!;
        Request(4);

        Assert.Equal(AcquireOutcome.Granted, Request().Outcome);
        _allocator.BeginRelease(Sess(1), Item(1), Now, playSessionId: Old);
        Assert.Equal((ReservationState.Pending, Source), (Only().State, Reserved()));
        Assert.False(restart.Completion.IsCompleted);

        Report(id: New, started: true);

        Assert.Equal(RestartResult.Confirmed, await restart.Completion);
        Assert.Equal((ReservationState.Active, Source), (Only().State, Reserved()));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(0)]
    public void A_raised_maximum_survives_the_stop_of_the_previous_play(int graceSeconds)
    {
        Create(Settings(grace: TimeSpan.FromSeconds(graceSeconds)));
        Request(4);
        Report(id: Old, started: true);

        Request();
        _allocator.BeginRelease(Sess(1), Item(1), Now, playSessionId: Old);
        Report(id: New, started: true);
        _allocator.Adopt(Stream(1, reportedAt: Now, playSessionId: New), Source, Now);

        Assert.Equal((10 * M, Source, LimitReason.FitsSource), State());
        Assert.Equal(ReservationState.Active, Only().State);
    }
}
