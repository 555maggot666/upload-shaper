using System.Diagnostics;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Core;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>Lists and stops the streams of remote clients.</summary>
public sealed class StreamStopper
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    private readonly ISessionManager _sessions;
    private readonly IJellyfinLookup _lookup;
    private readonly ReservationService _reservations;
    private readonly ILogger<StreamStopper> _logger;
    private readonly TimeSpan _wait;
    private readonly LogThrottle _throttle = new();

    public StreamStopper(ISessionManager sessions, IJellyfinLookup lookup, ReservationService reservations, ILogger<StreamStopper> logger, TimeSpan? wait = null)
    {
        _sessions = sessions;
        _lookup = lookup;
        _reservations = reservations;
        _logger = logger;
        _wait = wait ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>What <see cref="StopAsync"/> would stop now; null if the sessions cannot be read.</summary>
    public IReadOnlyList<RemoteStreamDto>? RemoteStreams()
    {
        try
        {
            return Playing().Select(p => p.Stream).ToList();
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog(ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not read the sessions, the status omits the remote streams.");
            }

            return null;
        }
    }

    /// <summary>
    /// Sends a stop to every playing remote session and waits until they stopped. A client may ignore the command, so only
    /// a session that is gone or no longer playing counts as stopped.
    /// </summary>
    public async Task<StopStreamsResponse> StopAsync(Guid adminId)
    {
        var targets = Playing();
        foreach (var (session, stream) in targets)
        {
            // Before the command: the client may start again at once and must not get the old limit.
            if (session.DeviceId is { } deviceId)
            {
                _reservations.RequestStop(new SessionKey(session.UserId, deviceId));
            }

            // Not awaited: it never throws, and a hanging client must not delay the others.
            _ = SendStopAsync(session.Id, stream, adminId);
        }

        var pending = targets.ToList();
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                var playing = _sessions.Sessions.Where(s => s.NowPlayingItem is not null).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                pending.RemoveAll(p => !playing.Contains(p.Session.Id));
                if (pending.Count == 0 || Stopwatch.GetElapsedTime(started) >= _wait)
                {
                    break;
                }

                await Task.Delay(Interval).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // The commands are out: answer with what was confirmed so far, so the stop is still reported and logged.
            _logger.LogWarning(ex, "Upload Shaper: Could not check which streams stopped.");
        }

        return new StopStreamsResponse(targets.Count, targets.Count - pending.Count, pending.Select(p => p.Stream).ToList());
    }

    private async Task SendStopAsync(string sessionId, RemoteStreamDto stream, Guid adminId)
    {
        try
        {
            var command = new PlaystateRequest { Command = PlaystateCommand.Stop, ControllingUserId = adminId.ToString("N") };
            // No controlling session: the endpoint is for administrators only, there is nothing to check.
            await _sessions.SendPlaystateCommand(string.Empty, sessionId, command, CancellationToken.None)
                .WaitAsync(_wait).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not send the stop command to {User} ({Device}).", stream.UserName, stream.DeviceName);
        }
    }

    private List<(SessionInfo Session, RemoteStreamDto Stream)> Playing()
    {
        var result = new List<(SessionInfo, RemoteStreamDto)>();
        foreach (var session in _sessions.Sessions)
        {
            if (session.NowPlayingItem is { } item && _lookup.IsRemoteSession(session))
            {
                result.Add((session, new RemoteStreamDto(
                    session.UserName ?? string.Empty,
                    session.DeviceName ?? string.Empty,
                    item.SeriesName,
                    item.ParentIndexNumber,
                    item.IndexNumber,
                    item.Name)));
            }
        }

        return result;
    }
}
