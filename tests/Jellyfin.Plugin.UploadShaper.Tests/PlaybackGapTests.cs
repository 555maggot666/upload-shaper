using Jellyfin.Data.Enums;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Filters;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>
/// The real sweep service, filter, tracker, reservations and stream control on <see cref="FakeSessions"/>; time only moves
/// through <see cref="Time"/>. By default a client obeys a stop and a play command. Needs the plugin, see
/// <see cref="PluginConfigurationTests.Collection"/>.
/// </summary>
internal sealed class GapHarness : IAsyncDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("us-gap-").FullName;
    private readonly Dictionary<string, FakeClient> _clients = new();

    private GapHarness(int graceSeconds)
    {
        PluginConfigurationTests.Create(_directory).UpdateConfiguration(new PluginConfiguration { GraceSeconds = graceSeconds });
        Tracker = new PlaybackTracker(Time);
        Reservations = new ReservationService(
            NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter(), Time.GetUtcNow, Time);
        Service = new ReservationSweepService(Reservations, Sessions.Manager, Lookup, Tracker, SweepLog);
        Filter = new PlaybackInfoLimitFilter(Reservations, Lookup, Tracker, NullLogger<PlaybackInfoLimitFilter>.Instance);
        Control = new StreamControl(Sessions.Manager, Lookup, Reservations, Tracker, ControlLog, time: Time);
        Sessions.OnStop = session =>
        {
            _clients[session.Id].Obey();
            return Task.CompletedTask;
        };
        Sessions.OnPlay = session => _clients[session.Id].ObeyPlayAsync(Sessions.Played[^1].Request);
    }

    public ManualTime Time { get; } = new();

    public FakeSessions Sessions { get; } = new();

    public FakeLookup Lookup { get; } = new();

    public PlaybackTracker Tracker { get; }

    public ListLogger<ReservationSweepService> SweepLog { get; } = new();

    public ListLogger<StreamControl> ControlLog { get; } = new();

    public ReservationService Reservations { get; }

    public ReservationSweepService Service { get; }

    public PlaybackInfoLimitFilter Filter { get; }

    public StreamControl Control { get; }

    public ReservationInfo Only => Assert.Single(Reservations.Snapshot()!.Reservations);

    public static async Task<GapHarness> StartAsync(int graceSeconds = 30)
    {
        var harness = new GapHarness(graceSeconds);
        await harness.Service.StartAsync(CancellationToken.None);
        await harness.Sessions.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return harness;
    }

    /// <summary>The app of user <paramref name="n"/>, not playing yet, see <see cref="FakeSessions.Add"/>.</summary>
    public FakeClient Client(int n = 1)
    {
        var session = Sessions.Add(n, playing: false);
        return _clients[session.Id] = new FakeClient(this, session);
    }

    public void Advance(double seconds) => Time.Advance(TimeSpan.FromSeconds(seconds));

    public void Sweep() => Reservations.Sweep(Service.PlayingSessions);

    public async ValueTask DisposeAsync()
    {
        await Service.StopAsync(CancellationToken.None);
        Service.Dispose();
        Directory.Delete(_directory, true);
    }
}

/// <summary>One app as the server sees it: every report changes the session first and then raises the event.</summary>
internal sealed class FakeClient(GapHarness harness, SessionInfo session)
{
    private string? _playSessionId;
    private int _item = 1;
    private int _restarts;

    public SessionInfo Session { get; } = session;

    public SessionKey Key => new(Session.UserId, Session.DeviceId);

    public PlayMethod Method { get; set; } = PlayMethod.Transcode;

    public int? AudioStreamIndex { get; set; }

    public int? SubtitleStreamIndex { get; set; }

    public static long Ticks(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    /// <summary>The PlaybackInfo request, through the filter.</summary>
    public Task RequestAsync(int item = 1, double? start = null)
    {
        var context = FilterHarness.Context(Session.UserId, Session.DeviceId, startTicks: start is { } seconds ? Ticks(seconds) : null);
        context.ActionArguments["itemId"] = T.Item(item);
        return harness.Filter.OnActionExecutionAsync(
            context, () => Task.FromResult(new ActionExecutedContext(context, context.Filters, context.Controller)));
    }

    public void ReportStart(string? playSessionId = null, int item = 1, double position = 0) =>
        Report(harness.Sessions.Start!, playSessionId, item, position, paused: false);

    public void ReportProgress(string? playSessionId = null, int item = 1, double? position = 0, bool paused = false) =>
        Report(harness.Sessions.Progress!, playSessionId, item, position, paused);

    /// <summary>A stop of any play, also a late one of a replaced play: Jellyfin clears the session on each.</summary>
    /// <param name="beforeEvent">Runs when the session is cleared and the event is not raised yet.</param>
    public void ReportStop(string? playSessionId = null, int item = 1, Action? beforeEvent = null)
    {
        Session.NowPlayingItem = null;
        Session.PlayState = new PlayerStateInfo();
        beforeEvent?.Invoke();
        var dto = Dto(item);
        harness.Sessions.Stopped!(null, new PlaybackStopEventArgs
        {
            Session = Session,
            DeviceId = Session.DeviceId,
            Item = new Movie { Id = dto.Id },
            MediaInfo = dto,
            PlaySessionId = playSessionId,
        });
    }

    /// <summary>Stops what was reported last, as told.</summary>
    public void Obey() => ReportStop(_playSessionId, _item);

    /// <summary>Plays what was reported last again, as told: asks for a limit, then reports the new play.</summary>
    public async Task ObeyPlayAsync(PlayRequest request)
    {
        var start = TimeSpan.FromTicks(request.StartPositionTicks!.Value).TotalSeconds;
        await RequestAsync(_item, start);
        ReportStart("restart" + ++_restarts, _item, start);
    }

    private static BaseItemDto Dto(int item) =>
        new() { Id = T.Item(item), Name = "item" + item, MediaType = MediaType.Video, RunTimeTicks = Ticks(600) };

    private void Report(EventHandler<PlaybackProgressEventArgs> raise, string? playSessionId, int item, double? position, bool paused)
    {
        (_playSessionId, _item) = (playSessionId, item);
        var dto = Dto(item);
        var mediaSourceId = "source" + item;
        var now = harness.Time.GetUtcNow().UtcDateTime;
        Session.NowPlayingItem = dto;
        long? ticks = position is { } seconds ? Ticks(seconds) : null;
        Session.PlayState = new PlayerStateInfo
        {
            PositionTicks = ticks,
            IsPaused = paused,
            PlayMethod = Method,
            MediaSourceId = mediaSourceId,
            AudioStreamIndex = AudioStreamIndex,
            SubtitleStreamIndex = SubtitleStreamIndex,
        };
        Session.LastPlaybackCheckIn = now;
        Session.LastPausedDate = paused ? now : null;
        raise(null, new PlaybackProgressEventArgs
        {
            Session = Session,
            DeviceId = Session.DeviceId,
            Item = new Movie { Id = dto.Id },
            MediaInfo = dto,
            MediaSourceId = mediaSourceId,
            PlaybackPositionTicks = ticks,
            IsPaused = paused,
            PlaySessionId = playSessionId,
        });
    }
}

/// <summary>After a restart the late stop of the old play clears the session until the next report of the client.</summary>
[Collection(PluginConfigurationTests.Collection)]
public sealed class PlaybackGapTests
{
    /// <summary>Item 1 played for a minute and was restarted; the new play is reported, the old stop is still to come.</summary>
    private static async Task<FakeClient> RestartedAsync(
        GapHarness h, string? oldId = "a", string? newId = "b", PlayMethod method = PlayMethod.Transcode)
    {
        var client = h.Client();
        client.Method = method;
        await client.RequestAsync();
        client.ReportStart(oldId);
        h.Advance(60);
        client.ReportProgress(oldId, position: 60);

        // What the stream control does before its command.
        Assert.NotNull(h.Reservations.BeginRestart(client.Key, T.Item(1)));
        h.Tracker.RestartSent(client.Key, T.Item(1), FakeClient.Ticks(60));
        await client.RequestAsync(start: 60);
        client.ReportStart(newId, position: 60);
        return client;
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(0, true, true)]
    [InlineData(30, false, true)]
    [InlineData(30, true, true)]
    [InlineData(0, false, false)]
    [InlineData(0, true, false)]
    [InlineData(30, false, false)]
    [InlineData(30, true, false)]
    public async Task A_late_stop_neither_releases_nor_doubles_the_reservation(int grace, bool sweepBeforeEvent, bool ids)
    {
        await using var h = await GapHarness.StartAsync(grace);
        var client = await RestartedAsync(h, ids ? "a" : null, ids ? "b" : null);
        var granted = h.Only;

        client.ReportStop(ids ? "a" : null, beforeEvent: sweepBeforeEvent ? h.Sweep : null);
        h.Sweep();

        Assert.Equal((ReservationState.Active, granted.ReservedBps), (h.Only.State, h.Only.ReservedBps));
        Assert.Equal(granted.ReservedBps, h.Reservations.Snapshot()!.Usage.ReservedBps);
    }

    [Fact]
    public async Task A_genuine_stop_right_after_the_late_one_releases()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = await RestartedAsync(h);

        client.ReportStop("a");
        client.ReportStop("b");
        h.Sweep();

        Assert.Empty(h.Reservations.Snapshot()!.Reservations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task A_gap_longer_than_30_seconds_is_healed_by_the_next_report(int grace)
    {
        await using var h = await GapHarness.StartAsync(grace);
        var client = await RestartedAsync(h);
        var granted = h.Only;
        client.ReportStop("a");

        h.Advance(31);
        h.Sweep();
        Assert.DoesNotContain(h.Reservations.Snapshot()!.Reservations, r => r.State == ReservationState.Active);
        client.ReportProgress("b", position: 91);

        Assert.Equal((ReservationState.Active, granted.ReservedBps), (h.Only.State, h.Only.ReservedBps));
    }

    [Fact]
    public async Task A_late_stop_after_another_item_was_started_keeps_the_new_one()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = h.Client();
        await client.RequestAsync();
        client.ReportStart("a");
        await client.RequestAsync(item: 2);
        client.ReportStart("b", item: 2);

        client.ReportStop("a");
        h.Sweep();

        Assert.Equal((T.Item(2), ReservationState.Active), (h.Only.ItemId, h.Only.State));
        Assert.Equal(h.Only.ReservedBps, Reserved(h));
        Assert.Equal(T.Item(2), h.Service.PlayingSessions()[client.Key].ItemId);
    }

    [Theory]
    [InlineData("b")]
    [InlineData(null)]
    public async Task A_stop_without_an_id_more_than_5_seconds_after_a_restart_releases(string? newId)
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = await RestartedAsync(h, newId is null ? null : "a", newId);
        h.Advance(5.1);

        client.ReportStop();
        h.Sweep();

        Assert.Equal(0, Reserved(h));
        Assert.Empty(h.Control.RemoteStreams()!);
    }

    [Fact]
    public async Task The_old_stop_before_the_request_of_the_restart_ends_the_same()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = h.Client();
        await client.RequestAsync();
        client.ReportStart("a");
        h.Advance(60);
        client.ReportProgress("a", position: 60);
        h.Sessions.OnPlay = async _ =>
        {
            client.ReportStop("a");
            await client.RequestAsync(start: 60);
            client.ReportStart("b", position: 60);
        };

        var result = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));
        h.Sweep();

        Assert.Equal((1, 1), (result.Total, result.Restarted));
        Assert.Equal((ReservationState.Active, h.Only.ReservedBps), (h.Only.State, Reserved(h)));
        Assert.Single(h.Control.RemoteStreams()!);
        Assert.Equal(FakeClient.Ticks(60), h.Tracker.Of(client.Session)!.PositionTicks);
    }

    [Fact]
    public async Task A_restart_that_is_never_requested_leaves_nothing_for_the_next_play()
    {
        await using var h = await GapHarness.StartAsync();
        var client = h.Client();
        await client.RequestAsync();
        client.ReportStart("a");
        h.Advance(60);
        client.ReportProgress("a", position: 60);
        h.Sessions.OnPlay = _ => Task.CompletedTask;

        var restart = h.Control.RestartAsync(Admin);
        await h.Time.Armed(TimeSpan.FromSeconds(15));
        h.Advance(15);
        Assert.Equal(0, (await restart.WaitAsync(TimeSpan.FromSeconds(10))).Restarted);

        // The app plays the item again on its own, from the beginning.
        await client.RequestAsync();
        client.ReportStart("c");
        client.ReportProgress("c", position: 0);

        Assert.Equal(0, h.Tracker.Of(client.Session)!.PositionTicks);
    }

    [Fact]
    public async Task The_status_keeps_the_play_method_during_the_gap()
    {
        await using var h = await GapHarness.StartAsync();
        var client = await RestartedAsync(h, method: PlayMethod.DirectStream);
        var status = new StatusLookup(null!, null!, h.Sessions.Manager, h.Tracker, NullLogger<StatusLookup>.Instance);

        client.ReportStop("a");

        var playback = Assert.Single(status.GetPlayback());
        Assert.Equal((T.Item(1), PlaybackMethod.DirectStream), (playback.ItemId, playback.Method));
    }

    [Fact]
    public async Task A_session_end_forgets_the_playback()
    {
        await using var h = await GapHarness.StartAsync();
        var client = await RestartedAsync(h);
        client.ReportStop("a");

        h.Sessions.Ended!(null, new SessionEventArgs { SessionInfo = client.Session });

        Assert.Null(h.Tracker.Of(client.Session));
    }

    /// <summary>The only stream card, built from the real tracker and session lookup.</summary>
    private static StreamDto Card(GapHarness h)
    {
        var lookup = new StatusLookup(null!, null!, h.Sessions.Manager, h.Tracker, NullLogger<StatusLookup>.Instance);
        return Assert.Single(UploadShaperController.BuildStatus(
            h.Reservations, 0, Array.Empty<(Guid, string, int?)>(), _ => null, lookup.GetPlayback(), h.Time.GetUtcNow()).Streams);
    }

    [Fact]
    public async Task The_card_position_stays_before_the_end()
    {
        await using var h = await GapHarness.StartAsync();
        var client = h.Client();
        await client.RequestAsync();
        client.ReportStart("a");
        client.ReportProgress("a", position: 700);

        var card = Card(h);

        Assert.Equal((599L, 600L), (card.PositionSeconds, card.RuntimeSeconds));
    }

    [Fact]
    public async Task The_card_counts_on_in_the_gap_after_a_restart()
    {
        await using var h = await GapHarness.StartAsync();
        var client = await RestartedAsync(h);
        client.ReportStop("a");
        h.Advance(5);

        var card = Card(h);

        Assert.Null(client.Session.NowPlayingItem);
        Assert.Equal((65L, 600L, false), (card.PositionSeconds, card.RuntimeSeconds, card.Paused));
    }

    [Fact]
    public async Task The_card_shows_the_start_position_while_the_app_loads()
    {
        await using var h = await GapHarness.StartAsync();
        var client = h.Client();
        await client.RequestAsync(start: 300);
        client.ReportStart("a");
        client.ReportProgress("a", position: 0);
        Assert.Equal(300, Card(h).PositionSeconds);

        h.Advance(2);

        Assert.Equal(302, Card(h).PositionSeconds);
    }

    private static readonly Guid Admin = new(7, 0, 0, new byte[8]);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    private static long Reserved(GapHarness h) => h.Reservations.Snapshot()!.Usage.ReservedBps;

    /// <summary>Moves the clock poll by poll, each only once the stop waits for it.</summary>
    internal static async Task StepAsync(GapHarness h, double seconds)
    {
        for (var passed = TimeSpan.Zero; passed < TimeSpan.FromSeconds(seconds); passed += Poll)
        {
            await h.Time.Armed(Poll);
            h.Time.Advance(Poll);
        }
    }

    /// <summary>
    /// The item played for a minute and was restarted by the stream control; then the late stop of the old play arrives, so
    /// the session names nothing. The new play has the id "restart1".
    /// </summary>
    private static async Task<FakeClient> GapAsync(GapHarness h, FakeClient? client = null, int item = 1, bool paused = false)
    {
        client ??= h.Client();
        await client.RequestAsync(item);
        client.ReportStart("a", item);
        h.Advance(60);
        client.ReportProgress("a", item, position: 60);
        var restart = await h.Control.RestartAsync(Admin, client.Key, T.Item(item)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, restart!.Value.Response.Restarted);
        if (paused)
        {
            client.ReportProgress("restart1", item, position: 60, paused: true);
        }

        client.ReportStop("a", item);
        Assert.Null(client.Session.NowPlayingItem);
        return client;
    }

    public enum Act
    {
        StopOne,
        StopAll,
        RestartOne,
        RestartAll,
        Status,
    }

    [Theory]
    [InlineData(Act.StopOne)]
    [InlineData(Act.StopAll)]
    [InlineData(Act.RestartOne)]
    [InlineData(Act.RestartAll)]
    [InlineData(Act.Status)]
    public async Task Every_action_finds_the_stream_during_the_gap(Act act)
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = await GapAsync(h);
        var reserved = h.Only.ReservedBps;
        var listed = Assert.Single(h.Control.RemoteStreams()!);
        Assert.Equal((client.Key.ToString(), (string?)null), (listed.Key, listed.RestartBlocked));
        Assert.Equal(reserved, Reserved(h));

        switch (act)
        {
            case Act.StopOne:
            case Act.StopAll:
                var stop = act == Act.StopOne
                    ? (await h.Control.StopAsync(Admin, client.Key, T.Item(1)))!.Value.Response
                    : await h.Control.StopAsync(Admin);
                h.Sweep();
                Assert.Equal((1, 1), (stop.Total, stop.Stopped));
                Assert.Equal(client.Session.Id, Assert.Single(h.Sessions.Sent).SessionId);
                Assert.Equal(0, Reserved(h));
                Assert.Empty(h.Control.RemoteStreams()!);
                break;
            case Act.RestartOne:
            case Act.RestartAll:
                var restart = act == Act.RestartOne
                    ? (await h.Control.RestartAsync(Admin, client.Key, T.Item(1)))!.Value.Response
                    : await h.Control.RestartAsync(Admin);
                h.Sweep();
                Assert.Equal((1, 1), (restart.Total, restart.Restarted));
                Assert.Equal(FakeClient.Ticks(60), h.Sessions.Played[^1].Request.StartPositionTicks);
                Assert.Equal((ReservationState.Active, reserved), (h.Only.State, Reserved(h)));
                Assert.Single(h.Control.RemoteStreams()!);
                break;
            default:
                var status = new StatusLookup(null!, null!, h.Sessions.Manager, h.Tracker, NullLogger<StatusLookup>.Instance);
                Assert.Equal(T.Item(1), Assert.Single(status.GetPlayback()).ItemId);
                Assert.Equal((ReservationState.Active, reserved), (h.Only.State, Reserved(h)));
                break;
        }
    }

    [Fact]
    public async Task A_stop_in_the_gap_is_not_confirmed_by_the_gap()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = await GapAsync(h);
        var reserved = Reserved(h);
        h.Sessions.OnStop = _ => Task.CompletedTask;

        var stop = h.Control.StopAsync(Admin);
        await StepAsync(h, 2);
        await h.Time.Armed(Poll);
        client.ReportProgress("restart1", position: 62);
        await StepAsync(h, 3);
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((1, 0), (result.Total, result.Stopped));
        Assert.Equal(reserved, Reserved(h));
        Assert.Single(h.Control.RemoteStreams()!);
    }

    [Fact]
    public async Task A_stop_in_the_gap_is_confirmed_by_the_genuine_stop()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = await GapAsync(h);
        var reserved = Reserved(h);
        h.Sessions.OnStop = _ => Task.CompletedTask;

        var stop = h.Control.StopAsync(Admin);
        await StepAsync(h, 1);
        await h.Time.Armed(Poll);
        // Another late stop of the replaced play confirms nothing.
        client.ReportStop("a");
        await StepAsync(h, 1);
        await h.Time.Armed(Poll);
        Assert.False(stop.IsCompleted);
        Assert.Equal(reserved, Reserved(h));
        client.ReportStop("restart1");
        await StepAsync(h, 0.25);
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(10));
        h.Sweep();

        Assert.Equal((1, 1), (result.Total, result.Stopped));
        Assert.Equal(0, Reserved(h));
        Assert.Empty(h.Control.RemoteStreams()!);
    }

    [Fact]
    public async Task A_stop_in_the_gap_is_confirmed_after_12_seconds_of_silence()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        await GapAsync(h);
        var reserved = Reserved(h);
        h.Sessions.OnStop = _ => Task.CompletedTask;

        var stop = h.Control.StopAsync(Admin);
        await StepAsync(h, 11.75);
        await h.Time.Armed(Poll);
        Assert.False(stop.IsCompleted);
        Assert.Equal(reserved, Reserved(h));
        await StepAsync(h, 0.25);
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(10));
        h.Sweep();

        Assert.Equal((1, 1), (result.Total, result.Stopped));
        Assert.Equal(0, Reserved(h));
        Assert.Empty(h.Control.RemoteStreams()!);
    }

    /// <summary>A report after the command, then another late stop: the silence starts anew, up to 20 seconds.</summary>
    [Theory]
    [InlineData(2, 14, true)]
    [InlineData(8, 20, true)]
    [InlineData(10, 20, false)]
    public async Task A_report_after_the_stop_command_restarts_the_silence_in_the_gap(double report, double answer, bool stopped)
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var client = await GapAsync(h);
        h.Sessions.OnStop = _ => Task.CompletedTask;

        var stop = h.Control.StopAsync(Admin);
        await StepAsync(h, report);
        await h.Time.Armed(Poll);
        client.ReportProgress("restart1", position: 62);
        client.ReportStop("a");
        await StepAsync(h, answer - report - 0.25);
        await h.Time.Armed(Poll);
        Assert.False(stop.IsCompleted);
        await StepAsync(h, 0.25);
        var result = await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((1, stopped ? 1 : 0), (result.Total, result.Stopped));
    }

    [Fact]
    public async Task A_late_stop_is_logged()
    {
        await using var h = await GapHarness.StartAsync();
        var client = await RestartedAsync(h);

        client.ReportStop("a");

        var message = Assert.Single(h.SweepLog.Entries, e => e.Level == LogLevel.Debug).Message;
        Assert.Contains($"item {T.Item(1)}, play session a", message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restart_in_the_gap_uses_the_remembered_position_and_tracks(bool paused)
    {
        await using var h = await GapHarness.StartAsync();
        var client = h.Client();
        (client.AudioStreamIndex, client.SubtitleStreamIndex) = (2, 3);
        await GapAsync(h, client, paused: paused);
        var reserved = Reserved(h);
        h.Advance(10);

        var result = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(reserved, Reserved(h));
        Assert.Single(h.Control.RemoteStreams()!);
        if (paused)
        {
            Assert.Equal("Paused", Assert.Single(result.Skipped).Reason);
            Assert.Single(h.Sessions.Played);
            return;
        }

        Assert.Equal((1, 1), (result.Total, result.Restarted));
        var request = h.Sessions.Played[^1].Request;
        Assert.Equal(
            ((long?)FakeClient.Ticks(70), "source1", (int?)2, (int?)3),
            (request.StartPositionTicks, request.MediaSourceId, request.AudioStreamIndex, request.SubtitleStreamIndex));
    }

    /// <summary>The position is sent one second after the last report, which came so long after the start.</summary>
    [Theory]
    // The app is still loading and says 0, or nothing.
    [InlineData(300d, 1, 0d, 301d)]
    [InlineData(300d, 1, null, 301d)]
    // Started at the beginning, or went back there later.
    [InlineData(null, 1, 0d, 1d)]
    [InlineData(300d, 60, 0d, 1d)]
    // Nothing to go by.
    [InlineData(300d, 60, null, null)]
    // Never beyond one second before the end.
    [InlineData(null, 1, 599.9, 599d)]
    public async Task A_restart_sends_the_credible_position(double? start, int after, double? reported, double? sent)
    {
        await using var h = await GapHarness.StartAsync();
        var client = h.Client();
        await client.RequestAsync(start: start);
        client.ReportStart("a", position: start ?? 0);
        h.Advance(after);
        client.ReportProgress("a", position: reported);
        var reserved = Reserved(h);
        h.Advance(1);

        var result = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(reserved, Reserved(h));
        Assert.Single(h.Control.RemoteStreams()!);
        if (sent is { } seconds)
        {
            Assert.Equal(1, result.Restarted);
            Assert.Equal(FakeClient.Ticks(seconds), Assert.Single(h.Sessions.Played).Request.StartPositionTicks);
        }
        else
        {
            Assert.Equal("PositionUnknown", Assert.Single(result.Skipped).Reason);
            Assert.Empty(h.Sessions.Played);
        }
    }

    [Fact]
    public async Task A_second_restart_right_after_one_at_313_sends_about_313()
    {
        await using var h = await GapHarness.StartAsync();
        var client = h.Client();
        await client.RequestAsync();
        client.ReportStart("a");
        h.Advance(313);
        client.ReportProgress("a", position: 313);
        var reserved = Reserved(h);
        await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));
        client.ReportStop("a");
        client.ReportProgress("restart1", position: 0);
        h.Advance(1);

        var result = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, result.Restarted);
        Assert.Equal(
            new long?[] { FakeClient.Ticks(313), FakeClient.Ticks(314) },
            h.Sessions.Played.Select(p => p.Request.StartPositionTicks));
        Assert.Equal(reserved, Reserved(h));
        Assert.Single(h.Control.RemoteStreams()!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_devices_of_one_user_do_not_affect_each_other(bool sameItem)
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var first = h.Client(1);
        var second = h.Client(2);
        second.Session.UserId = first.Session.UserId;
        await TwoStreamsAsync(h, first, second, sameItem ? 1 : 2);
    }

    [Fact]
    public async Task One_item_on_two_devices_is_kept_apart()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        await TwoStreamsAsync(h, h.Client(1), h.Client(2), 1);
    }

    // The first is in the gap, the second plays; each action on one leaves the other as it was.
    private static async Task TwoStreamsAsync(GapHarness h, FakeClient first, FakeClient second, int secondItem)
    {
        await second.RequestAsync(secondItem);
        second.ReportStart("x", secondItem);
        h.Advance(200);
        second.ReportProgress("x", secondItem, position: 200);
        var other = Reserved(h);
        await GapAsync(h, first);
        var both = Reserved(h);
        var played = h.Sessions.Played.Count;

        var restart = await h.Control.RestartAsync(Admin, first.Key, T.Item(1));

        Assert.Equal(1, restart!.Value.Response.Restarted);
        Assert.Equal(
            (first.Session.Id, (long?)FakeClient.Ticks(60)),
            (h.Sessions.Played[^1].SessionId, h.Sessions.Played[^1].Request.StartPositionTicks));
        Assert.Equal(played + 1, h.Sessions.Played.Count);
        Assert.Equal(both, Reserved(h));
        Assert.Equal(2, h.Control.RemoteStreams()!.Count);

        var stop = await h.Control.StopAsync(Admin, first.Key, T.Item(1));
        h.Sweep();

        Assert.Equal((1, 1), (stop!.Value.Response.Total, stop.Value.Response.Stopped));
        Assert.Equal(first.Session.Id, Assert.Single(h.Sessions.Sent).SessionId);
        Assert.Equal(other, Reserved(h));
        Assert.Equal(second.Key.ToString(), Assert.Single(h.Control.RemoteStreams()!).Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_while_a_restart_is_pending_still_wins(bool obeys)
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        await GapAsync(h);
        h.Sessions.OnPlay = _ => Task.CompletedTask;
        if (!obeys)
        {
            h.Sessions.OnStop = _ => Task.CompletedTask;
        }

        var restart = h.Control.RestartAsync(Admin);
        var stop = h.Control.StopAsync(Admin);
        if (!obeys)
        {
            await StepAsync(h, 12);
        }

        var stopped = await stop.WaitAsync(TimeSpan.FromSeconds(10));
        var restarted = await restart.WaitAsync(TimeSpan.FromSeconds(10));
        h.Sweep();

        Assert.Equal((1, 0), (stopped.Total, stopped.Stopped));
        Assert.Equal("Restarting", Assert.Single(stopped.NotConfirmed).Reason);
        Assert.Equal("Stopped", Assert.Single(restarted.NotConfirmed).Reason);
        // Told to stop: what the client has not stopped yet is released too once nothing plays.
        Assert.Equal(0, Reserved(h));
        Assert.Empty(h.Control.RemoteStreams()!);
    }
}
