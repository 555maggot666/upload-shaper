namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>
/// Assigns a stream limit to each session, based on the upload that is free right now; it never refuses a stream.
/// Thread-safe (one lock), the wall-clock time is always passed in; pauses are timed with a monotonic clock.
/// Only reads memory. The events are raised outside the lock; handlers must not throw.
/// </summary>
public sealed class ReservationAllocator
{
    // How long old limits and stops are remembered; longer than Jellyfin needs to end an idle session.
    private static readonly TimeSpan Memory = TimeSpan.FromHours(1);

    private readonly object _lock = new();
    private readonly Dictionary<SessionKey, Entry> _entries = new();
    // Removed streams that played: the measurement still contains their traffic for a while.
    private readonly List<(SessionKey Session, DateTimeOffset Start, DateTimeOffset End, long Bps)> _ended = new();
    // Removed reservations, so that a stream that turns out to still play gets its old limit back.
    private readonly Dictionary<(SessionKey Session, Guid ItemId), (ReservationInfo Info, DateTimeOffset At)> _past = new();
    // Stops, so that reports that arrive late do not bring a stream back: the last one per item (null = the report named
    // none, so any item) and the last "Stop active streams" request, which holds for every item.
    private readonly Dictionary<(SessionKey Session, Guid? ItemId), (string? PlaySessionId, DateTimeOffset At)> _stops = new();
    private readonly Dictionary<SessionKey, DateTimeOffset> _stopAll = new();
    // Last stop of any kind: it ended every pause that began before it, also after a new request lifted the block.
    private readonly Dictionary<SessionKey, DateTimeOffset> _lastStop = new();
    // Exactly the restarts that are not completed yet. A restart changes nothing about the reservation until the client
    // asks for a new limit, so one that is ignored needs no undo.
    private readonly Dictionary<SessionKey, PendingRestart> _restarts = new();
    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private AllocatorSettings _settings;
    private long _version;

    public ReservationAllocator(AllocatorSettings settings, TimeProvider? time = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetTimestamp();
    }

    public event Action<ReservationInfo, ReleaseReason>? Released;

    /// <summary>An inactive stream plays again and reserves its old limit.</summary>
    public event Action<ReservationInfo>? Resumed;

    /// <summary>Changes with every grant, every removed, inactive or resumed stream and new settings.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>The threshold in effect, see <see cref="AllocatorSettings.ReleasePausedAfter"/>.</summary>
    public TimeSpan? ReleasePausedAfter => _settings.ReleasePausedAfter;

    public void UpdateSettings(AllocatorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            _settings = settings;
            Interlocked.Increment(ref _version);
        }
    }

    /// <param name="measured">Null = no valid measurement.</param>
    public AcquireResult Acquire(ReservationRequest request, MeasuredUpload? measured, DownloadLoad downloads, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        var released = new List<(ReservationInfo, ReleaseReason)>();
        AcquireResult result;
        lock (_lock)
        {
            RemoveDue(now, released);
            result = AcquireLocked(request, measured, downloads, now, released);
        }

        Raise(released);
        return result;
    }

    /// <param name="pausedSince">Null = playing, else when the pause began according to the server.</param>
    /// <param name="playSessionId">Remembered to tell a late stop of another play apart; null = unknown.</param>
    /// <param name="started">The report is the start of a playback; this tells a restarted play from the replaced one.</param>
    /// <param name="direct">See <see cref="PlayingStream.Direct"/>.</param>
    public void Confirm(SessionKey session, Guid? itemId, DateTimeOffset now, DateTimeOffset? pausedSince = null, string? playSessionId = null, bool started = false, bool? direct = null)
    {
        ReservationInfo? resumed = null;
        var released = new List<(ReservationInfo, ReleaseReason)>();
        lock (_lock)
        {
            if (_entries.TryGetValue(session, out var entry) && IsStopOver(entry, now))
            {
                // Removed here, so that the stream can be taken over as a new one.
                Remove(entry, entry.Reason, now, released);
            }
            else if (entry is not null && (itemId == entry.Info.ItemId || (itemId is null && !entry.AwaitsNewPlay))
                && !IsReplacedPlay(entry, playSessionId, started))
            {
                if (entry.AwaitsNewPlay)
                {
                    entry.AwaitsNewPlay = false;
                    // A restart that has not been requested yet waits for a later play than this one.
                    if (_restarts.TryGetValue(session, out var restart) && restart.Requested && restart.ItemId == itemId)
                    {
                        Finish(restart, RestartResult.Confirmed);
                    }
                }

                entry.PlaySessionId = playSessionId ?? entry.PlaySessionId;
                if (Observe(entry, pausedSince, now, direct: direct))
                {
                    resumed = entry.Info;
                }
            }
        }

        if (resumed is not null)
        {
            Resumed?.Invoke(resumed);
        }

        Raise(released);
    }

    /// <summary>
    /// The session stopped the item, or (<paramref name="lost"/>) its connection was lost. A stop of another item or of
    /// another play of the same item does not touch the reservation, and neither does one of a play that a restart
    /// replaced.
    /// </summary>
    public void BeginRelease(SessionKey session, Guid? itemId, DateTimeOffset now, bool lost = false, string? playSessionId = null)
    {
        var released = new List<(ReservationInfo, ReleaseReason)>();
        lock (_lock)
        {
            if (!lost)
            {
                _stops[(session, itemId)] = (playSessionId, now);
                _lastStop[session] = now;
            }

            if (_entries.TryGetValue(session, out var entry) && (itemId is null || itemId == entry.Info.ItemId)
                && !IsOtherPlay(entry.PlaySessionId, playSessionId) && (lost || !IsReplacedPlay(entry, playSessionId, started: false)))
            {
                // A stop ends the pause. A lost session keeps it, and so does an inactive stream until it plays.
                if (!lost && entry.Info.State != ReservationState.Inactive)
                {
                    entry.PausedAt = null;
                }

                StartRelease(entry, now, lost ? ReleaseReason.Orphaned : ReleaseReason.Stopped);
            }

            // Without a wait the reservation ends at once, so that a late report cannot revive it.
            RemoveDue(now, released);
        }

        Raise(released);
    }

    /// <summary>
    /// The session is told to stop: its reservation is never reused and ends without a grace period once it stops. A
    /// pending restart ends as <see cref="RestartResult.Stopped"/>.
    /// </summary>
    public void RequestStop(SessionKey session, DateTimeOffset now)
    {
        lock (_lock)
        {
            _stopAll[session] = now;
            _lastStop[session] = now;
            foreach (var key in _past.Keys)
            {
                if (key.Session == session)
                {
                    _past.Remove(key);
                }
            }

            if (_restarts.TryGetValue(session, out var restart))
            {
                Finish(restart, RestartResult.Stopped);
            }

            if (_entries.TryGetValue(session, out var entry))
            {
                entry.StopRequested = true;
                // The client may only ever stop the replaced play: that has to end the reservation as well.
                entry.AwaitsNewPlay = false;
                entry.ReplacedPlay = null;
            }
        }
    }

    /// <summary>
    /// The session is about to be told to play the item again: its next request for it gets a new allocation instead of
    /// the old limit. Until then nothing changes. Every restart must be ended with <see cref="EndRestart"/>.
    /// </summary>
    /// <returns>Null if a restart is already pending for the session.</returns>
    public PendingRestart? BeginRestart(SessionKey session, Guid itemId)
    {
        lock (_lock)
        {
            if (_restarts.ContainsKey(session))
            {
                return null;
            }

            // While an earlier restart is not reported, the play it was meant to replace may still be the current one.
            var old = _entries.TryGetValue(session, out var entry) && entry.Info.ItemId == itemId
                ? entry.PlaySessionId ?? (entry.AwaitsNewPlay ? entry.ReplacedPlay : null)
                : null;
            var restart = new PendingRestart(session, itemId, old);
            _restarts[session] = restart;
            return restart;
        }
    }

    /// <summary>Gives up waiting for the client. Does nothing to a restart that is already completed.</summary>
    /// <param name="sendFailed">The command could not be sent, so there is nothing to wait for.</param>
    /// <returns>How the restart ended.</returns>
    public RestartResult EndRestart(PendingRestart restart, bool sendFailed = false)
    {
        ArgumentNullException.ThrowIfNull(restart);
        lock (_lock)
        {
            if (!restart.Completion.IsCompleted)
            {
                var unrequested = sendFailed ? RestartResult.SendFailed : RestartResult.NoRequest;
                Finish(restart, restart.Requested ? RestartResult.NotReported : unrequested);
            }

            return restart.Completion.Result;
        }
    }

    public bool IsRestarting(SessionKey session)
    {
        lock (_lock)
        {
            return _restarts.ContainsKey(session);
        }
    }

    /// <param name="playing">What each session is playing. A reservation only counts as playing if the item matches.</param>
    public IReadOnlyList<ReservationInfo> Reconcile(IReadOnlyDictionary<SessionKey, PlayingStream> playing, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(playing);
        var released = new List<(ReservationInfo, ReleaseReason)>();
        var resumed = new List<ReservationInfo>();
        lock (_lock)
        {
            foreach (var (key, entry) in _entries)
            {
                // Over already; RemoveDue below takes it.
                if (IsStopOver(entry, now))
                {
                    continue;
                }

                if (playing.TryGetValue(key, out var stream) && stream.ItemId == entry.Info.ItemId)
                {
                    // Read before the stop: says nothing about now.
                    if (entry.Reason == ReleaseReason.Stopped && stream.ReportedAt <= entry.StoppedAt)
                    {
                        continue;
                    }

                    if (Observe(entry, stream.PausedSince, now, stream.TranscodeBps, stream.Direct))
                    {
                        resumed.Add(entry.Info);
                    }
                }
                else if (entry.Info.State is ReservationState.Active or ReservationState.Inactive)
                {
                    StartRelease(entry, now, ReleaseReason.Orphaned);
                }
            }

            RemoveDue(now, released);
        }

        foreach (var info in resumed)
        {
            Resumed?.Invoke(info);
        }

        Raise(released);
        return released.ConvertAll(r => r.Item1);
    }

    /// <summary>Whether <see cref="Adopt"/> would take the stream over; cheap, to skip the source lookup otherwise.</summary>
    public bool CanAdopt(PlayingStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_lock)
        {
            return CanAdoptLocked(stream);
        }
    }

    /// <summary>
    /// Takes over a remote stream that plays without a reservation. It keeps the limit it had if that is still known, else
    /// the limit is unknown and it reserves what it sends.
    /// </summary>
    /// <param name="sourceBps">Result of <see cref="PlayingStream.SourceBps"/>.</param>
    /// <returns>The new reservation, or null if there is nothing to take over.</returns>
    public ReservationInfo? Adopt(PlayingStream stream, long? sourceBps, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (_lock)
        {
            if (!CanAdoptLocked(stream))
            {
                return null;
            }

            var info = _past.TryGetValue((stream.Session, stream.ItemId), out var past)
                ? past.Info
                : new ReservationInfo(
                    stream.Session,
                    stream.ItemId,
                    stream.UserName,
                    stream.DeviceName,
                    stream.ClientName,
                    stream.ItemName,
                    null,
                    null,
                    0,
                    now,
                    null,
                    ReservationState.Active,
                    LimitReason.AlreadyRunning,
                    0);
            var source = info.SourceBps ?? sourceBps;
            // A source that is only known now may turn out to be below the client's maximum.
            info = WithClientMax(info with { SourceBps = source }, ClientMax(info.ClientMaxBps, source, info.LimitBps));
            var reserved = (info.LimitBps, stream.TranscodeBps) switch
            {
                ({ } limit, { } rate) => Math.Min(limit, rate),
                ({ }, null) => Reservation(info, stream.Direct),
                (null, var rate) => rate ?? source ?? _settings.LimitsBps[0],
            };
            info = info with { ReservedBps = reserved };

            // It was sending all along, so the measurement contains it since its last counted period ended. Only one that
            // has just started is in no measurement yet.
            var ended = _ended.Where(e => e.Session == stream.Session).Select(e => e.End).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            var entry = new Entry(info)
            {
                PlaySessionId = stream.PlaySessionId,
                Direct = stream.Direct,
                CountedSince = stream.JustStarted && now > ended ? now : ended,
            };
            entry.Activate(ReservationState.Active);
            if (stream.PausedSince is { } since)
            {
                // The server may still name the date of a pause that a stop ended.
                if (_lastStop.TryGetValue(stream.Session, out var stopped) && stopped > since)
                {
                    since = stopped;
                }

                entry.PausedAt = Elapsed - Max(TimeSpan.Zero, now - since);
            }

            _entries[stream.Session] = entry;
            Interlocked.Increment(ref _version);
            return entry.Info;
        }
    }

    public AllocatorSnapshot Snapshot(MeasuredUpload? measured, DownloadLoad downloads, DateTimeOffset now)
    {
        var released = new List<(ReservationInfo, ReleaseReason)>();
        AllocatorSnapshot snapshot;
        lock (_lock)
        {
            RemoveDue(now, released);
            var elapsed = Elapsed;
            var reservations = _entries.Values
                .Select(e => e.Info with { PausedFor = elapsed - e.PausedAt })
                .OrderBy(t => t.Since)
                .ThenBy(t => t.Session.DeviceId, StringComparer.Ordinal)
                .ToList();
            snapshot = new AllocatorSnapshot(reservations, Usage(measured, downloads, now));
        }

        Raise(released);
        return snapshot;
    }

    private AcquireResult AcquireLocked(ReservationRequest request, MeasuredUpload? measured, DownloadLoad downloads, DateTimeOffset now, List<(ReservationInfo, ReleaseReason)> released)
    {
        if (!request.IsRemote)
        {
            return new AcquireResult(AcquireOutcome.NotRequired, null, null);
        }

        _stops.Remove((request.Session, request.ItemId));
        _stops.Remove((request.Session, null));
        _stopAll.Remove(request.Session);
        var expiresAt = now + Max(_settings.Grace, AllocatorSettings.PendingTimeout);
        // The first request after a restart command; further ones are ordinary ones again.
        var restart = _restarts.TryGetValue(request.Session, out var pending) && !pending.Requested && pending.ItemId == request.ItemId
            ? pending
            : null;
        var replacedPlay = restart?.OldPlaySessionId;
        var awaitsNewPlay = restart is not null;

        if (_entries.TryGetValue(request.Session, out var existing))
        {
            var sameItem = existing.Info.ItemId == request.ItemId;
            // An inactive stream holds nothing and an unknown limit is none to keep, so asking again is a new allocation.
            if (restart is null && sameItem && existing.Info.LimitBps is not null && !existing.StopRequested
                && existing.Info.State != ReservationState.Inactive)
            {
                var source = existing.Info.SourceBps;
                var wish = ClientMax(request.ClientMaxBps, source, existing.Info.LimitBps);
                // Asking for more than last time is a new allocation too, if that reaches a higher step.
                if (Step(wish ?? source) <= Step(existing.Info.ClientMaxBps ?? source))
                {
                    existing.Info = WithClientMax(existing.Info, wish);
                    // A taken over stream reserved what it sent then; after a new request it may send up to its limit.
                    ChangeReserved(existing, Reservation(existing.Info, existing.Direct), now, sentUntilNow: true);
                    existing.Info = existing.Info with { ExpiresAt = expiresAt, State = ReservationState.Pending };
                    existing.Reason = ReleaseReason.Expired;
                    existing.PlaySessionId = null;   // the next play has a new one
                    return new AcquireResult(AcquireOutcome.Reused, existing.Info.LimitBps, existing.Info);
                }
            }

            // The successor for the same item still waits for, and ignores, what its predecessor did.
            if (sameItem)
            {
                replacedPlay = restart is null ? existing.ReplacedPlay : existing.PlaySessionId ?? replacedPlay;
                awaitsNewPlay |= existing.AwaitsNewPlay;
            }

            Remove(existing, ReleaseReason.Replaced, now, released);
        }

        // Calculated after a replaced reservation was removed, so it does not count against its successor.
        var clientMax = ClientMax(request.ClientMaxBps, request.SourceBps);
        var (limit, reason, available, directLimit) = Allocate(clientMax, request.SourceBps, measured, downloads, now);
        var info = new ReservationInfo(
            request.Session,
            request.ItemId,
            request.UserName,
            request.DeviceName,
            request.ClientName,
            request.ItemName,
            limit,
            request.SourceBps,
            Cost(limit, clientMax ?? request.SourceBps),
            now,
            expiresAt,
            ReservationState.Pending,
            reason,
            available,
            ClientMaxBps: clientMax,
            DirectLimitBps: directLimit);
        var entry = new Entry(info) { AwaitsNewPlay = awaitsNewPlay, ReplacedPlay = replacedPlay };
        if (restart is not null)
        {
            restart.Requested = true;
        }

        _entries[request.Session] = entry;
        Interlocked.Increment(ref _version);
        return new AcquireResult(AcquireOutcome.Granted, info.LimitBps, info);
    }

    // The stream needs the client's maximum if that counts (see ClientMax), else its source. Its step is the smallest limit
    // that covers this, else the highest one. Granted is the largest limit up to the step that still fits, else the smallest.
    private (long LimitBps, LimitReason Reason, long AvailableBps, long DirectLimitBps) Allocate(long? clientMaxBps, long? sourceBps, MeasuredUpload? measured, DownloadLoad downloads, DateTimeOffset now)
    {
        var available = Usage(measured, downloads, now).AvailableBps;
        if (_settings.FixedLimitBps is { } fixedLimit)
        {
            return (fixedLimit, LimitReason.BandwidthSaver, available, fixedLimit);
        }

        var (limit, reason) = Choose(clientMaxBps, sourceBps, available);
        // Direct play needs the limit without the maximum; decided now, so that later settings do not change it.
        return (limit, reason, available, Math.Max(limit, Choose(null, sourceBps, available).LimitBps));
    }

    private (long LimitBps, LimitReason Reason) Choose(long? clientMaxBps, long? sourceBps, long availableBps)
    {
        var demand = clientMaxBps ?? sourceBps;
        var step = Step(demand);
        var limit = _settings.LimitsBps.FirstOrDefault(l => l <= step && Cost(l, demand) <= availableBps);
        return limit == 0
            ? (_settings.LimitsBps[^1], LimitReason.MinimumApplied)
            : (limit, ReasonFor(limit, clientMaxBps, sourceBps));
    }

    private long Step(long? demandBps) =>
        _settings.LimitsBps.Where(l => l >= demandBps).DefaultIfEmpty(_settings.LimitsBps[0]).Min();

    // The client's maximum only counts if it is positive and lowers what the stream needs. With an unknown source that is
    // anything up to the highest limit that can be granted, or that the stream keeps.
    private long? ClientMax(long? bps, long? sourceBps, long? keptLimitBps = null)
    {
        var highest = Math.Max(Math.Max(_settings.LimitsBps[0], _settings.FixedLimitBps ?? 0), keptLimitBps ?? 0);
        var lowers = sourceBps is { } source ? bps < source : bps <= highest;
        return bps > 0 && lowers ? bps : null;
    }

    private LimitReason ReasonFor(long limitBps, long? clientMaxBps, long? sourceBps)
    {
        var demand = clientMaxBps ?? sourceBps;
        var step = Step(demand);
        return demand switch
        {
            null => LimitReason.BitrateUnknown,
            // A kept limit can be off the current steps and still cover the demand.
            _ when limitBps >= demand => clientMaxBps is null ? LimitReason.FitsSource : LimitReason.FitsClientLimit,
            _ when limitBps < step => LimitReason.LimitedByAvailable,
            _ => LimitReason.CappedAtHighest,
        };
    }

    // The reason follows a changed client maximum; it never explains the saver's or the minimum limit. While the kept limit
    // stays below the demand, why it was chosen stays too, whatever the steps are now.
    private ReservationInfo WithClientMax(ReservationInfo info, long? clientMaxBps)
    {
        var reason = info.Reason;
        if (clientMaxBps != info.ClientMaxBps && reason is not (LimitReason.MinimumApplied or LimitReason.BandwidthSaver))
        {
            var stillBelow = reason is LimitReason.LimitedByAvailable or LimitReason.CappedAtHighest
                && info.LimitBps < (clientMaxBps ?? info.SourceBps);
            if (!stillBelow)
            {
                reason = ReasonFor(info.LimitBps!.Value, clientMaxBps, info.SourceBps);
            }
        }

        return info with { ClientMaxBps = clientMaxBps, Reason = reason };
    }

    // What a stream with a known limit reserves. Sent directly, the whole source goes out whatever the client asked for, so
    // it counts with the limit it would have had without that maximum.
    private static long Reservation(ReservationInfo info, bool? direct) =>
        direct == true
            ? Cost(info.DirectLimitBps!.Value, info.SourceBps)
            : Cost(info.LimitBps!.Value, info.ClientMaxBps ?? info.SourceBps);

    // Changes the reservation of a stream with a known limit. An inactive one holds it from when it plays again.
    private void ChangeReserved(Entry entry, long bps, DateTimeOffset now, bool sentUntilNow)
    {
        if (bps == entry.FullReservedBps)
        {
            return;
        }

        entry.FullReservedBps = bps;
        if (entry.Info.State == ReservationState.Inactive)
        {
            return;
        }

        if (sentUntilNow)
        {
            // The measurement holds the old rate up to here; a stopped or paused stream only until then. One that only
            // disappeared kept sending.
            var stopped = entry.Reason == ReleaseReason.Orphaned ? null : entry.StoppedAt;
            var end = stopped ?? (now - (Elapsed - entry.PausedAt)) ?? now;
            end = end > entry.CountedSince ? end : entry.CountedSince;
            AddEnded(entry, end);
            entry.CountedSince = end;
        }

        entry.Info = entry.Info with { ReservedBps = bps };
        Interlocked.Increment(ref _version);
    }

    // Other upload is what remains of the measurement after the downloads and the streams' part of the measured time.
    private UploadUsage Usage(MeasuredUpload? measured, DownloadLoad downloads, DateTimeOffset now)
    {
        var reserved = 0L;
        var contained = 0d;
        foreach (var entry in _entries.Values)
        {
            reserved += entry.Info.ReservedBps;
            if (measured is not null && entry.WasActive)
            {
                contained += entry.Info.ReservedBps * Share(entry.CountedSince, entry.StoppedAt ?? now, measured);
            }
        }

        // Unlimited downloads are other upload with their current rate; capped, as a buffering proxy can take data
        // faster than the upload.
        var unlimited = Math.Min(downloads.UnlimitedBps, _settings.CapacityBps);
        var other = unlimited;
        if (measured is not null)
        {
            contained += _ended.Sum(e => e.Bps * Share(e.Start, e.End, measured));
            var rest = measured.AverageBps - downloads.RateBps - (long)Math.Round(contained);
            // The current rate counts before the measurement shows it, with the average taken out so that it is not
            // counted twice. Never less than the rest: a buffering proxy takes data long before it is uploaded.
            var current = Math.Max(0, rest - downloads.UnlimitedAverageBps) + unlimited;
            other = Math.Max(rest, Math.Min(current, _settings.CapacityBps));
        }

        return new UploadUsage(_settings.CapacityBps, _settings.SafetyReserveBps, reserved, other, downloads.MinBps);
    }

    /// <returns>Part of the measured time span that lies within [start, end), 0 to 1.</returns>
    private static double Share(DateTimeOffset start, DateTimeOffset end, MeasuredUpload measured)
    {
        var overlap = (end < measured.To ? end : measured.To) - (start > measured.From ? start : measured.From);
        return overlap > TimeSpan.Zero ? overlap / (measured.To - measured.From) : 0;
    }

    // A stream that needs less than its limit only reserves that.
    private static long Cost(long limitBps, long? demandBps) =>
        demandBps is { } demand ? Math.Min(limitBps, demand) : limitBps;

    private bool CanAdoptLocked(PlayingStream stream)
    {
        if (!stream.IsRemote || _entries.ContainsKey(stream.Session))
        {
            return false;
        }

        // After a stop the client has to report for a while before the same stream counts as playing again.
        bool IsLate(DateTimeOffset at, string? stopped) =>
            stream.ReportedAt < at + AllocatorSettings.MinOrphanGrace && !IsOtherPlay(stopped, stream.PlaySessionId);
        return !(_stopAll.TryGetValue(stream.Session, out var all) && IsLate(all, null))
            && !(_stops.TryGetValue((stream.Session, stream.ItemId), out var stop) && IsLate(stop.At, stop.PlaySessionId))
            && !(_stops.TryGetValue((stream.Session, null), out var any) && IsLate(any.At, any.PlaySessionId));
    }

    private static bool IsOtherPlay(string? known, string? reported) =>
        known is not null && reported is not null && known != reported;

    // Whether a report belongs to the play that a restart replaced; it may arrive even after the new one has reported.
    // Until the new play has reported, only a start or another id than the replaced one tells the two apart.
    private static bool IsReplacedPlay(Entry entry, string? playSessionId, bool started) =>
        (playSessionId is not null && playSessionId == entry.ReplacedPlay)
        || (entry.AwaitsNewPlay && !started && !IsOtherPlay(entry.ReplacedPlay, playSessionId));

    private void Finish(PendingRestart restart, RestartResult result)
    {
        _restarts.Remove(restart.Session);
        restart.Complete(result);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private TimeSpan Elapsed => _time.GetElapsedTime(_startedAt);

    /// <summary>Takes over that the session has the item open, playing or paused.</summary>
    /// <returns>An inactive stream plays again.</returns>
    private bool Observe(Entry entry, DateTimeOffset? pausedSince, DateTimeOffset now, long? transcodeBps = null, bool? direct = null)
    {
        // Playing again after a stop: keep what played before it, the gap is not stream time. A stream that only
        // disappeared kept sending.
        if (entry.StoppedAt is { } stopped && entry.Reason != ReleaseReason.Orphaned)
        {
            AddEnded(entry, stopped);
            entry.CountedSince = now;
        }

        if (pausedSince is not { } since)
        {
            entry.PausedAt = null;
        }
        else if (entry.PausedAt is null)
        {
            // The server's value only counts for a stream first seen paused: a session still paused on the same item
            // must not age a reservation that was just granted. Never longer than the reservation exists.
            var before = entry.WasActive ? TimeSpan.Zero : Max(TimeSpan.Zero, Min(now - since, now - entry.Info.Since));
            entry.PausedAt = Elapsed - before;
        }

        var inactive = entry.Info.State == ReservationState.Inactive;

        // Without a limit the reserved bandwidth follows the transcode, which may only be reported later.
        if (entry.Info.LimitBps is null && transcodeBps is { } rate && rate != entry.FullReservedBps)
        {
            entry.FullReservedBps = rate;
            if (!inactive)
            {
                entry.Info = entry.Info with { ReservedBps = rate };
                Interlocked.Increment(ref _version);
            }
        }

        // Only a change counts, so that a taken over transcode keeps its reported rate. A method that is first known late
        // was in use all along.
        if (entry.Info.LimitBps is not null && direct is not null && direct != entry.Direct)
        {
            var switched = entry.Direct is not null;
            entry.Direct = direct;
            ChangeReserved(entry, Reservation(entry.Info, direct), now, sentUntilNow: switched);
        }

        var resumed = inactive && pausedSince is null;
        if (resumed)
        {
            entry.CountedSince = now;
            entry.Info = entry.Info with { ReservedBps = entry.FullReservedBps };
            Interlocked.Increment(ref _version);
        }

        entry.Activate(inactive && !resumed ? ReservationState.Inactive : ReservationState.Active);
        return resumed;
    }

    // Gives up the reserved bandwidth of streams that are paused too long.
    private void ReleasePaused(DateTimeOffset now, List<(ReservationInfo, ReleaseReason)> released)
    {
        if (_settings.ReleasePausedAfter is not { } after)
        {
            return;
        }

        var elapsed = Elapsed;
        foreach (var entry in _entries.Values)
        {
            if (entry.Info.State == ReservationState.Active && elapsed - entry.PausedAt is { } pausedFor && pausedFor >= after)
            {
                // The counted time ends where the pause began: a paused stream sends nothing.
                AddEnded(entry, now - pausedFor);
                entry.Info = entry.Info with { State = ReservationState.Inactive, ReservedBps = 0 };
                Interlocked.Increment(ref _version);
                released.Add((entry.Info with { PausedFor = pausedFor }, ReleaseReason.Paused));
            }
        }
    }

    private void AddEnded(Entry entry, DateTimeOffset end)
    {
        if (entry.WasActive)
        {
            _ended.Add((entry.Info.Session, entry.CountedSince, end, entry.Info.ReservedBps));
        }
    }

    private static bool IsStopOver(Entry entry, DateTimeOffset now) =>
        entry.Reason == ReleaseReason.Stopped && entry.Info.ExpiresAt <= now;

    private void StartRelease(Entry entry, DateTimeOffset now, ReleaseReason reason)
    {
        // A real stop replaces a running orphan wait: the stream sent until now and waits the configured grace.
        if (reason == ReleaseReason.Stopped && entry.Reason == ReleaseReason.Orphaned && entry.StoppedAt is not null)
        {
            entry.StoppedAt = null;
            entry.Info = entry.Info with { ExpiresAt = null };
        }

        // Traffic ends with the stop, not with the grace period.
        entry.StoppedAt ??= now;
        // A stream that only disappeared may well be playing, so it gets more time than a real stop.
        var wait = reason == ReleaseReason.Orphaned ? Max(_settings.Grace, AllocatorSettings.MinOrphanGrace) : _settings.Grace;
        var due = entry.StopRequested ? now : now + wait;
        if (entry.Info.ExpiresAt is { } current && current <= due)
        {
            return;
        }

        // An inactive stream stays inactive: it holds nothing that could be releasing.
        var state = entry.Info.State == ReservationState.Inactive ? ReservationState.Inactive : ReservationState.Releasing;
        entry.Info = entry.Info with { ExpiresAt = due, State = state };
        entry.Reason = reason;
    }

    private void RemoveDue(DateTimeOffset now, List<(ReservationInfo, ReleaseReason)> released)
    {
        // A measurement never reaches further back than this.
        var oldest = now - Max(_settings.AveragingWindow, UploadMeter.MaxAge) - UploadMeter.PollInterval;
        _ended.RemoveAll(e => e.End < oldest);
        var forgotten = now - Memory;
        Prune(_past, past => past.At < forgotten);
        Prune(_stops, stop => stop.At < forgotten);
        Prune(_stopAll, at => at < forgotten);
        Prune(_lastStop, at => at < forgotten);

        ReleasePaused(now, released);

        List<Entry>? due = null;
        foreach (var entry in _entries.Values)
        {
            if (entry.Info.ExpiresAt is { } at && at <= now)
            {
                (due ??= new()).Add(entry);
            }
        }

        if (due is null)
        {
            return;
        }

        foreach (var entry in due)
        {
            Remove(entry, entry.Reason, now, released);
        }
    }

    private static void Prune<TKey, TValue>(Dictionary<TKey, TValue> map, Func<TValue, bool> old)
        where TKey : notnull
    {
        foreach (var (key, value) in map)
        {
            if (old(value))
            {
                map.Remove(key);
            }
        }
    }

    private void Remove(Entry entry, ReleaseReason reason, DateTimeOffset now, List<(ReservationInfo, ReleaseReason)> released)
    {
        _entries.Remove(entry.Info.Session);
        AddEnded(entry, entry.StoppedAt ?? now);
        var key = (entry.Info.Session, entry.Info.ItemId);
        if (entry.StopRequested)
        {
            // The limit of a stream that was told to stop is never used again.
            _past.Remove(key);
        }
        else
        {
            _past[key] = (entry.Info, now);
        }

        Interlocked.Increment(ref _version);
        released.Add((entry.Info, reason));
    }

    private void Raise(List<(ReservationInfo, ReleaseReason)> released)
    {
        var handler = Released;
        if (handler is null)
        {
            return;
        }

        foreach (var (info, reason) in released)
        {
            handler(info, reason);
        }
    }

    private sealed class Entry
    {
        public Entry(ReservationInfo info)
        {
            Info = info;
            CountedSince = info.Since;
            FullReservedBps = info.ReservedBps;
        }

        public ReservationInfo Info { get; set; }

        /// <summary>Of the play that was last confirmed; null = unknown.</summary>
        public string? PlaySessionId { get; set; }

        /// <summary>
        /// Granted for a restart whose new play has not reported yet. It stays after the restart has ended, as the client
        /// may be late. A client that plays on under the old id keeps it set; the reconciliation then tracks the stream.
        /// </summary>
        public bool AwaitsNewPlay { get; set; }

        /// <summary>The play a restart replaced, whose late reports are ignored; null = none or unknown.</summary>
        public string? ReplacedPlay { get; set; }

        /// <summary>What the stream reserves while it is not inactive.</summary>
        public long FullReservedBps { get; set; }

        /// <summary>The play method last reported, see <see cref="PlayingStream.Direct"/>.</summary>
        public bool? Direct { get; set; }

        /// <summary>See <see cref="ReservationAllocator.RequestStop"/>.</summary>
        public bool StopRequested { get; set; }

        /// <summary>The stream played at least once, so a measurement can contain it.</summary>
        public bool WasActive { get; private set; }

        /// <summary>Start of the current pause on the monotonic clock; null = not paused.</summary>
        public TimeSpan? PausedAt { get; set; }

        /// <summary>Start of the current playing period; <see cref="ReservationInfo.Since"/> stays as shown.</summary>
        public DateTimeOffset CountedSince { get; set; }

        /// <summary>When playback stopped; null while it has not. Stays until it really plays again.</summary>
        public DateTimeOffset? StoppedAt { get; set; }

        public void Activate(ReservationState state)
        {
            Info = Info with { ExpiresAt = null, State = state };
            WasActive = true;
            StoppedAt = null;
        }

        /// <summary>Reason used when the reservation ends through ExpiresAt; pending without PlaybackStart = Expired.</summary>
        public ReleaseReason Reason { get; set; } = ReleaseReason.Expired;
    }
}
