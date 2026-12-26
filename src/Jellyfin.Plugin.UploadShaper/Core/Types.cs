namespace Jellyfin.Plugin.UploadShaper.Core;

public readonly record struct SessionKey(Guid UserId, string DeviceId)
{
    /// <returns>"{user id}|{device id}", see <see cref="TryParse"/>.</returns>
    public override string ToString() => $"{UserId:N}|{DeviceId}";

    /// <summary>Reads <see cref="ToString"/>. Splits at the first "|" only, as a device id may contain it.</summary>
    public static bool TryParse(string? text, out SessionKey key)
    {
        var parts = text?.Split('|', 2);
        if (parts is [var user, { Length: > 0 } device] && Guid.TryParse(user, out var userId))
        {
            key = new SessionKey(userId, device);
            return true;
        }

        key = default;
        return false;
    }
}

/// <param name="LimitsBps">Stream limits, descending and distinct; never empty.</param>
/// <param name="AveragingWindow">Streams younger than this count as possibly not yet measured.</param>
/// <param name="FixedLimitBps">Every new stream gets exactly this (bandwidth saver); null = chosen from the limits.</param>
/// <param name="ReleasePausedAfter">A stream paused this long reserves nothing until it plays again; null = never.</param>
public sealed record AllocatorSettings(
    long CapacityBps,
    long SafetyReserveBps,
    IReadOnlyList<long> LimitsBps,
    TimeSpan AveragingWindow,
    TimeSpan Grace,
    long? FixedLimitBps = null,
    TimeSpan? ReleasePausedAfter = null)
{
    public static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Shortest wait before a stream that only disappeared is released, and how long after a stop its reports still
    /// count as late.
    /// </summary>
    public static readonly TimeSpan MinOrphanGrace = TimeSpan.FromSeconds(30);
}

public sealed record ReservationRequest(
    SessionKey Session,
    Guid ItemId,
    bool IsRemote,
    long? SourceBps,
    string UserName,
    string DeviceName,
    string ClientName,
    string ItemName,
    long? ClientMaxBps = null);

/// <summary>What a session is playing right now.</summary>
/// <param name="PausedSince">Null = playing.</param>
/// <param name="ReportedAt">Last report of the client itself.</param>
/// <param name="TranscodeBps">Null = no transcode or not reported.</param>
/// <param name="SourceBps">Slow lookup, only called for an adoption and outside the allocator's lock.</param>
/// <param name="PlaySessionId">Only known from events.</param>
/// <param name="JustStarted">Reported by a start event, so no measurement contains it yet.</param>
/// <param name="Direct">True = the source is sent as it is (direct play or stream), false = transcoded, null = not reported.</param>
public sealed record PlayingStream(
    SessionKey Session,
    Guid ItemId,
    bool IsRemote,
    DateTimeOffset? PausedSince,
    DateTimeOffset ReportedAt,
    long? TranscodeBps,
    Func<long?> SourceBps,
    string UserName,
    string DeviceName,
    string ClientName,
    string ItemName,
    string? PlaySessionId = null,
    bool JustStarted = false,
    bool? Direct = null);

/// <param name="LimitBps">Null = the stream was already running when the plugin noticed it.</param>
/// <param name="Since">When the limit was granted; without a limit when the stream was noticed.</param>
/// <param name="PausedFor">Length of the current pause; only set in snapshots and when released for being paused.</param>
/// <param name="ClientMaxBps">
/// The maximum the client last asked for, only if it is below what the stream would otherwise need; else null.
/// </param>
/// <param name="DirectLimitBps">
/// The limit the stream would have had without the client maximum when the limit was granted; direct play is reserved with
/// it. Null without a limit.
/// </param>
public sealed record ReservationInfo(
    SessionKey Session,
    Guid ItemId,
    string UserName,
    string DeviceName,
    string ClientName,
    string ItemName,
    long? LimitBps,
    long? SourceBps,
    long ReservedBps,
    DateTimeOffset Since,
    DateTimeOffset? ExpiresAt,
    ReservationState State,
    LimitReason Reason,
    long AvailableAtStartBps,
    TimeSpan? PausedFor = null,
    long? ClientMaxBps = null,
    long? DirectLimitBps = null);

/// <summary>
/// Why a stream got its limit; decided at allocation time. When the limit is reused, it only follows a changed client maximum.
/// </summary>
public enum LimitReason
{
    FitsSource,
    FitsClientLimit,
    LimitedByAvailable,
    CappedAtHighest,
    MinimumApplied,
    BitrateUnknown,
    BandwidthSaver,
    AlreadyRunning,
}

/// <summary>
/// Pending = waiting for PlaybackStart (new or requested again), Active = playing or briefly paused (ExpiresAt null),
/// Releasing = stop or orphan grace period running, Inactive = paused so long that nothing is reserved (also while a
/// stop or orphan grace period runs).
/// </summary>
public enum ReservationState { Pending = 0, Active = 1, Releasing = 2, Inactive = 3 }

public enum AcquireOutcome { Granted, Reused, NotRequired }

public sealed record AcquireResult(AcquireOutcome Outcome, long? LimitBps, ReservationInfo? Reservation);

public sealed record AllocatorSnapshot(IReadOnlyList<ReservationInfo> Reservations, UploadUsage Usage);

/// <summary>Measured average upload and the time span covered by the samples behind it.</summary>
public sealed record MeasuredUpload(long AverageBps, DateTimeOffset From, DateTimeOffset To);

/// <summary>Direct downloads as seen by the allocation; all zero = none.</summary>
/// <param name="RateBps">Limited download traffic within the measured time span.</param>
/// <param name="MinBps">Kept free for downloads while at least one limited download is open, else 0.</param>
/// <param name="UnlimitedBps">Current rate of the unlimited downloads.</param>
/// <param name="UnlimitedAverageBps">Unlimited download traffic within the measured time span.</param>
public readonly record struct DownloadLoad(long RateBps, long MinBps, long UnlimitedBps = 0, long UnlimitedAverageBps = 0);

/// <summary>Lower and upper bound of the budget all downloads share.</summary>
public sealed record DownloadSettings(long MinBps, long MaxBps);

/// <summary>Which downloads are limited; one instance per applied configuration, never changed.</summary>
/// <param name="Limit">Null when downloads are not limited (limit or plugin switched off, or invalid configuration).</param>
public sealed record DownloadPolicy(DownloadSettings? Limit, IReadOnlySet<Guid> UnlimitedUsers)
{
    public bool IsUnlimited(Guid userId) => Limit is null || UnlimitedUsers.Contains(userId);
}

/// <summary>Use of the upload at one point in time; one calculation for allocation and display.</summary>
/// <param name="ReservedBps">Sum reserved by all streams, including those in their grace period.</param>
/// <param name="OtherBps">
/// Measured upload that neither a stream nor a limited download accounts for. The current rate of the unlimited
/// downloads counts before the measurement shows it; without a measurement it is the only part.
/// </param>
/// <param name="DownloadMinBps">Kept free for open downloads.</param>
public sealed record UploadUsage(long CapacityBps, long SafetyReserveBps, long ReservedBps, long OtherBps, long DownloadMinBps)
{
    public long UsedBps => ReservedBps + OtherBps;

    /// <summary>Free for new streams.</summary>
    public long AvailableBps => Math.Max(0, RestBps - DownloadMinBps);

    // Negative when overbooked.
    private long RestBps => CapacityBps - SafetyReserveBps - UsedBps;

    /// <summary>Budget all downloads should share now.</summary>
    public long DownloadTarget(DownloadSettings downloads) => Math.Clamp(RestBps, downloads.MinBps, downloads.MaxBps);
}

/// <summary>Paused only gives up the reserved bandwidth, the reservation stays; the others remove the reservation.</summary>
public enum ReleaseReason { Stopped, Replaced, Orphaned, Expired, Paused }

/// <param name="Downloads">Null when downloads are not limited or the configuration is invalid.</param>
public sealed record ConfigResult(AllocatorSettings? Settings, DownloadSettings? Downloads, IReadOnlyList<string> Errors);
