using System.Collections.Concurrent;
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

    // In the gap silence confirms a stop, and a report after the command starts the silence anew. Below the page's timeout of 30 s.
    private static readonly TimeSpan GapStopWait = TimeSpan.FromSeconds(20);

    // How long a restart waits for the client.
    private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(15);

    private readonly ISessionManager _sessions;
    private readonly IJellyfinLookup _lookup;
    private readonly ReservationService _reservations;
    private readonly PlaybackTracker _tracker;
    private readonly ILogger<StreamControl> _logger;
    private readonly TimeSpan _wait;
    private readonly TimeProvider _time;
    private readonly LogThrottle _throttle = new();

    // The restarts whose command is out, so that a stop also reaches an app that is just switching over.
    private readonly ConcurrentDictionary<PendingRestart, Target> _restarting = new();

    public StreamControl(ISessionManager sessions, IJellyfinLookup lookup, ReservationService reservations, PlaybackTracker tracker, ILogger<StreamControl> logger, TimeSpan? wait = null, TimeProvider? time = null)
    {
        _sessions = sessions;
        _lookup = lookup;
        _reservations = reservations;
        _tracker = tracker;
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
            return Playing().Select(t => t.Stream with { RestartBlocked = Check(t, t.Listed)?.ToString() }).ToList();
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
    /// a session that is gone or has stopped by <see cref="PlaybackTracker.HasStopped"/> counts. A session with a pending
    /// restart is never counted once it plays nothing: the new playback can still start. One that already plays nothing gets
    /// the stop as well.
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
        // Looked up before the first command. A player that is controlled through its sibling gets the stop on both.
        var commands = targets.Select(t => (Target: t, Sibling: Sibling(t.Session))).ToList();
        foreach (var (target, sibling) in commands)
        {
            // Before the command: the client may start again at once and must not get the old limit.
            if (target.Key is { } key)
            {
                _reservations.RequestStop(key);
            }

            // Not awaited: it never throws, and a hanging client must not delay the others.
            _ = SendStopAsync(target.Session.Id, target.Stream, adminId);
            if (sibling is not null)
            {
                _ = SendStopAsync(sibling.Id, target.Stream, adminId);
            }
        }

        // Only a player with a sibling is known not to take the stop: any app lacks media control once its connection dropped.
        var pending = commands
            .Select(c => c.Sibling is null ? c.Target : c.Target with { Stream = c.Target.Stream with { Reason = "NoRemoteControl" } })
            .ToList();
        var started = _time.GetTimestamp();
        try
        {
            while (true)
            {
                var waited = _time.GetElapsedTime(started);
                var sessions = _sessions.Sessions.ToList();
                var waiting = false;
                for (var i = pending.Count - 1; i >= 0; i--)
                {
                    var target = pending[i];
                    var session = sessions.Find(s => s.Id == target.Session.Id);
                    if (session is null || _tracker.HasStopped(session, waited))
                    {
                        if (target.Switching || target.RestartPending)
                        {
                            pending[i] = target with { Switching = true };
                        }
                        else
                        {
                            pending.RemoveAt(i);
                        }
                    }
                    else if (!target.Switching)
                    {
                        // Without a named item only silence can confirm the stop, which takes longer.
                        waiting |= waited < (session.NowPlayingItem is null ? GapStopWait : _wait);
                    }
                }

                // For a switching session there is nothing to wait for.
                if (!waiting)
                {
                    break;
                }

                await Task.Delay(Interval, _time).ConfigureAwait(false);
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
                if (Current(target) is not { } playback)
                {
                    continue;
                }

                var block = Check(target, playback);
                // Asked again after the check: one that ended or plays something else now is left out, not judged.
                if (Current(target) is null)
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

                // Read right before sending.
                var playback = Current(target);
                var receiver = playback is null ? null : Receiver(target.Session);
                if (playback?.PositionTicks is { } position && receiver is not null)
                {
                    // One per session: the server changes the request it is given.
                    var request = new PlayRequest
                    {
                        PlayCommand = PlayCommand.PlayNow,
                        ItemIds = new[] { target.ItemId },
                        StartPositionTicks = position,
                        MediaSourceId = playback.MediaSourceId,
                        AudioStreamIndex = playback.AudioStreamIndex,
                        SubtitleStreamIndex = playback.SubtitleStreamIndex,
                        ControllingUserId = adminId,
                    };
                    _tracker.RestartSent(target.Key!.Value, target.ItemId, position);
                    _restarting[restart] = target;
                    // Not awaited: it never throws, and a hanging client must not delay the others.
                    _ = SendRestartAsync(receiver.Id, target.Stream, restart, request);
                    continue;
                }

                _reservations.EndRestart(restart);
                told.Remove((target, restart));
                if (playback is not null)
                {
                    var block = playback.PositionTicks is null ? RestartBlock.PositionUnknown : RestartBlock.NoRemoteControl;
                    skipped.Add(target.Stream with { Reason = block.ToString() });
                }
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
            foreach (var (target, restart) in told)
            {
                _reservations.EndRestart(restart);
                // Not if the session is being restarted again meanwhile: that announcement is the newer one.
                var key = target.Key!.Value;
                if (!_reservations.IsRestarting(key))
                {
                    _tracker.RestartEnded(key);
                }

                _restarting.TryRemove(restart, out _);
            }
        }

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
                _ => KeepsPlaying(target) ? "KeepsPlaying" : "Unknown",
            };
            if (reason is not null)
            {
                notConfirmed.Add(target.Stream with { Reason = reason });
            }
        }

        return new RestartStreamsResponse(told.Count, told.Count - notConfirmed.Count, notConfirmed, skipped);
    }

    // False also if the sessions cannot be read: the commands are out, the restart must still be reported and logged.
    private bool KeepsPlaying(Target target)
    {
        try
        {
            return Current(target) is not null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not check which streams still play.");
            return false;
        }
    }

    private async Task SendStopAsync(string sessionId, RemoteStreamDto stream, Guid adminId)
    {
        try
        {
            var command = new PlaystateRequest { Command = PlaystateCommand.Stop, ControllingUserId = adminId.ToString("N") };
            // No controlling session: the endpoint is for administrators only, there is nothing to check.
            await _sessions.SendPlaystateCommand(string.Empty, sessionId, command, CancellationToken.None)
                .WaitAsync(_wait, _time).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not send the stop command to {User} ({Device}), session {SessionId}.", stream.UserName, stream.DeviceName, sessionId);
        }
    }

    private async Task SendRestartAsync(string sessionId, RemoteStreamDto stream, PendingRestart restart, PlayRequest request)
    {
        // Cancelled when the wait is over: the command must not arrive after "not confirmed" was answered. Never bound to
        // the HTTP request, and without a controlling session like the stop.
        using var timeout = new CancellationTokenSource(RestartWait, _time);
        try
        {
            await _sessions.SendPlayCommand(string.Empty, sessionId, request, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not send the restart command to {User} ({Device}), session {SessionId}.", stream.UserName, stream.DeviceName, sessionId);
            // Nothing to wait for. A command that only hung until the wait was over counts as unanswered, not as failed.
            _reservations.EndRestart(restart, sendFailed: !timeout.IsCancellationRequested);
        }
    }

    private RestartBlock? Check(Target target, Playback playback) =>
        RestartCheck.Of(
            target.Session,
            playback,
            controllable: Receiver(target.Session) is not null,
            _reservations.Active,
            target.Key is { } key && _reservations.IsRestarting(key));

    // Where a play command for the player goes; null = nowhere.
    private SessionInfo? Receiver(SessionInfo player) => player.SupportsMediaControl ? player : Sibling(player);

    // Some apps play in a second session that takes no commands. The one that does has the same user and app, plays
    // nothing, and its device id followed by the user id is the device id of the player. Null unless exactly one fits.
    private SessionInfo? Sibling(SessionInfo player)
    {
        if (player.SupportsMediaControl || player.UserId == Guid.Empty || player.DeviceId is not { Length: > 0 } device)
        {
            return null;
        }

        string[] userIds = [player.UserId.ToString("N"), player.UserId.ToString("D")];
        var matches = _sessions.Sessions
            .Where(s => s.UserId == player.UserId
                && string.Equals(s.Client, player.Client, StringComparison.Ordinal)
                && s.DeviceId is { Length: > 0 } start
                && device.StartsWith(start, StringComparison.Ordinal)
                && userIds.Contains(device[start.Length..], StringComparer.OrdinalIgnoreCase)
                && s.SupportsMediaControl
                && _tracker.Of(s) is null)
            .ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }

        _logger.LogDebug("Upload Shaper: No unique sibling of session {SessionId}: {Count} matches.", player.Id, matches.Count);
        return null;
    }

    private static List<Target> Matching(List<Target> targets, SessionKey key, Guid itemId) =>
        targets.Where(t => t.Key == key && t.ItemId == itemId).ToList();

    // What the target plays now; null if it is gone, plays nothing or something else.
    private Playback? Current(Target target) =>
        _sessions.Sessions.FirstOrDefault(s => s.Id == target.Session.Id) is { } session
        && _tracker.Of(session) is { } playback
        && playback.Item.Id == target.ItemId
            ? playback
            : null;

    // The playing remote sessions and those without playback because their app is switching over to a restarted one.
    private List<Target> Stoppable()
    {
        // Read first: a session that reports its new playback meanwhile is then found as playing.
        var restarting = _restarting.Where(r => !r.Key.Completion.IsCompleted).Select(r => r.Value).ToList();
        var restartingIds = restarting.Select(t => t.Session.Id).ToHashSet(StringComparer.Ordinal);
        var targets = Playing().Select(t => t with { RestartPending = restartingIds.Contains(t.Session.Id) }).ToList();
        var listed = targets.Select(t => t.Session.Id).ToHashSet(StringComparer.Ordinal);
        targets.AddRange(restarting
            .Where(t => !listed.Contains(t.Session.Id) && _sessions.Sessions.Any(s => s.Id == t.Session.Id && _tracker.Of(s) is null))
            .Select(t => t with { Switching = true }));
        return targets;
    }

    private List<Target> Playing()
    {
        var result = new List<Target>();
        foreach (var session in _sessions.Sessions)
        {
            if (_tracker.Of(session) is { } playback && _lookup.IsRemoteSession(session))
            {
                var item = playback.Item;
                SessionKey? key = session.DeviceId is { Length: > 0 } device ? new SessionKey(session.UserId, device) : null;
                result.Add(new Target(session, key, item.Id, playback, new RemoteStreamDto(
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
    /// <param name="Listed">What it played then; only for the list, everything else reads anew.</param>
    /// <param name="Switching">Plays nothing now, because a pending restart is switching it over.</param>
    /// <param name="RestartPending">A restart was pending when the stop began.</param>
    private sealed record Target(
        SessionInfo Session, SessionKey? Key, Guid ItemId, Playback Listed, RemoteStreamDto Stream, bool Switching = false,
        bool RestartPending = false);
}
