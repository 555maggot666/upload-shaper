using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>The session names no item unless a test says so: that is the gap after a restart.</summary>
public class PlaybackTrackerTests
{
    private static readonly Core.SessionKey Key = T.Sess(1);
    private static readonly TimeSpan Twelve = TimeSpan.FromSeconds(12);

    private readonly ManualTime _time = new();
    private readonly PlaybackTracker _tracker;
    private readonly SessionInfo _session = Session("session1");

    public PlaybackTrackerTests()
    {
        _tracker = new PlaybackTracker(_time);
    }

    private static SessionInfo Session(string id) =>
        new(null!, NullLogger.Instance) { Id = id, UserId = Key.UserId, DeviceId = Key.DeviceId };

    private static long Ticks(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    private static BaseItemDto Dto(int item) => new() { Id = T.Item(item), Name = "item" + item, RunTimeTicks = Ticks(600) };

    private void Advance(double seconds) => _time.Advance(TimeSpan.FromSeconds(seconds));

    private void Report(
        bool started, double? position, string? id, int item = 1, bool paused = false, bool automated = false, SessionInfo? session = null) =>
        _tracker.Report(
            Key,
            new PlaybackProgressEventArgs
            {
                Session = session ?? _session,
                MediaInfo = Dto(item),
                PlaybackPositionTicks = position is { } seconds ? Ticks(seconds) : null,
                PlaySessionId = id,
                IsPaused = paused,
                IsAutomated = automated,
            },
            started);

    private void Start(double? position = 0, string? id = null, int item = 1) => Report(true, position, id, item);

    private void Progress(double? position, string? id = null, bool paused = false) => Report(false, position, id, paused: paused);

    private bool Stop(string? id, int item = 1) => _tracker.Stopped(Key, T.Item(item), id);

    private void Request(double? position) => _tracker.Requested(Key, T.Item(1), position is { } seconds ? Ticks(seconds) : null);

    private Playback? Current => _tracker.Of(_session);

    private double? Position => Current!.PositionTicks / (double?)TimeSpan.TicksPerSecond;

    [Fact]
    public void A_late_stop_of_the_replaced_play_keeps_the_session_playing()
    {
        Start(id: "a");
        Request(0);
        Start(id: "b");

        Assert.False(Stop("a"));
        Assert.NotNull(Current);
        Assert.False(_tracker.HasStopped(_session, TimeSpan.Zero));
    }

    [Fact]
    public void The_stop_of_the_current_play_ends_it_at_once()
    {
        Start(id: "a");

        Assert.True(Stop("a"));
        Assert.Null(Current);
        Assert.True(_tracker.HasStopped(_session, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(4.9, null, null, true, true, true)]
    [InlineData(4.9, "b", null, true, true, true)]
    [InlineData(4.9, null, "a", true, true, true)]
    [InlineData(5.0, null, null, true, true, false)]
    [InlineData(1.0, null, null, true, false, false)]
    [InlineData(1.0, null, null, false, true, false)]
    public void A_stop_without_an_id_is_late_only_within_5_seconds_of_a_confirmed_restart(
        double after, string? current, string? stopped, bool sent, bool requested, bool late)
    {
        Start();
        if (sent)
        {
            _tracker.RestartSent(Key, T.Item(1), Ticks(100));
        }

        if (requested)
        {
            Request(100);
        }

        Start(100, current);
        Advance(after);

        Assert.Equal(!late, Stop(stopped));
        Assert.Equal(late, Current is not null);
    }

    [Fact]
    public void The_gap_lasts_at_most_30_seconds()
    {
        Start(100);
        Advance(30);
        Assert.NotNull(Current);

        Advance(0.1);
        Assert.Null(Current);

        // With the next report Jellyfin names the item again.
        _session.NowPlayingItem = Dto(1);
        Progress(130);
        Assert.Equal(130, Position);
    }

    [Fact]
    public void A_late_stop_of_another_item_changes_nothing()
    {
        Start(id: "b", item: 2);

        Assert.True(Stop("a"));
        Assert.Equal(T.Item(2), Current!.Item.Id);
    }

    [Fact]
    public void Reports_of_the_replaced_or_stopped_play_are_ignored()
    {
        Start(100, "a");
        Start(200, "b");

        Progress(500, "a");
        Assert.Equal(200, Position);

        Stop("b");
        Start(200, "b");
        Progress(201, "b");
        Assert.Null(Current);
    }

    [Theory]
    [InlineData(false, "a", true)]
    [InlineData(true, "a", true)]
    [InlineData(false, "b", false)]
    [InlineData(true, "b", false)]
    public void Every_order_of_start_and_stop_ends_the_same(bool stopFirst, string stopped, bool playing)
    {
        Start(300, "a");
        Request(300);
        var seen = false;
        if (stopFirst)
        {
            seen = Stop(stopped);
        }

        Start(300, "b");
        if (!stopFirst)
        {
            seen = Stop(stopped);
        }

        Assert.Equal(playing, Current is not null);
        // Only the late stop of the replaced play is kept from the reservation.
        Assert.Equal(stopFirst || stopped == "b", seen);
    }

    [Fact]
    public void A_zero_after_a_start_at_300_is_not_credible()
    {
        Request(300);
        Start(300);
        Progress(0);
        Assert.Equal(300, Position);

        Advance(2);
        Progress(0);
        Assert.Equal(302, Position);

        Advance(3);
        Assert.Equal(305, Position);
    }

    [Fact]
    public void A_start_report_does_not_make_the_zeros_after_it_credible()
    {
        Request(300);
        Start(300);
        Advance(4);
        Progress(0);

        Assert.Equal(300, Position);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public void After_a_restart_at_313_a_zero_is_not_credible(double? requested)
    {
        Start();
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        Request(requested);
        Start(null);
        Progress(0);

        Assert.Equal(313, Position);
    }

    [Fact]
    public void A_restart_that_ended_without_a_request_leaves_nothing_behind()
    {
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        _tracker.RestartEnded(Key);
        Start();
        Progress(0);

        Assert.Equal(0, Position);
    }

    [Fact]
    public void Another_item_that_plays_ends_a_requested_restart()
    {
        Start(id: "a");
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        Request(313);
        Start(id: "b", item: 2);
        Request(0);
        Start(id: "c");

        Assert.Equal(0, Position);
        Assert.True(Stop(null));
    }

    [Fact]
    public void A_request_after_a_requested_restart_ended_does_not_take_over_its_position()
    {
        Start(id: "a");
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        Request(null);
        _tracker.RestartEnded(Key);
        Request(null);
        Request(null);
        Start(0, "b");

        Assert.Equal(0, Position);
    }

    [Fact]
    public void A_slow_start_after_the_restart_ended_still_belongs_to_it()
    {
        Start(id: "a");
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        Request(null);
        _tracker.RestartEnded(Key);
        Start(null);

        Assert.Equal(313, Position);
        Assert.False(Stop(null));
    }

    [Fact]
    public void A_genuine_start_at_0_is_taken_as_is()
    {
        Request(0);
        Start();
        Progress(0);
        Advance(2);

        Assert.Equal(2, Position);
    }

    [Fact]
    public void Seeking_to_0_after_60_seconds_is_taken_as_is()
    {
        _session.NowPlayingItem = Dto(1);
        Request(300);
        Start(300);
        Advance(60);
        Progress(0);

        Assert.Equal(0, Position);
    }

    [Fact]
    public void Seeking_to_0_after_a_credible_position_is_taken_as_is()
    {
        Request(300);
        Start(300);
        Progress(301);
        Progress(0);

        Assert.Equal(0, Position);
    }

    [Fact]
    public void A_missing_position_uses_the_start_position_first_and_is_unknown_later()
    {
        Request(300);
        Start(null);
        Assert.Equal(300, Position);

        Advance(16);
        Progress(null);
        Assert.Null(Position);
    }

    [Fact]
    public void A_pause_stops_the_clock()
    {
        Request(300);
        Start(300);
        Progress(0);
        Advance(2);
        Progress(0, paused: true);
        Advance(5);
        Assert.Equal(302, Position);

        Progress(310);
        Advance(2);
        Progress(312, paused: true);
        Advance(5);
        Assert.Equal(312, Position);
        Assert.True(Current!.Paused);
    }

    [Fact]
    public void Automated_reports_prove_nothing()
    {
        Start(100);
        Progress(100);
        Advance(12);
        Report(false, 0, null, automated: true);

        Assert.Equal(112, Position);
        Assert.True(_tracker.HasStopped(_session, Twelve));
    }

    [Fact]
    public void The_position_ends_1_second_before_the_end()
    {
        Start(599.5);
        Assert.Equal(599, Position);

        Advance(10);
        Assert.Equal(599, Position);

        _session.NowPlayingItem = Dto(1);
        Assert.Equal(599, Position);
    }

    [Fact]
    public void The_next_play_of_an_item_takes_over_the_tracks_but_not_the_method()
    {
        _session.PlayState.AudioStreamIndex = 2;
        _session.PlayState.SubtitleStreamIndex = 3;
        _session.PlayState.MediaSourceId = "source";
        _session.PlayState.PlayMethod = PlayMethod.Transcode;
        Start(id: "a");

        // The late stop has cleared the session before the new start is handled.
        _session.PlayState = new PlayerStateInfo();
        Start(id: "b");

        Assert.Equal((2, 3, "source"), (Current!.AudioStreamIndex, Current.SubtitleStreamIndex, Current.MediaSourceId));
        Assert.Null(Current.Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_runtime_of_0_is_unknown(bool named)
    {
        var item = new BaseItemDto { Id = T.Item(1), RunTimeTicks = 0 };
        _session.NowPlayingItem = named ? item : null;
        _session.PlayState.PositionTicks = Ticks(100);
        _tracker.Report(
            Key, new PlaybackProgressEventArgs { Session = _session, MediaInfo = item, PlaybackPositionTicks = Ticks(100) }, true);

        Assert.Equal(100, Position);
        Assert.Null(Current!.RunTimeTicks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_runtime_is_named_in_the_gap_and_with_a_named_item(bool named)
    {
        Start();
        _session.NowPlayingItem = named ? new BaseItemDto { Id = T.Item(1) } : null;

        // A named item without a runtime keeps the reported one.
        Assert.Equal(Ticks(600), Current!.RunTimeTicks);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public void A_track_turned_off_stays_off_while_the_item_is_named(string nextId)
    {
        _session.NowPlayingItem = Dto(1);
        _session.PlayState = new PlayerStateInfo { AudioStreamIndex = 2, SubtitleStreamIndex = 3 };
        Start(id: "a");

        _session.PlayState = new PlayerStateInfo { AudioStreamIndex = 2 };
        if (nextId == "a")
        {
            Progress(10, "a");
        }
        else
        {
            Start(10, nextId);
        }

        // The late stop clears the session.
        _session.NowPlayingItem = null;
        _session.PlayState = new PlayerStateInfo();

        Assert.Equal((2, (int?)null), (Current!.AudioStreamIndex, Current.SubtitleStreamIndex));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    public void A_request_for_another_item_keeps_the_pending_restart(double? other)
    {
        Start(id: "a");
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        _tracker.Requested(Key, T.Item(2), other is { } seconds ? Ticks(seconds) : null);
        Request(null);
        Start(id: "b");

        Assert.Equal(313, Position);
        Assert.False(Stop(null));
    }

    [Fact]
    public void A_request_for_another_item_from_further_in_replaces_the_pending_restart()
    {
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        _tracker.Requested(Key, T.Item(2), Ticks(40));
        Request(null);
        Start(id: "b");

        Assert.Equal(0, Position);
    }

    [Theory]
    [InlineData(null, 313d)]
    [InlineData(320d, 320d)]
    public void A_second_request_without_a_position_keeps_the_announced_one(double? first, double position)
    {
        _tracker.RestartSent(Key, T.Item(1), Ticks(313));
        Request(first);
        Request(null);
        Start(id: "b");

        Assert.Equal(position, Position);
    }

    [Fact]
    public void A_start_without_an_id_that_progress_overtook_keeps_the_start_position()
    {
        Request(300);
        Progress(0);
        Start(0);
        Progress(0);
        Assert.Equal(300, Position);

        // A further start is a new play.
        Start(0);
        Assert.Equal(0, Position);
    }

    [Fact]
    public void A_late_stop_of_the_replaced_play_is_late_while_the_next_one_is_already_asked_for()
    {
        Start(id: "a");
        Request(0);
        Start(id: "b");
        Request(0);

        Assert.False(Stop("a"));
        Assert.NotNull(Current);
    }

    [Fact]
    public void Silence_ends_a_playback_after_12_seconds()
    {
        Start(100);
        Advance(11.75);
        Assert.False(_tracker.HasStopped(_session, Twelve));

        Advance(0.25);
        Assert.False(_tracker.HasStopped(_session, TimeSpan.FromSeconds(11.75)));
        Assert.True(_tracker.HasStopped(_session, Twelve));
        Assert.Null(Current);
    }

    [Fact]
    public void State_goes_with_the_session_or_after_60_seconds()
    {
        Start();
        _tracker.Ended(_session);
        Assert.True(_tracker.HasStopped(_session, TimeSpan.Zero));

        Start();
        Request(300);
        Advance(61);
        _tracker.Requested(T.Sess(2), T.Item(1), null);
        Assert.True(_tracker.HasStopped(_session, TimeSpan.Zero));

        // The request is forgotten too.
        Start();
        Progress(0);
        Assert.Equal(0, Position);
    }

    [Fact]
    public void Two_sessions_with_one_key_are_not_mixed_up()
    {
        var other = Session("session2");
        Start(100);

        Assert.Null(_tracker.Of(other));
        Assert.True(_tracker.HasStopped(other, TimeSpan.Zero));
        _tracker.Ended(other);
        Assert.Equal(100, Position);

        Report(false, 200, null, session: other);
        Assert.Null(Current);
        Assert.Equal(Ticks(200), _tracker.Of(other)!.PositionTicks);
    }

    [Fact]
    public void Parallel_reports_and_reads_do_not_throw()
    {
        Parallel.For(0, 2000, i =>
        {
            var key = T.Sess(i % 5);
            var session = new SessionInfo(null!, NullLogger.Instance) { Id = "s", UserId = key.UserId, DeviceId = key.DeviceId };
            _tracker.Requested(key, T.Item(1), null);
            _tracker.Report(key, new PlaybackProgressEventArgs { Session = session, MediaInfo = Dto(1) }, i % 2 == 0);
            _tracker.Of(session);
            _tracker.HasStopped(session, Twelve);
            _tracker.Stopped(key, T.Item(1), null);
            _tracker.Ended(session);
        });
    }
}
