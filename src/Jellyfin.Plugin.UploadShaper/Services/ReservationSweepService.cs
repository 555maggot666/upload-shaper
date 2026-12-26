using System.Net;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>
/// Connects the <see cref="ReservationService"/> to the Jellyfin runtime: configuration changes,
/// playback events of the sessions and a reconciliation every 15 seconds (repairs missed events). Remote streams that
/// play without a reservation are taken over by both.
/// </summary>
public sealed class ReservationSweepService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private readonly ReservationService _reservations;
    private readonly ISessionManager _sessions;
    private readonly IJellyfinLookup _lookup;
    private readonly PlaybackTracker _tracker;
    private readonly ILogger<ReservationSweepService> _logger;
    private readonly LogThrottle _throttle = new();

    public ReservationSweepService(ReservationService reservations, ISessionManager sessions, IJellyfinLookup lookup, PlaybackTracker tracker, ILogger<ReservationSweepService> logger)
    {
        _reservations = reservations;
        _sessions = sessions;
        _lookup = lookup;
        _tracker = tracker;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Subscribe();
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                _reservations.Sweep(PlayingSessions);
            }
        }
        catch (OperationCanceledException)
        {
            // The service is stopping.
        }
        finally
        {
            Unsubscribe();
        }
    }

    private void Subscribe()
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
            Run("Configuration", () => _reservations.ApplyConfiguration(plugin.Configuration));
        }
        else
        {
            _reservations.ReportInitializationFailure("The plugin instance is missing, streams and downloads are not limited.");
        }

        _sessions.PlaybackStart += OnPlaybackStart;
        _sessions.PlaybackProgress += OnPlaybackProgress;
        _sessions.PlaybackStopped += OnPlaybackStopped;
        _sessions.SessionEnded += OnSessionEnded;
    }

    private void Unsubscribe()
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        _sessions.PlaybackStart -= OnPlaybackStart;
        _sessions.PlaybackProgress -= OnPlaybackProgress;
        _sessions.PlaybackStopped -= OnPlaybackStopped;
        _sessions.SessionEnded -= OnSessionEnded;
    }

    public override void Dispose()
    {
        Unsubscribe();
        base.Dispose();
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration configuration) =>
        Run("Configuration", () =>
        {
            if (configuration is PluginConfiguration config)
            {
                _reservations.ApplyConfiguration(config);
            }
        });

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) => OnPlaybackActive(e, started: true);

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) => OnPlaybackActive(e, started: false);

    private void OnPlaybackActive(PlaybackProgressEventArgs e, bool started) =>
        Run("Playback", () =>
        {
            if (KeyOf(e, "Playback") is { } key)
            {
                // First, so that the session is read with this report.
                _tracker.Report(key, e, started);

                // The session is current; the start event never says "paused" and arrives late.
                var paused = e.Session?.PlayState?.IsPaused ?? e.IsPaused;
                var playSessionId = PlaySessionId(e);
                var stream = e.Session is { } session ? Read(session) : null;
                var reported = stream is not null && e.Item?.Id == stream.ItemId;
                _reservations.Confirm(key, e.Item?.Id, PausedSince(paused, e.Session), playSessionId, started, reported ? stream!.Direct : null);

                // What the session plays now counts: a report that arrives after the stop finds nothing to take over.
                if (stream is not null)
                {
                    _reservations.Adopt(stream with { PlaySessionId = reported ? playSessionId : null, JustStarted = started && reported });
                }
            }
        });

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) =>
        Run("Playback stop", () =>
        {
            if (KeyOf(e, "Playback stop") is not { } key)
            {
                return;
            }

            // A late stop of a replaced play must not reach the reservation.
            var itemId = e.Item?.Id ?? e.MediaInfo?.Id;
            var playSessionId = PlaySessionId(e);
            if (_tracker.Stopped(key, itemId, playSessionId))
            {
                _reservations.BeginRelease(key, e.Item?.Id, playSessionId: playSessionId);
            }
            else
            {
                _logger.LogDebug("Upload Shaper: Ignored a late stop of item {ItemId}, play session {PlaySessionId}.", itemId, playSessionId);
            }
        });

    private void OnSessionEnded(object? sender, SessionEventArgs e) =>
        Run("Session end", () =>
        {
            if (e.SessionInfo is { DeviceId: not null } session)
            {
                _tracker.Ended(session);
                // A dropped connection is not a stop.
                _reservations.BeginRelease(new SessionKey(session.UserId, session.DeviceId), null, lost: true);
            }
            else
            {
                _logger.LogDebug("Upload Shaper: Ignored a session end without a device ID.");
            }
        });

    private static string? PlaySessionId(PlaybackProgressEventArgs e) =>
        string.IsNullOrEmpty(e.PlaySessionId) ? null : e.PlaySessionId;

    // Jellyfin's session times are UTC without saying so.
    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));

    // LastPausedDate stays after a stop, so it may be old: the allocator only takes it as a hint.
    private static DateTimeOffset? PausedSince(bool paused, SessionInfo? session)
    {
        if (!paused)
        {
            return null;
        }

        return session?.LastPausedDate is { } at ? Utc(at) : DateTimeOffset.UtcNow;
    }

    /// <summary>What the session plays; null without an item or a device ID.</summary>
    private PlayingStream? Read(SessionInfo session)
    {
        if (session.DeviceId is not { } deviceId || _tracker.Of(session) is not { } playback)
        {
            return null;
        }

        var item = playback.Item;
        return new PlayingStream(
            new SessionKey(session.UserId, deviceId),
            item.Id,
            IsRemote(session),
            PausedSince(playback.Paused, session),
            Utc(session.LastPlaybackCheckIn),
            playback.Method == PlayMethod.Transcode && session.TranscodingInfo?.Bitrate is > 0 and var bitrate ? bitrate : null,
            () => _lookup.GetItem(item.Id, playback.MediaSourceId)?.SourceBps,
            session.UserName ?? string.Empty,
            session.DeviceName ?? string.Empty,
            session.Client ?? string.Empty,
            item.Name ?? string.Empty,
            Direct: playback.Method is { } method ? method != PlayMethod.Transcode : null);
    }

    // An address that cannot be judged counts as local, so the stream is not taken over; the reconciliation still sees it.
    private bool IsRemote(SessionInfo session)
    {
        try
        {
            if (IPAddress.TryParse(session.RemoteEndPoint, out _))
            {
                return _lookup.IsRemoteSession(session);
            }

            if (_throttle.ShouldLog("address" + session.UserId + session.DeviceId))
            {
                _logger.LogWarning(
                    "Upload Shaper: Unreadable address of user {User}, device {Device}: '{EndPoint}'. Its stream counts as local.",
                    session.UserName, session.DeviceName, session.RemoteEndPoint);
            }
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog("remote" + ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(
                    ex, "Upload Shaper: Could not check whether user {User}, device {Device} at '{EndPoint}' is remote. Its stream counts as local.",
                    session.UserName, session.DeviceName, session.RemoteEndPoint);
            }
        }

        return false;
    }

    /// <summary>What the reconciliation compares the reservations with.</summary>
    public Dictionary<SessionKey, PlayingStream> PlayingSessions()
    {
        var playing = new Dictionary<SessionKey, PlayingStream>();
        foreach (var session in _sessions.Sessions)
        {
            if (Read(session) is not { } stream)
            {
                if (session.DeviceId is null && _tracker.Of(session) is not null)
                {
                    _logger.LogDebug("Upload Shaper: Ignored a playing session without a device ID during reconciliation.");
                }
            }
            // Of several sessions with the same user and device a remote one counts, else the one that reported last.
            else if (!playing.TryGetValue(stream.Session, out var other)
                || (stream.IsRemote == other.IsRemote ? other.ReportedAt <= stream.ReportedAt : stream.IsRemote))
            {
                playing[stream.Session] = stream;
            }
        }

        return playing;
    }

    private SessionKey? KeyOf(PlaybackProgressEventArgs e, string what)
    {
        var userId = e.Users?.FirstOrDefault()?.Id ?? e.Session?.UserId ?? Guid.Empty;
        var deviceId = e.DeviceId ?? e.Session?.DeviceId;
        if (userId == Guid.Empty || deviceId is null)
        {
            _logger.LogDebug("Upload Shaper: {What} event without a user or device ID ignored.", what);
            return null;
        }

        return new SessionKey(userId, deviceId);
    }

    /// <summary>Event handlers and reconciliation must never throw.</summary>
    private void Run(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog(what + ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: {What} failed.", what);
            }
        }
    }
}
