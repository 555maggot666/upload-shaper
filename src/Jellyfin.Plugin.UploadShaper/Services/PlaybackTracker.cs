using Jellyfin.Plugin.UploadShaper.Core;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>What a session plays, see <see cref="PlaybackTracker.Of"/>.</summary>
public sealed record Playback(
    BaseItemDto Item, bool Paused, long? PositionTicks, long? RunTimeTicks, string? MediaSourceId, int? AudioStreamIndex,
    int? SubtitleStreamIndex, PlayMethod? Method);

/// <summary>
/// Remembers from the playback events what each session plays, and is the only judge of "is playing". Jellyfin clears a
/// session on every stop report, also on a late one of a play that was already replaced, and names nothing again until
/// the next report of the client.
/// </summary>
public sealed class PlaybackTracker
{
    // Outlasts the way from a playback request to its start report, and the silence that ends a playback.
    private static readonly TimeSpan Forget = TimeSpan.FromSeconds(60);

    // The late stop follows right after a start; a play that still has no item this long after it is not shown anymore.
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(30);

    // Time enough for a playing client to report again.
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(12);

    // The stop of the replaced play arrives right after a restart; without ids only the time tells it apart.
    private static readonly TimeSpan RestartSettles = TimeSpan.FromSeconds(5);

    // An app that is still loading may report a position near zero although it was started further in.
    private static readonly long CredibleTicks = TimeSpan.FromSeconds(5).Ticks;

    // Loading is over by then: a position near zero is a seek.
    private static readonly TimeSpan Loading = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly Dictionary<SessionKey, State> _states = new();
    private readonly TimeProvider _time;

    public PlaybackTracker(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    private TimeSpan Now => _time.GetElapsedTime(0);

    /// <summary>The client asked how to play an item.</summary>
    public void Requested(SessionKey key, Guid itemId, long? startTicks)
    {
        lock (_lock)
        {
            var now = Prune();
            var state = Touch(key, now);
            var pending = state.Next is { RestartSent: true } next ? next : null;
            // E.g. the next episode being preloaded: it must not take the place of a restart that waits for its play.
            if (pending is not null && pending.ItemId != itemId && !(startTicks >= CredibleTicks))
            {
                return;
            }

            var restart = pending?.ItemId == itemId ? pending : null;
            // The request that answers a restart command need not repeat the position: then the one sent counts. A further
            // request without one keeps it as well, until the restart has ended.
            if (restart is { Ended: false } && !(startTicks >= CredibleTicks) && (startTicks is null || !restart.Requested))
            {
                startTicks = restart.StartTicks;
            }

            state.Next = new Announcement(itemId, startTicks, restart is not null, Requested: true, now, restart?.Ended == true);
        }
    }

    /// <summary>The session is about to be told to play the item again from this position.</summary>
    public void RestartSent(SessionKey key, Guid itemId, long positionTicks)
    {
        lock (_lock)
        {
            var now = Prune();
            Touch(key, now).Next = new Announcement(itemId, positionTicks, RestartSent: true, Requested: false, now);
        }
    }

    /// <summary>
    /// Nobody waits for the restart anymore: without a request for it, the next play is an ordinary one. With one, a slow
    /// start still belongs to it, but a further request does not take over its position.
    /// </summary>
    public void RestartEnded(SessionKey key)
    {
        lock (_lock)
        {
            Prune();
            if (_states.TryGetValue(key, out var state) && state.Next is { RestartSent: true } next)
            {
                state.Next = next.Requested ? next with { Ended = true } : null;
            }
        }
    }

    /// <summary>A start or progress report of the session.</summary>
    public void Report(SessionKey key, PlaybackProgressEventArgs e, bool started)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Session is not { } session || (e.Item?.Id ?? e.MediaInfo?.Id) is not { } itemId)
        {
            return;
        }

        // Jellyfin clears the item first, so the state is read before it.
        var live = session.PlayState;
        var liveItem = session.NowPlayingItem;
        var named = liveItem?.Id == itemId;
        var mediaInfo = e.MediaInfo ?? (named ? liveItem : null);
        var runTime = e.Item?.RunTimeTicks;
        var id = Known(e.PlaySessionId);

        lock (_lock)
        {
            var now = Prune();
            _states.TryGetValue(key, out var state);
            var current = state?.Current;
            if (id is not null && (id == current?.ReplacedId || id == state?.LastStoppedId))
            {
                return;
            }

            // Jellyfin makes these up every second: they only show that the session is still there.
            if (e.IsAutomated)
            {
                if (state is not null)
                {
                    state.LastUse = now;
                }

                return;
            }

            state = Touch(key, now);
            var previous = current?.ItemId == itemId && current.SessionId == session.Id ? current : null;
            var item = mediaInfo ?? previous?.Item;
            if (item is null)
            {
                state.Current = null;
                return;
            }

            var play = previous;
            var next = state.Next?.ItemId == itemId ? state.Next : null;
            // Progress runs inline and can overtake the queued start report: a start without an id and without a new request
            // belongs to the play that the progress began.
            var overtaken = id is null && next is null && play is { AwaitsStart: true, Playing: true };
            if (play is null || (started
                ? !overtaken && (id is null || id != play.Id || !play.Playing)
                : id is not null && play.Id is not null && id != play.Id))
            {
                // A restart that was asked for is over once the session plays something else; one only sent may be preceded
                // by the preload of another item.
                if (next is not null || state.Next is { RestartSent: true, Requested: true })
                {
                    state.Next = null;
                }

                // The method is not taken over: it may change with a new limit.
                play = new Play
                {
                    ItemId = itemId,
                    SessionId = session.Id,
                    Item = item,
                    Id = id,
                    ReplacedId = current?.Id == id ? null : current?.Id,
                    MediaSourceId = previous?.MediaSourceId,
                    AudioStreamIndex = previous?.AudioStreamIndex,
                    SubtitleStreamIndex = previous?.SubtitleStreamIndex,
                    StartTicks = next?.StartTicks,
                    Started = now,
                    Restarted = next is { RestartSent: true, Requested: true },
                    AwaitsStart = true,
                };
                state.Current = play;
            }

            play.Item = item;
            play.AwaitsStart &= !started;
            play.RunTimeTicks = Positive(runTime) ?? Positive(item.RunTimeTicks) ?? play.RunTimeTicks;
            play.Id ??= id;
            play.MediaSourceId = e.MediaSourceId ?? live?.MediaSourceId ?? play.MediaSourceId;
            // While Jellyfin names the item, no track means none, e.g. subtitles turned off. A cleared session says nothing.
            play.AudioStreamIndex = named ? live?.AudioStreamIndex : live?.AudioStreamIndex ?? play.AudioStreamIndex;
            play.SubtitleStreamIndex = named ? live?.SubtitleStreamIndex : live?.SubtitleStreamIndex ?? play.SubtitleStreamIndex;
            play.Method = live?.PlayMethod ?? play.Method;
            play.Observe(e.PlaybackPositionTicks, e.IsPaused, started, now);
        }
    }

    /// <summary>A stop report of the session.</summary>
    /// <returns>False if it is a late one of a replaced play: the session plays on.</returns>
    public bool Stopped(SessionKey key, Guid? itemId, string? playSessionId)
    {
        var id = Known(playSessionId);
        lock (_lock)
        {
            var now = Prune();
            var state = Touch(key, now);
            // Also remembered without a current play: the start report of this one may still be on its way.
            state.LastStoppedId = id ?? state.LastStoppedId;
            if (state.Current is not { } play || (itemId is not null && itemId != play.ItemId))
            {
                return true;
            }

            // Another id is an old play, unless one was asked for and not reported yet: its stop can overtake its start.
            var late = (id is not null && id == play.ReplacedId)
                || (id is null || play.Id is null
                    ? play.Restarted && now - play.Started < RestartSettles
                    : id != play.Id && !(state.Next is { Requested: true } next && next.ItemId == play.ItemId));
            if (!late)
            {
                play.Playing = false;
            }

            return !late;
        }
    }

    public void Ended(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (KeyOf(session) is not { } key)
        {
            return;
        }

        lock (_lock)
        {
            Prune();
            // Another session of the same user and device keeps its playback.
            if (_states.TryGetValue(key, out var state) && (state.Current is null || state.Current.SessionId == session.Id))
            {
                _states.Remove(key);
            }
        }
    }

    /// <summary>
    /// What the session plays: what Jellyfin names, else what it reported shortly before; null if nothing. The position is
    /// the credible one and always before the end.
    /// </summary>
    public Playback? Of(SessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        // Jellyfin clears the item first, so the state is read before it.
        var live = session.PlayState;
        var item = session.NowPlayingItem;
        lock (_lock)
        {
            var now = Now;
            var play = Find(session);
            if (item is not null)
            {
                var same = play?.ItemId == item.Id ? play : null;
                var position = same is { Playing: true } ? same.PositionAt(now) : live?.PositionTicks;
                var runTime = Positive(item.RunTimeTicks) ?? same?.RunTimeTicks;
                return new Playback(
                    item, live?.IsPaused ?? false, BeforeEnd(position, runTime), runTime,
                    live?.MediaSourceId, live?.AudioStreamIndex, live?.SubtitleStreamIndex, live?.PlayMethod);
            }

            return play is { Playing: true } && now - play.Started <= Gap
                ? new Playback(
                    play.Item, play.Paused, BeforeEnd(play.PositionAt(now), play.RunTimeTicks), play.RunTimeTicks,
                    play.MediaSourceId, play.AudioStreamIndex, play.SubtitleStreamIndex, play.Method)
                : null;
        }
    }

    /// <summary>Whether a session that was told to stop <paramref name="waited"/> ago has done so.</summary>
    public bool HasStopped(SessionInfo session, TimeSpan waited)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.NowPlayingItem is not null)
        {
            return false;
        }

        lock (_lock)
        {
            if (Find(session) is not { Playing: true } play)
            {
                return true;
            }

            if (waited < Silence || Now - play.ReportedAt < Silence)
            {
                return false;
            }

            // So that what is shown follows the answer.
            play.Playing = false;
            return true;
        }
    }

    private static SessionKey? KeyOf(SessionInfo session) =>
        session.DeviceId is { } device ? new SessionKey(session.UserId, device) : null;

    private static string? Known(string? playSessionId) => string.IsNullOrEmpty(playSessionId) ? null : playSessionId;

    // Jellyfin also says 0 for a runtime it does not know.
    private static long? Positive(long? runTime) => runTime > 0 ? runTime : null;

    private static long? BeforeEnd(long? position, long? runTime) =>
        position is { } ticks
            ? Math.Clamp(ticks, 0, runTime is { } end ? Math.Max(0, end - TimeSpan.TicksPerSecond) : long.MaxValue)
            : null;

    private Play? Find(SessionInfo session) =>
        KeyOf(session) is { } key && _states.TryGetValue(key, out var state) && state.Current?.SessionId == session.Id
            ? state.Current
            : null;

    private State Touch(SessionKey key, TimeSpan now)
    {
        if (!_states.TryGetValue(key, out var state))
        {
            _states[key] = state = new State();
        }

        state.LastUse = now;
        return state;
    }

    private TimeSpan Prune()
    {
        var now = Now;
        foreach (var (key, state) in _states)
        {
            if (now - state.LastUse > Forget)
            {
                _states.Remove(key);
            }
            else if (state.Next is { } next && now - next.At > Forget)
            {
                state.Next = null;
            }
        }

        return now;
    }

    /// <summary>A play that was asked for and has not been reported.</summary>
    private sealed record Announcement(
        Guid ItemId, long? StartTicks, bool RestartSent, bool Requested, TimeSpan At, bool Ended = false);

    private sealed class State
    {
        public Announcement? Next { get; set; }

        public Play? Current { get; set; }

        public string? LastStoppedId { get; set; }

        public TimeSpan LastUse { get; set; }
    }

    private sealed class Play
    {
        private long? _position;
        private bool _running;
        private bool _estimated;
        private bool _credibleSeen;

        public required Guid ItemId { get; init; }

        public required string? SessionId { get; init; }

        public required BaseItemDto Item { get; set; }

        public string? Id { get; set; }

        public string? ReplacedId { get; init; }

        public string? MediaSourceId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public PlayMethod? Method { get; set; }

        public bool Paused { get; private set; }

        public long? RunTimeTicks { get; set; }

        /// <summary>Where the play was asked to begin; null = unknown.</summary>
        public long? StartTicks { get; init; }

        public required TimeSpan Started { get; init; }

        /// <summary>This play answers a restart command.</summary>
        public bool Restarted { get; init; }

        /// <summary>Only progress was reported so far.</summary>
        public bool AwaitsStart { get; set; }

        public TimeSpan ReportedAt { get; private set; }

        public bool Playing { get; set; }

        /// <summary>A report of the client. While it loads, the start position counts instead of what it says.</summary>
        public void Observe(long? ticks, bool paused, bool started, TimeSpan now)
        {
            var loading = StartTicks >= CredibleTicks && !_credibleSeen && now - Started <= Loading && !(ticks >= CredibleTicks);
            if (loading)
            {
                _position = _estimated ? PositionAt(now) : StartTicks;
                // The start report comes before the playback runs.
                _running = !paused && !started;
            }
            else
            {
                _position = ticks;
                _running = !paused;
                // A start report repeats the intended position, the zeros follow after it.
                _credibleSeen |= !started && ticks >= CredibleTicks;
            }

            _estimated = loading;
            Paused = paused;
            ReportedAt = now;
            Playing = true;
        }

        public long? PositionAt(TimeSpan now) => _running ? _position + (now - ReportedAt).Ticks : _position;
    }
}
