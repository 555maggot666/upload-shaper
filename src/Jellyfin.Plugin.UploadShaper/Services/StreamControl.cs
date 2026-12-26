using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Core;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>Lists, stops and restarts the streams of remote clients.</summary>
public sealed class StreamControl
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a restart waits for the client.</summary>
    private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(15);

    private readonly ISessionManager _sessions;
    private readonly IJellyfinLookup _lookup;
    private readonly ReservationService _reservations;
    private readonly ILogger<StreamControl> _logger;
    private readonly TimeSpan _wait;
    private readonly TimeProvider _time;
    private readonly LogThrottle _throttle = new();

    // The restarts whose command is out, so that a stop also reaches an app that is just switching over.
    private readonly ConcurrentDictionary<PendingRestart, Target> _restarting = new();

    public StreamControl(ISessionManager sessions, IJellyfinLookup lookup, ReservationService reservations, ILogger<StreamControl> logger, TimeSpan? wait = null, TimeProvider? time = null)
    {
        _sessions = sessions;
        _lookup = lookup;
        _reservations = reservations;
        _logger = logger;
        _wait = wait ?? TimeSpan.FromSeconds(5);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The playing remote sessions, each with what keeps it from being restarted; null if the sessions cannot be read.
    /// </summary>
    public IReadOnlyList<RemoteStreamDto>? RemoteStreams()
    {
        try
        {
            return Playing().Select(t => t.Stream with { RestartBlocked = Check(t)?.ToString() }).ToList();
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
    /// a session that is gone or no longer playing counts as stopped. A session with a pending restart is never counted once
    /// it plays nothing: the new playback can still start. One that already plays nothing gets the stop as well.
    /// </summary>
    public async Task<StopStreamsResponse> StopAsync(Guid adminId) => await StopAsync(adminId, Stoppable()).ConfigureAwait(false);

    /// <summary>
    /// Like <see cref="StopAsync(Guid)"/> for one stream. Null, without a command, if the session neither plays the item nor
    /// is switching over to it.
    /// </summary>
    public async Task<(RemoteStreamDto Stream, StopStreamsResponse Response)?> StopAsync(Guid adminId, SessionKey key, Guid itemId) =>
        Matching(Stoppable(), key, itemId) is { Count: > 0 } targets
            ? (targets[0].Stream, await StopAsync(adminId, targets).ConfigureAwait(false))
            : null;

    /// <summary>
    /// Tells every playing remote session that can be restarted to play its item again, so that it gets a new limit. Restarted
    /// counts only if the client asked for the limit and reported the playback within 15 seconds.
    /// </summary>
    public async Task<RestartStreamsResponse> RestartAsync(Guid adminId) => await RestartAsync(adminId, Playing()).ConfigureAwait(false);

    /// <summary>
    /// Like <see cref="RestartAsync(Guid)"/> for one stream. Null, without a command, if the session does not play the item.
    /// </summary>
    public async Task<(RemoteStreamDto Stream, RestartStreamsResponse Response)?> RestartAsync(Guid adminId, SessionKey key, Guid itemId)
    {
        if (Matching(Playing(), key, itemId) is not { Count: > 0 } targets)
        {
            return null;
        }

        var response = await RestartAsync(adminId, targets).ConfigureAwait(false);
        // Neither told nor skipped: it ended, or changed its item, before the command.
        return response is { Total: 0, Skipped.Count: 0 } ? null : (targets[0].Stream, response);
    }

    private async Task<StopStreamsResponse> StopAsync(Guid adminId, List<Target> targets)
    {
        foreach (var target in targets)
        {
            // Before the command: the client may start again at once and must not get the old limit.
            if (target.Key is { } key)
            {
                _reservations.RequestStop(key);
            }

            // Not awaited: it never throws, and a hanging client must not delay the others.
            _ = SendStopAsync(target.Session.Id, target.Stream, adminId);
        }

        var pending = targets.ToList();
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                var playing = _sessions.Sessions.Where(s => s.NowPlayingItem is not null).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
                pending.RemoveAll(p => !p.Switching && !p.RestartPending && !playing.Contains(p.Session.Id));
                // Only a pending restart can be left without playback here.
                pending = pending.Select(p => playing.Contains(p.Session.Id) ? p : p with { Switching = true }).ToList();
                // For a switching session there is nothing to wait for.
                if (pending.All(p => p.Switching) || Stopwatch.GetElapsedTime(started) >= _wait)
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

        return new StopStreamsResponse(
            targets.Count,
            targets.Count - pending.Count,
            pending.Select(p => p.Switching ? p.Stream with { Reason = "Restarting" } : p.Stream).ToList());
    }

    private async Task<RestartStreamsResponse> RestartAsync(Guid adminId, List<Target> targets)
    {
        var told = new List<(Target Target, PendingRestart Restart)>();
        var skipped = new List<RemoteStreamDto>();
        try
        {
            // Every restart is begun before the first command, so that a stop in between cancels them all.
            foreach (var target in targets)
            {
                var block = Check(target);
                // Asked after reading the session: one that ended or plays something else now is left out, not judged.
                if (!StillPlays(target))
                {
                    continue;
                }

                var restart = block is null ? _reservations.BeginRestart(target.Key!.Value, target.ItemId) : null;
                if (restart is null)
                {
                    skipped.Add(target.Stream with { Reason = (block ?? RestartBlock.Busy).ToString() });
                    continue;
                }

                told.Add((target, restart));
            }

            foreach (var (target, restart) in told.ToList())
            {
                // A stop may have ended the restart meanwhile; it wins.
                if (restart.Completion.IsCompleted)
                {
                    continue;
                }

                // Read right before sending. One per session: the server changes the request it is given.
                var state = target.Session.PlayState;
                var request = new PlayRequest
                {
                    PlayCommand = PlayCommand.PlayNow,
                    ItemIds = new[] { target.ItemId },
                    StartPositionTicks = state?.PositionTicks,
                    MediaSourceId = state?.MediaSourceId,
                    AudioStreamIndex = state?.AudioStreamIndex,
                    SubtitleStreamIndex = state?.SubtitleStreamIndex,
                    ControllingUserId = adminId,
                };
                // Asked after reading: the position must be one of this item, and a restart never begins at zero by accident.
                var plays = StillPlays(target);
                if (!plays || request.StartPositionTicks is null)
                {
                    _reservations.EndRestart(restart);
                    told.Remove((target, restart));
                    if (plays)
                    {
                        skipped.Add(target.Stream with { Reason = nameof(RestartBlock.PositionUnknown) });
                    }

                    continue;
                }

                _restarting[restart] = target;
                // Not awaited: it never throws, and a hanging client must not delay the others.
                _ = SendRestartAsync(target, restart, request);
            }

            await Task.WhenAll(told.Select(t => t.Restart.Completion)).WaitAsync(RestartWait, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Those still pending are reported as not confirmed.
        }
        finally
        {
            // Also after a failure: no session may stay busy, and an unused mark must not outlive the answer.
            foreach (var (_, restart) in told)
            {
                _reservations.EndRestart(restart);
                _restarting.TryRemove(restart, out _);
            }
        }

        var playing = PlayingItems();
        var notConfirmed = new List<RemoteStreamDto>();
        foreach (var (target, restart) in told)
        {
            var reason = _reservations.EndRestart(restart) switch
            {
                RestartResult.Confirmed => null,
                RestartResult.NotReported => "NotReported",
                RestartResult.Stopped => "Stopped",
                RestartResult.SendFailed => "SendFailed",
                // Without a new request the stream is untouched; that it still plays is only said if it does.
                _ => playing.Contains((target.Session.Id, target.ItemId)) ? "KeepsPlaying" : "Unknown",
            };
            if (reason is not null)
            {
                notConfirmed.Add(target.Stream with { Reason = reason });
            }
        }

        return new RestartStreamsResponse(told.Count, told.Count - notConfirmed.Count, notConfirmed, skipped);
    }

    // Empty if the sessions cannot be read: the commands are out, the restart must still be reported and logged.
    private HashSet<(string SessionId, Guid ItemId)> PlayingItems()
    {
        try
        {
            return _sessions.Sessions.Where(s => s.NowPlayingItem is not null).Select(s => (s.Id, s.NowPlayingItem.Id)).ToHashSet();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not check which streams still play.");
            return new HashSet<(string, Guid)>();
        }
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

    private async Task SendRestartAsync(Target target, PendingRestart restart, PlayRequest request)
    {
        // Cancelled when the wait is over: the command must not arrive after "not confirmed" was answered. Never bound to
        // the HTTP request, and without a controlling session like the stop.
        using var timeout = new CancellationTokenSource(RestartWait, _time);
        try
        {
            await _sessions.SendPlayCommand(string.Empty, target.Session.Id, request, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not send the restart command to {User} ({Device}).", target.Stream.UserName, target.Stream.DeviceName);
            // Nothing to wait for. A command that only hung until the wait was over counts as unanswered, not as failed.
            _reservations.EndRestart(restart, sendFailed: !timeout.IsCancellationRequested);
        }
    }

    private RestartBlock? Check(Target target) =>
        RestartCheck.Of(target.Session, _reservations.Active, target.Key is { } key && _reservations.IsRestarting(key));

    private static List<Target> Matching(List<Target> targets, SessionKey key, Guid itemId) =>
        targets.Where(t => t.Key == key && t.ItemId == itemId).ToList();

    private bool StillPlays(Target target) =>
        _sessions.Sessions.Any(s => s.Id == target.Session.Id && s.NowPlayingItem?.Id == target.ItemId);

    // The playing remote sessions and those without playback because their app is switching over to a restarted one.
    private List<Target> Stoppable()
    {
        // Read first: a session that reports its new playback meanwhile is then found as playing.
        var restarting = _restarting.Where(r => !r.Key.Completion.IsCompleted).Select(r => r.Value).ToList();
        var pending = restarting.Select(t => t.Session.Id).ToHashSet(StringComparer.Ordinal);
        var targets = Playing().Select(t => t with { RestartPending = pending.Contains(t.Session.Id) }).ToList();
        var listed = targets.Select(t => t.Session.Id).ToHashSet(StringComparer.Ordinal);
        targets.AddRange(restarting
            .Where(t => !listed.Contains(t.Session.Id) && _sessions.Sessions.Any(s => s.Id == t.Session.Id && s.NowPlayingItem is null))
            .Select(t => t with { Switching = true }));
        return targets;
    }

    private List<Target> Playing()
    {
        var result = new List<Target>();
        foreach (var session in _sessions.Sessions)
        {
            if (session.NowPlayingItem is { } item && _lookup.IsRemoteSession(session))
            {
                SessionKey? key = session.DeviceId is { Length: > 0 } device ? new SessionKey(session.UserId, device) : null;
                result.Add(new Target(session, key, item.Id, new RemoteStreamDto(
                    session.UserName ?? string.Empty,
                    session.DeviceName ?? string.Empty,
                    item.SeriesName,
                    item.ParentIndexNumber,
                    item.IndexNumber,
                    item.Name,
                    key?.ToString(),
                    item.Id.ToString("N"))));
            }
        }

        return result;
    }

    /// <summary>A remote session as it was listed while playing; <c>Key</c> is null without a device id.</summary>
    /// <param name="Switching">Plays nothing now, because a pending restart is switching it over.</param>
    /// <param name="RestartPending">A restart was pending when the stop began.</param>
    private sealed record Target(
        SessionInfo Session, SessionKey? Key, Guid ItemId, RemoteStreamDto Stream, bool Switching = false, bool RestartPending = false);
}
