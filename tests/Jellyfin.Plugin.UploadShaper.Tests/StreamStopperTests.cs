using System.Diagnostics;
using System.Net;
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

/// <summary>Sessions of a fake <see cref="ISessionManager"/>; by default every client obeys a stop.</summary>
internal sealed class FakeSessions
{
    public const string Remote = "203.0.113.5";

    public FakeSessions()
    {
        Manager = PluginConfigurationTests.Fake.Create<ISessionManager>((method, args) => method.Name switch
        {
            "get_Sessions" => Broken ? throw new InvalidOperationException("broken sessions") : List.ToList(),
            nameof(ISessionManager.SendPlaystateCommand) => Send((string)args[1]!, (PlaystateRequest)args[2]!),
            var name when name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal) =>
                Subscribe(name, args[0]!),
            _ => throw new NotSupportedException(method.Name),
        });
    }

    public ISessionManager Manager { get; }

    public List<SessionInfo> List { get; } = new();

    public List<(string SessionId, PlaystateRequest Command)> Sent { get; } = new();

    public bool Broken { get; set; }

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
            NowPlayingItem = playing ? new BaseItemDto { Id = T.Item(n), Name = "item" + n } : null,
        };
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

    private Task Send(string sessionId, PlaystateRequest command)
    {
        Sent.Add((sessionId, command));
        return OnStop(List.Single(s => s.Id == sessionId));
    }
}

public class StreamStopperTests
{
    private static readonly Guid Admin = new(7, 0, 0, new byte[8]);
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(600);

    private readonly FakeSessions _sessions = new();
    private readonly ListLogger<StreamStopper> _log = new();
    private readonly ReservationService _reservations = new(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter());

    private StreamStopper Stopper(TimeSpan? wait = null) => new(_sessions.Manager, new Lookup(), _reservations, _log, wait ?? Wait);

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
        var stopper = Stopper();

        var listed = Assert.Single(stopper.RemoteStreams()!);
        var result = await stopper.StopAsync(Admin);

        Assert.Equal(new Api.RemoteStreamDto("user1", "device1", "Show", 2, 7, "Pilot"), listed);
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

        var result = await Stopper(TimeSpan.FromSeconds(30)).StopAsync(Admin);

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

        var result = await Stopper().StopAsync(Admin);

        Assert.Equal((4, 2), (result.Total, result.Stopped));
        Assert.Equal(new[] { "user2", "user3" }, result.NotConfirmed.Select(s => s.UserName));
        Assert.Equal(4, _sessions.Sent.Count);
        Assert.Contains("user3", Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning).Message);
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

        var result = await Stopper().StopAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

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

        var result = await Stopper().StopAsync(Admin);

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

        await Stopper().StopAsync(Admin);

        Assert.Equal(2_500_000, restarted);
    }

    [Fact]
    public async Task Unreadable_sessions_are_not_reported_as_no_streams()
    {
        _sessions.Broken = true;
        var stopper = Stopper();

        Assert.Null(stopper.RemoteStreams());
        Assert.Null(stopper.RemoteStreams());
        Assert.Equal(1, _log.Count(LogLevel.Warning));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stopper.StopAsync(Admin));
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

        var result = await Stopper().StopAsync(Admin);

        Assert.Equal((2, 0), (result.Total, result.Stopped));
        Assert.Equal(new[] { "user1", "user2" }, result.NotConfirmed.Select(s => s.UserName));
        Assert.Equal(2, _sessions.Sent.Count);
        Assert.Equal(1, _log.Count(LogLevel.Warning));
    }

    /// <summary>192.168.0.0/16 is the local network.</summary>
    private sealed class Lookup : IJellyfinLookup
    {
        public bool IsRemote(IPAddress address) => !address.ToString().StartsWith("192.168.", StringComparison.Ordinal);

        public string GetUserName(Guid userId) => string.Empty;

        public ItemSummary? GetItem(Guid itemId, string? mediaSourceId) => null;
    }
}
