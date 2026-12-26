using System.Diagnostics;
using System.Net;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>Sessions of a fake <see cref="ISessionManager"/>; by default every client obeys a stop and ignores a play command.</summary>
internal sealed class FakeSessions
{
    public const string Remote = "203.0.113.5";

    public FakeSessions()
    {
        Manager = PluginConfigurationTests.Fake.Create<ISessionManager>((method, args) => method.Name switch
        {
            "get_Sessions" => Broken ? throw new InvalidOperationException("broken sessions") : List.ToList(),
            nameof(ISessionManager.SendPlaystateCommand) => Send((string)args[1]!, (PlaystateRequest)args[2]!),
            nameof(ISessionManager.SendPlayCommand) => Play((string)args[1]!, (PlayRequest)args[2]!, (CancellationToken)args[3]!),
            var name when name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal) =>
                Subscribe(name, args[0]!),
            _ => throw new NotSupportedException(method.Name),
        });
    }

    public ISessionManager Manager { get; }

    public List<SessionInfo> List { get; } = new();

    public List<(string SessionId, PlaystateRequest Command)> Sent { get; } = new();

    public List<(string SessionId, PlayRequest Request, CancellationToken Token)> Played { get; } = new();

    public bool Broken { get; set; }

    /// <summary>What a client does with a play command.</summary>
    public Func<SessionInfo, Task> OnPlay { get; set; } = _ => Task.CompletedTask;

    public EventHandler<PlaybackProgressEventArgs>? Start { get; private set; }

    public EventHandler<PlaybackProgressEventArgs>? Progress { get; private set; }

    public EventHandler<PlaybackStopEventArgs>? Stopped { get; private set; }

    public EventHandler<SessionEventArgs>? Ended { get; private set; }

    /// <summary>Completes when the last event of the sweep service was subscribed.</summary>
    public TaskCompletionSource Subscribed { get; } = new();

    /// <summary>What a client does with a stop.</summary>
    public Func<SessionInfo, Task> OnStop { get; set; } = session =>
    {
        session.NowPlayingItem = null;
        return Task.CompletedTask;
    };

    /// <summary>A session of user <paramref name="n"/> playing item <paramref name="n"/>, see <see cref="T.Sess"/>.</summary>
    public SessionInfo Add(int n, string? endPoint = Remote, bool playing = true)
    {
        var session = new SessionInfo(Manager, NullLogger.Instance)
        {
            Id = "session" + n,
            UserId = T.Sess(n).UserId,
            UserName = "user" + n,
            DeviceId = T.Sess(n).DeviceId,
            DeviceName = "device" + n,
            RemoteEndPoint = endPoint,
            NowPlayingItem = playing ? new BaseItemDto { Id = T.Item(n), Name = "item" + n, MediaType = MediaType.Video } : null,
            Capabilities = new ClientCapabilities { SupportsMediaControl = true },
        };
        session.SessionControllers = new[]
        {
            PluginConfigurationTests.Fake.Create<ISessionController>((method, _) =>
                method.Name == "get_" + nameof(ISessionController.SupportsMediaControl) ? true : throw new NotSupportedException(method.Name)),
        };
        session.PlayState.PositionTicks = n * 10_000_000L;
        List.Add(session);
        return session;
    }

    private object? Subscribe(string method, object handler)
    {
        switch (method)
        {
            case "add_" + nameof(ISessionManager.PlaybackStart):
                Start = (EventHandler<PlaybackProgressEventArgs>)handler;
                break;
            case "add_" + nameof(ISessionManager.PlaybackProgress):
                Progress = (EventHandler<PlaybackProgressEventArgs>)handler;
                break;
            case "add_" + nameof(ISessionManager.PlaybackStopped):
                Stopped = (EventHandler<PlaybackStopEventArgs>)handler;
                break;
            case "add_" + nameof(ISessionManager.SessionEnded):
                Ended = (EventHandler<SessionEventArgs>)handler;
                Subscribed.TrySetResult();
                break;
        }

        return null;
    }

    private Task Play(string sessionId, PlayRequest request, CancellationToken token)
    {
        Played.Add((sessionId, request, token));
        return OnPlay(List.Single(s => s.Id == sessionId));
    }

    private Task Send(string sessionId, PlaystateRequest command)
    {
        Sent.Add((sessionId, command));
        return OnStop(List.Single(s => s.Id == sessionId));
    }
}

public class StreamControlTests
{
    private static readonly Guid Admin = new(7, 0, 0, new byte[8]);
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(600);

    private readonly FakeSessions _sessions = new();
    private readonly ListLogger<StreamControl> _log = new();
    private readonly ReservationService _reservations = new(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter());

    private StreamControl Control(TimeSpan? wait = null) => new(_sessions.Manager, new Lookup(), _reservations, new PlaybackTracker(), _log, wait ?? Wait);

    [Fact]
    public async Task Only_playing_remote_sessions_are_listed_and_stopped()
    {
        _sessions.Add(1).NowPlayingItem = new BaseItemDto { Name = "Pilot", SeriesName = "Show", ParentIndexNumber = 2, IndexNumber = 7 };
        _sessions.Add(2, "192.168.1.20");
        _sessions.Add(3, "");
        _sessions.Add(4, null);
        _sessions.Add(5, "not an address");
        _sessions.Add(6, playing: false);
        _sessions.Add(7, "::ffff:192.168.1.21");
        var control = Control();

        var listed = Assert.Single(control.RemoteStreams()!);
        var result = await control.StopAsync(Admin);

        Assert.Equal(new RemoteStreamDto(
                "user1", "device1", "Show", 2, 7, "Pilot", T.Sess(1).ToString(), Guid.Empty.ToString("N"), "PluginInactive"),
            listed);
        Assert.Equal((1, 1), (result.Total, result.Stopped));
        Assert.Empty(result.NotConfirmed);
        var (sessionId, command) = Assert.Single(_sessions.Sent);
        Assert.Equal(("session1", PlaystateCommand.Stop, Admin.ToString("N")), (sessionId, command.Command, command.ControllingUserId));
    }

    [Fact]
    public async Task Without_remote_streams_nothing_is_sent()
    {
        _sessions.Add(1, "192.168.1.20");
        var watch = Stopwatch.StartNew();

        var result = await Control(TimeSpan.FromSeconds(30)).StopAsync(Admin);

        Assert.Equal((0, 0), (result.Total, result.Stopped));
        Assert.Empty(result.NotConfirmed);
        Assert.Empty(_sessions.Sent);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Only_an_observed_stop_counts()
    {
        _sessions.Add(1);
        // No remote control: the server accepts the command and nothing happens.
        _sessions.Add(2);
        _sessions.Add(3);
        _sessions.Add(4);
        _sessions.OnStop = session =>
        {
            switch (session.Id)
            {
                case "session1":
                    session.NowPlayingItem = null;
                    break;
                case "session3":
                    throw new InvalidOperationException("boom");
                case "session4":
                    _sessions.List.Remove(session);
                    break;
            }

            return Task.CompletedTask;
        };

        var result = await Control().StopAsync(Admin);

        Assert.Equal((4, 2), (result.Total, result.Stopped));
        Assert.Equal(new[] { "user2", "user3" }, result.NotConfirmed.Select(s => s.UserName));
        Assert.Equal(4, _sessions.Sent.Count);
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning).Message;
        Assert.Contains("user3", warning);
        Assert.Contains("session session3", warning);
    }

    [Fact]
    public async Task An_unconfirmed_stop_of_a_player_without_media_control_and_sibling_has_no_reason()
    {
        // As after a dropped connection.
        _sessions.Add(1).Capabilities = new ClientCapabilities();
        _sessions.OnStop = _ => Task.CompletedTask;

        var result = await Control().StopAsync(Admin);

        Assert.Equal((1, 0), (result.Total, result.Stopped));
        Assert.Null(Assert.Single(result.NotConfirmed).Reason);
    }

    [Fact]
    public async Task A_hanging_command_does_not_hold_up_the_answer_or_the_other_commands()
    {
        _sessions.Add(1);
        _sessions.Add(2);
        _sessions.OnStop = session =>
        {
            if (session.Id == "session1")
            {
                return new TaskCompletionSource().Task;
            }

            session.NowPlayingItem = null;
            return Task.CompletedTask;
        };

        var result = await Control().StopAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((2, 1), (result.Total, result.Stopped));
        Assert.Equal("user1", Assert.Single(result.NotConfirmed).UserName);
    }

    [Fact]
    public async Task A_stop_stays_confirmed_when_the_client_starts_again()
    {
        var first = _sessions.Add(1);
        _sessions.Add(2);
        var item = first.NowPlayingItem;
        _sessions.OnStop = session =>
        {
            if (session == first)
            {
                session.NowPlayingItem = null;
                _ = Task.Delay(100).ContinueWith(_ => first.NowPlayingItem = item, TaskScheduler.Default);
            }

            return Task.CompletedTask;
        };

        var result = await Control().StopAsync(Admin);

        Assert.NotNull(first.NowPlayingItem);
        Assert.Equal((2, 1), (result.Total, result.Stopped));
        Assert.Equal("user2", Assert.Single(result.NotConfirmed).UserName);
    }

    [Fact]
    public async Task A_client_that_starts_again_gets_the_saver_limit_even_before_the_stop_event()
    {
        var config = new PluginConfiguration();
        _reservations.ApplyConfiguration(config);
        Assert.Equal(10, _reservations.Acquire(T.Req(1, sourceMbps: 12))!.Mbps());
        _reservations.ApplyConfiguration(config.WithBandwidthSaver(true));
        var session = _sessions.Add(1);
        long? restarted = null;
        _sessions.OnStop = _ =>
        {
            // Already when the command arrives, so the reservation was marked before it was sent.
            restarted = _reservations.Acquire(T.Req(1, sourceMbps: 12))!.LimitBps;
            session.NowPlayingItem = null;
            return Task.CompletedTask;
        };

        await Control().StopAsync(Admin);

        Assert.Equal(2_500_000, restarted);
    }

    [Fact]
    public async Task Unreadable_sessions_are_not_reported_as_no_streams()
    {
        _sessions.Broken = true;
        var control = Control();

        Assert.Null(control.RemoteStreams());
        Assert.Null(control.RemoteStreams());
        Assert.Equal(1, _log.Count(LogLevel.Warning));
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StopAsync(Admin));
    }

    [Fact]
    public async Task Sessions_that_cannot_be_checked_after_the_commands_are_not_confirmed()
    {
        _sessions.Add(1);
        _sessions.Add(2);
        _sessions.OnStop = _ =>
        {
            _sessions.Broken = true;
            return Task.CompletedTask;
        };

        var result = await Control().StopAsync(Admin);

        Assert.Equal((2, 0), (result.Total, result.Stopped));
        Assert.Equal(new[] { "user1", "user2" }, result.NotConfirmed.Select(s => s.UserName));
        Assert.Equal(2, _sessions.Sent.Count);
        Assert.Equal(1, _log.Count(LogLevel.Warning));
    }

    private readonly ManualTime _time = new();

    private StreamControl Restarter()
    {
        _reservations.ApplyConfiguration(new PluginConfiguration());
        return new(_sessions.Manager, new Lookup(), _reservations, new PlaybackTracker(_time), _log, Wait, _time);
    }

    private long Grant(int n) => _reservations.Acquire(T.Req(n, item: n, sourceMbps: 12))!.LimitBps!.Value;

    /// <summary>A stream with a reservation that was reported as playing.</summary>
    private SessionInfo Streaming(int n)
    {
        var session = _sessions.Add(n);
        _reservations.ApplyConfiguration(new PluginConfiguration());
        Grant(n);
        _reservations.Confirm(T.Sess(n), T.Item(n), playSessionId: "old", started: true);
        return session;
    }

    /// <summary>What a client that obeys does: ask for a limit, then report the new playback.</summary>
    private Task Obey(SessionInfo session)
    {
        var n = _sessions.List.IndexOf(session) + 1;
        Grant(n);
        _reservations.Confirm(T.Sess(n), T.Item(n), playSessionId: "new", started: true);
        return Task.CompletedTask;
    }

    /// <summary>The wait for the client ends through the clock only.</summary>
    private async Task<RestartStreamsResponse> TimeOut(Task<RestartStreamsResponse> restart)
    {
        _time.Advance(TimeSpan.FromSeconds(14.9));
        Assert.False(restart.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(0.1));
        return await restart.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static (string, string?)[] Reasons(IReadOnlyList<RemoteStreamDto> streams) =>
        streams.Select(s => (s.UserName, s.Reason)).ToArray();

    [Fact]
    public async Task Each_session_gets_its_own_request_with_position_and_tracks()
    {
        var first = Streaming(1);
        first.PlayState.MediaSourceId = "source";
        first.PlayState.AudioStreamIndex = 2;
        first.PlayState.SubtitleStreamIndex = -1;
        Streaming(2);
        _sessions.OnPlay = Obey;

        // Answered without the clock moving: everything is confirmed.
        var result = await Restarter().RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((2, 2), (result.Total, result.Restarted));
        Assert.Empty(result.NotConfirmed);
        Assert.Empty(result.Skipped);
        Assert.Equal(new[] { "session1", "session2" }, _sessions.Played.Select(p => p.SessionId));
        var request = _sessions.Played[0].Request;
        Assert.Equal(
            (PlayCommand.PlayNow, T.Item(1), (long?)10_000_000, "source", (int?)2, (int?)-1, Admin),
            (request.PlayCommand, Assert.Single(request.ItemIds), request.StartPositionTicks, request.MediaSourceId,
                request.AudioStreamIndex, request.SubtitleStreamIndex, request.ControllingUserId));
        Assert.NotSame(request, _sessions.Played[1].Request);
        Assert.Equal(20_000_000, _sessions.Played[1].Request.StartPositionTicks);
        Assert.False(_reservations.IsRestarting(T.Sess(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_client_that_ignores_the_command_keeps_its_stream(bool saver)
    {
        Streaming(1);
        var control = Restarter();
        _reservations.ApplyConfiguration(new PluginConfiguration().WithBandwidthSaver(saver));

        var restart = control.RestartAsync(Admin);
        Assert.True(_reservations.IsRestarting(T.Sess(1)));
        Assert.Equal("Busy", Assert.Single(control.RemoteStreams()!).RestartBlocked);
        _reservations.Confirm(T.Sess(1), T.Item(1), playSessionId: "old");
        var result = await TimeOut(restart);

        Assert.Equal((1, 0), (result.Total, result.Restarted));
        Assert.Equal(new[] { ("user1", (string?)"KeepsPlaying") }, Reasons(result.NotConfirmed));
        Assert.Null(Assert.Single(control.RemoteStreams()!).RestartBlocked);
        // A later seek reuses the limit.
        Assert.Equal(10_000_000, Grant(1));
    }

    [Fact]
    public async Task A_request_without_a_report_is_not_confirmed()
    {
        Streaming(1);
        _sessions.OnPlay = _ =>
        {
            Grant(1);
            return Task.CompletedTask;
        };

        var result = await TimeOut(Restarter().RestartAsync(Admin));

        Assert.Equal(new[] { ("user1", (string?)"NotReported") }, Reasons(result.NotConfirmed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_request_nothing_is_claimed_about_a_stream_that_is_gone(bool broken)
    {
        var session = Streaming(1);
        var restart = Restarter().RestartAsync(Admin);
        if (broken)
        {
            _sessions.Broken = true;
        }
        else
        {
            session.NowPlayingItem = null;
        }

        var result = await TimeOut(restart);

        Assert.Equal(new[] { ("user1", (string?)"Unknown") }, Reasons(result.NotConfirmed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_failing_client_does_not_hold_up_the_others(bool hangs)
    {
        Streaming(1);
        Streaming(2);
        Streaming(3);
        _sessions.OnPlay = session => session.Id != "session2" ? Obey(session)
            : hangs ? new TaskCompletionSource().Task
            : throw new ArgumentException("not allowed to play");

        var restart = Restarter().RestartAsync(Admin);
        // A command that throws leaves nothing to wait for.
        var result = hangs ? await TimeOut(restart) : await restart.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((3, 2), (result.Total, result.Restarted));
        Assert.Equal(new[] { ("user2", (string?)(hangs ? "KeepsPlaying" : "SendFailed")) }, Reasons(result.NotConfirmed));
        Assert.False(_reservations.IsRestarting(T.Sess(2)));
        if (hangs)
        {
            // It must not arrive after the answer. Its warning is written on its own time.
            Assert.True(_sessions.Played[1].Token.IsCancellationRequested);
        }
        else
        {
            var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning).Message;
            Assert.Contains("user2", warning);
            Assert.Contains("session session2", warning);
        }
    }

    [Fact]
    public async Task Streams_that_cannot_be_restarted_get_no_command()
    {
        Streaming(1);
        Streaming(2).PlayState.IsPaused = true;
        Streaming(3).PlayState.PositionTicks = null;
        _sessions.Add(4, "192.168.1.20");
        _sessions.OnPlay = Obey;

        var result = await Restarter().RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((1, 1), (result.Total, result.Restarted));
        Assert.Equal(new[] { ("user2", (string?)"Paused"), ("user3", "PositionUnknown") }, Reasons(result.Skipped));
        Assert.Equal("session1", Assert.Single(_sessions.Played).SessionId);
    }

    [Fact]
    public async Task An_inactive_plugin_restarts_nothing_but_still_stops()
    {
        _sessions.Add(1);
        var control = Control();

        var result = await control.RestartAsync(Admin);

        Assert.Equal((0, 0), (result.Total, result.Restarted));
        Assert.Equal(new[] { ("user1", (string?)"PluginInactive") }, Reasons(result.Skipped));
        Assert.Empty(_sessions.Played);
        Assert.Equal(1, (await control.StopAsync(Admin)).Stopped);
    }

    [Fact]
    public async Task A_single_action_affects_only_its_session()
    {
        Streaming(1);
        Streaming(2);
        _sessions.OnPlay = Obey;
        var control = Restarter();

        var restarted = await control.RestartAsync(Admin, T.Sess(2), T.Item(2));
        var stopped = await control.StopAsync(Admin, T.Sess(2), T.Item(2));

        Assert.Equal(("user2", 1), (restarted!.Value.Stream.UserName, restarted.Value.Response.Restarted));
        Assert.Equal(("user2", 1, 1), (stopped!.Value.Stream.UserName, stopped.Value.Response.Total, stopped.Value.Response.Stopped));
        Assert.Equal("session2", Assert.Single(_sessions.Played).SessionId);
        Assert.Equal("session2", Assert.Single(_sessions.Sent).SessionId);
    }

    [Fact]
    public async Task A_single_action_needs_the_session_to_play_exactly_that_item()
    {
        Streaming(1);
        _sessions.Add(2, "192.168.1.20");
        var control = Restarter();

        Assert.Null(await control.RestartAsync(Admin, T.Sess(1), T.Item(2)));
        Assert.Null(await control.StopAsync(Admin, T.Sess(1), T.Item(2)));
        Assert.Null(await control.RestartAsync(Admin, T.Sess(2), T.Item(2)));
        Assert.Null(await control.StopAsync(Admin, T.Sess(2), T.Item(2)));
        Assert.Empty(_sessions.Played);
        Assert.Empty(_sessions.Sent);
    }

    [Fact]
    public async Task A_second_restart_is_busy_and_a_stop_wins()
    {
        Streaming(1);
        var control = Restarter();
        var restart = control.RestartAsync(Admin);

        var second = await control.RestartAsync(Admin);
        var stop = await control.StopAsync(Admin);
        var result = await restart.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { ("user1", (string?)"Busy") }, Reasons(second.Skipped));
        Assert.Single(_sessions.Played);
        // The old playback is gone, but the restart was pending: the new one may still start.
        Assert.Equal((1, 0), (stop.Total, stop.Stopped));
        Assert.Equal(new[] { ("user1", (string?)"Restarting") }, Reasons(stop.NotConfirmed));
        Assert.Equal(new[] { ("user1", (string?)"Stopped") }, Reasons(result.NotConfirmed));
        // The mark of the stop survived: the old limit is not reused.
        _reservations.ApplyConfiguration(new PluginConfiguration().WithBandwidthSaver(true));
        Assert.Equal(2_500_000, Grant(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_while_the_app_switches_over_reaches_it_but_is_not_confirmed(bool single)
    {
        Streaming(1);
        var control = Restarter();
        _sessions.OnPlay = session =>
        {
            // The old playback has stopped, the new one is not reported yet.
            session.NowPlayingItem = null;
            Grant(1);
            return Task.CompletedTask;
        };
        var restart = control.RestartAsync(Admin);
        Assert.Null(await control.StopAsync(Admin, T.Sess(1), T.Item(2)));

        var stop = single
            ? (await control.StopAsync(Admin, T.Sess(1), T.Item(1)))!.Value.Response
            : await control.StopAsync(Admin);
        var result = await restart.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((1, 0), (stop.Total, stop.Stopped));
        Assert.Equal(new[] { ("user1", (string?)"Restarting") }, Reasons(stop.NotConfirmed));
        Assert.Equal(PlaystateCommand.Stop, Assert.Single(_sessions.Sent).Command.Command);
        Assert.Equal(new[] { ("user1", (string?)"Stopped") }, Reasons(result.NotConfirmed));
        // No restart is waiting any more, so there is nothing left to stop.
        Assert.Null(await control.StopAsync(Admin, T.Sess(1), T.Item(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_never_reaches_local_playback_during_a_pending_restart(bool single)
    {
        var session = Streaming(1);
        var control = Restarter();
        _sessions.OnPlay = _ =>
        {
            // The device moved to the local network and plays there.
            session.RemoteEndPoint = "192.168.1.20";
            return Task.CompletedTask;
        };
        var restart = control.RestartAsync(Admin);

        if (single)
        {
            Assert.Null(await control.StopAsync(Admin, T.Sess(1), T.Item(1)));
        }
        else
        {
            Assert.Equal(0, (await control.StopAsync(Admin)).Total);
        }

        Assert.Empty(_sessions.Sent);
        await TimeOut(restart);
    }

    [Fact]
    public async Task A_stop_between_the_commands_cancels_the_ones_not_sent_yet()
    {
        Streaming(1);
        Streaming(2);
        var control = Restarter();
        Task<StopStreamsResponse>? stop = null;
        _sessions.OnPlay = _ =>
        {
            stop = control.StopAsync(Admin);
            return Task.CompletedTask;
        };

        var result = await control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));
        await stop!;

        Assert.Equal("session1", Assert.Single(_sessions.Played).SessionId);
        Assert.Equal(new[] { ("user1", (string?)"Stopped"), ("user2", "Stopped") }, Reasons(result.NotConfirmed));
    }

    public enum Change
    {
        Ended,
        OtherItem,
        Gone,
    }

    private void Apply(Change change, SessionInfo session)
    {
        switch (change)
        {
            case Change.Ended:
                session.NowPlayingItem = null;
                break;
            case Change.OtherItem:
                session.NowPlayingItem = new BaseItemDto { Id = T.Item(9), MediaType = MediaType.Video };
                session.PlayState.PositionTicks = 5;
                break;
            default:
                _sessions.List.Remove(session);
                break;
        }
    }

    /// <summary>Runs the action when the session is checked for a restart.</summary>
    private static void OnCheck(SessionInfo session, Action action) => session.SessionControllers = new[]
    {
        PluginConfigurationTests.Fake.Create<ISessionController>((_, _) =>
        {
            action();
            return true;
        }),
    };

    [Theory]
    [InlineData(Change.Ended, false)]
    [InlineData(Change.OtherItem, false)]
    [InlineData(Change.Gone, false)]
    [InlineData(Change.Ended, true)]
    [InlineData(Change.OtherItem, true)]
    [InlineData(Change.Gone, true)]
    public async Task A_stream_that_changes_before_its_command_is_left_out(Change change, bool afterTheFirstCommand)
    {
        var first = Streaming(1);
        var second = Streaming(2);
        if (!afterTheFirstCommand)
        {
            OnCheck(first, () => Apply(change, second));
        }

        _sessions.OnPlay = session =>
        {
            if (afterTheFirstCommand)
            {
                Apply(change, second);
            }

            return Obey(session);
        };

        var result = await Restarter().RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("session1", Assert.Single(_sessions.Played).SessionId);
        Assert.Equal((1, 1), (result.Total, result.Restarted));
        Assert.Empty(result.NotConfirmed);
        Assert.Empty(result.Skipped);
        Assert.False(_reservations.IsRestarting(T.Sess(2)));
    }

    [Fact]
    public async Task A_single_restart_of_a_stream_that_just_ended_finds_nothing()
    {
        var session = Streaming(1);
        OnCheck(session, () => session.NowPlayingItem = null);

        Assert.Null(await Restarter().RestartAsync(Admin, T.Sess(1), T.Item(1)));
        Assert.Empty(_sessions.Played);
    }

    [Fact]
    public async Task Nothing_stays_busy_after_a_failure()
    {
        Streaming(1);
        // Cannot be checked, after the restart of the first one was begun.
        Streaming(2).SessionControllers = null;
        var control = Restarter();

        await Assert.ThrowsAnyAsync<Exception>(() => control.RestartAsync(Admin));

        Assert.Empty(_sessions.Played);
        Assert.False(_reservations.IsRestarting(T.Sess(1)));
    }

    /// <summary>192.168.0.0/16 is the local network.</summary>
    private sealed class Lookup : IJellyfinLookup
    {
        public bool IsRemote(IPAddress address) => !address.ToString().StartsWith("192.168.", StringComparison.Ordinal);

        public string GetUserName(Guid userId) => string.Empty;

        public ItemSummary? GetItem(Guid itemId, string? mediaSourceId) => null;
    }
}
