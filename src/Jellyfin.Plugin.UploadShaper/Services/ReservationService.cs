using System.Globalization;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>
/// Holds the <see cref="ReservationAllocator"/> and the last applied configuration.
/// Without a valid, enabled configuration nothing is allocated (<see cref="Acquire"/> returns null).
/// Releasing and reconciling keep working as long as an allocator exists.
/// </summary>
public sealed class ReservationService
{
    private static readonly DownloadPolicy NoLimit = new(null, new HashSet<Guid>());

    private readonly ILogger<ReservationService> _logger;
    private readonly UploadMeter _meter;
    private readonly DownloadMeter _downloads;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeProvider? _time;
    private readonly object _lock = new();
    private readonly LogThrottle _throttle = new();
    private ReservationAllocator? _allocator;
    private volatile string? _configFailure;
    private volatile string? _sweepFailure;
    private volatile string? _statusFailure;
    private volatile State _state = new(null, false, Array.Empty<string>(), NoLimit);

    public ReservationService(
        ILogger<ReservationService> logger,
        UploadMeter meter,
        DownloadMeter downloads,
        Func<DateTimeOffset>? clock = null,
        TimeProvider? time = null)
    {
        _logger = logger;
        _meter = meter;
        _downloads = downloads;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _time = time;
    }

    private sealed record State(PluginConfiguration? Configuration, bool Active, IReadOnlyList<string> Errors, DownloadPolicy Policy);

    /// <summary>Last applied configuration (null as long as none was applied).</summary>
    public PluginConfiguration? Configuration => _state.Configuration;

    /// <summary>Errors of the last applied configuration (empty = valid).</summary>
    public IReadOnlyList<string> ConfigErrors => _state.Errors;

    /// <summary>The plugin is enabled and its configuration is valid.</summary>
    public bool Active => _state.Active;

    /// <summary>Which downloads are limited; a new instance whenever a configuration was applied.</summary>
    public DownloadPolicy DownloadPolicy => _state.Policy;

    /// <summary>
    /// Last runtime error (initialization, applying the configuration, reconciling or <see cref="Snapshot()"/>), null = none.
    /// Cleared by the next successful configuration, reconciliation or snapshot.
    /// </summary>
    public string? RuntimeError => _configFailure ?? _sweepFailure ?? _statusFailure;

    /// <summary>The plugin could not be initialized; it does not step in until a valid configuration arrives.</summary>
    public void ReportInitializationFailure(string message)
    {
        _configFailure = message;
        _logger.LogWarning("Upload Shaper: {Message}", message);
    }

    public void ApplyConfiguration(PluginConfiguration configuration)
    {
        try
        {
            var result = ConfigValidator.Validate(configuration);
            var active = configuration.Enabled && result.Settings is not null;
            lock (_lock)
            {
                if (result.Settings is not null)
                {
                    if (_allocator is null)
                    {
                        _allocator = new ReservationAllocator(result.Settings, _time);
                        _allocator.Released += OnReleased;
                        _allocator.Resumed += OnResumed;
                    }
                    else
                    {
                        _allocator.UpdateSettings(result.Settings);
                    }
                }

                // Without this call the measurement service never sends a request.
                var url = configuration.MeasurementUrl?.Trim();
                var window = result.Settings?.AveragingWindow ?? UploadMeter.MaxAge;
                _meter.Configure(active && !string.IsNullOrEmpty(url) ? url : null, window);
                _downloads.Configure(window);
                var policy = new DownloadPolicy(
                    active ? result.Downloads : null,
                    ConfigValidator.ParseUserIds(configuration.UnlimitedDownloadUserIds));
                _state = new State(configuration, active, result.Errors, policy);
            }

            var unreadable = configuration.UnlimitedDownloadUserIds?.Where(id => !Guid.TryParse(id, out _)).ToList();
            if (unreadable is { Count: > 0 })
            {
                _logger.LogWarning("Upload Shaper: Ignored unreadable IDs in the users with unlimited downloads: {Ids}", string.Join(", ", unreadable));
            }

            _configFailure = null;
            if (result.Errors.Count > 0)
            {
                _logger.LogWarning("Upload Shaper: Invalid configuration, streams and downloads are not limited: {Errors}", string.Join(" ", result.Errors));
            }
        }
        catch (Exception ex)
        {
            _meter.Configure(null, UploadMeter.MaxAge);
            _state = new State(configuration, false, Array.Empty<string>(), NoLimit);
            _configFailure = "Could not apply the configuration: " + ex.Message;
            _logger.LogWarning(ex, "Upload Shaper: Could not apply the configuration, streams and downloads are not limited.");
        }
    }

    /// <summary>Grants or renews a stream limit; null when the plugin does not step in. Never waits for the measurement source.</summary>
    public AcquireResult? Acquire(ReservationRequest request)
    {
        var allocator = _allocator;
        if (!_state.Active || allocator is null)
        {
            return null;
        }

        var now = _clock();
        var measured = _meter.Read(now).Average;
        var result = allocator.Acquire(request, measured, Load(_state.Policy.Limit, measured, now), now);
        if (result is { Outcome: AcquireOutcome.Granted, Reservation: { } reservation })
        {
            _logger.LogInformation(
                "Upload Shaper: Stream limit granted: user {User}, device {Device}, title {Item}, {Limit} ({Reason}), {Available} Mbps available at start",
                request.UserName, request.DeviceName, request.ItemName, LimitText(reservation.LimitBps), reservation.Reason, ToMbps(reservation.AvailableAtStartBps));
        }

        return result;
    }

    /// <summary>See <see cref="ReservationAllocator.Confirm"/>.</summary>
    public void Confirm(SessionKey session, Guid? itemId, DateTimeOffset? pausedSince = null, string? playSessionId = null, bool started = false, bool? direct = null) =>
        _allocator?.Confirm(session, itemId, _clock(), pausedSince, playSessionId, started, direct);

    /// <summary>See <see cref="ReservationAllocator.BeginRelease"/>.</summary>
    public void BeginRelease(SessionKey session, Guid? itemId, bool lost = false, string? playSessionId = null) =>
        _allocator?.BeginRelease(session, itemId, _clock(), lost, playSessionId);

    /// <summary>
    /// Takes over a remote stream that plays without a reservation (see <see cref="ReservationAllocator.Adopt"/>), only while the
    /// plugin is active and for a session with a user.
    /// </summary>
    public void Adopt(PlayingStream stream)
    {
        var allocator = _allocator;
        if (!_state.Active || allocator is null || stream.Session.UserId == Guid.Empty || !allocator.CanAdopt(stream))
        {
            return;
        }

        long? sourceBps = null;
        try
        {
            sourceBps = stream.SourceBps();
        }
        catch (Exception ex)
        {
            if (_throttle.ShouldLog("source" + ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not determine the source bitrate of {Item}, it is treated as unknown.", stream.ItemName);
            }
        }

        if (allocator.Adopt(stream, sourceBps, _clock()) is { } reservation)
        {
            _logger.LogInformation(
                "Upload Shaper: Running stream taken over: user {User}, device {Device}, title {Item}, {Limit}, {Reserved} Mbps reserved{Source}",
                reservation.UserName, reservation.DeviceName, reservation.ItemName, LimitText(reservation.LimitBps), ToMbps(reservation.ReservedBps),
                reservation.SourceBps is null ? ", source bitrate unknown" : string.Empty);
        }
    }

    /// <summary>See <see cref="ReservationAllocator.RequestStop"/>; call before the stop command is sent.</summary>
    public void RequestStop(SessionKey session) => _allocator?.RequestStop(session, _clock());

    /// <summary>
    /// See <see cref="ReservationAllocator.BeginRestart"/>; call before the play command is sent, and only while
    /// <see cref="Active"/>.
    /// </summary>
    public PendingRestart? BeginRestart(SessionKey session, Guid itemId) => _allocator?.BeginRestart(session, itemId);

    /// <summary>See <see cref="ReservationAllocator.EndRestart"/>.</summary>
    // A restart can only come from the allocator, which is never dropped once it exists.
    public RestartResult EndRestart(PendingRestart restart, bool sendFailed = false) => _allocator!.EndRestart(restart, sendFailed);

    /// <summary>See <see cref="ReservationAllocator.IsRestarting"/>.</summary>
    public bool IsRestarting(SessionKey session) => _allocator?.IsRestarting(session) ?? false;

    /// <summary>
    /// Reconciles the reservations with the playing sessions (see <see cref="ReservationAllocator.Reconcile"/>) and takes over those
    /// without one (see <see cref="Adopt"/>). Failures set <see cref="RuntimeError"/> but never throw.
    /// </summary>
    public void Sweep(Func<IReadOnlyDictionary<SessionKey, PlayingStream>> playingSessions)
    {
        if (_allocator is not { } allocator)
        {
            return;
        }

        try
        {
            var playing = playingSessions();
            allocator.Reconcile(playing, _clock());
            string? failure = null;
            foreach (var stream in playing.Values)
            {
                // One stream that fails must not keep the others from being taken over.
                try
                {
                    Adopt(stream);
                }
                catch (Exception ex)
                {
                    failure = SweepFailed(ex);
                }
            }

            _sweepFailure = failure;
        }
        catch (Exception ex)
        {
            _sweepFailure = SweepFailed(ex);
        }
    }

    private string SweepFailed(Exception ex)
    {
        if (_throttle.ShouldLog(ex.GetType().Name + ex.Message))
        {
            _logger.LogWarning(ex, "Upload Shaper: Reconciliation with the playing sessions failed.");
        }

        return "Reconciliation failed: " + ex.Message;
    }

    /// <summary>
    /// Current reservations and upload use for the status; null as long as no valid configuration was ever applied, or if the
    /// calculation fails (see <see cref="RuntimeError"/>).
    /// </summary>
    public AllocatorSnapshot? Snapshot()
    {
        if (_allocator is not { } allocator)
        {
            return null;
        }

        try
        {
            var snapshot = Snapshot(allocator, _state.Policy.Limit);
            _statusFailure = null;
            return snapshot;
        }
        catch (Exception ex)
        {
            _statusFailure = "Could not calculate the upload use: " + ex.Message;
            if (_throttle.ShouldLog("snapshot" + ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not calculate the upload use, the status omits it.");
            }

            return null;
        }
    }

    /// <summary>Changes whenever stream reservations or settings change, see <see cref="ReservationAllocator.Version"/>.</summary>
    public long Version => _allocator?.Version ?? 0;

    /// <summary>Minutes in effect, which an invalid configuration does not change; 0 = never (also before the first valid one).</summary>
    public int ReleasePausedAfterMinutes => (int)(_allocator?.ReleasePausedAfter?.TotalMinutes ?? 0);

    /// <summary>
    /// Budget all downloads should share now, with its bounds; null when downloads are not limited
    /// (plugin or limit switched off, or invalid configuration).
    /// </summary>
    public (long Bps, DownloadSettings Settings)? DownloadTarget()
    {
        var allocator = _allocator;
        if (allocator is null || _state.Policy.Limit is not { } downloads)
        {
            return null;
        }

        var usage = Snapshot(allocator, downloads).Usage;
        return (usage.DownloadTarget(downloads), downloads);
    }

    private AllocatorSnapshot Snapshot(ReservationAllocator allocator, DownloadSettings? downloads)
    {
        var now = _clock();
        var measured = _meter.Read(now).Average;
        return allocator.Snapshot(measured, Load(downloads, measured, now), now);
    }

    // Both kinds are taken out of the measurement; the unlimited ones come back as other upload with their current rate.
    private DownloadLoad Load(DownloadSettings? limit, MeasuredUpload? measured, DateTimeOffset now) =>
        new(
            measured is null ? 0 : _downloads.AverageBps(unlimited: false, measured.From, measured.To),
            limit is not null && _downloads.LimitedCount > 0 ? limit.MinBps : 0,
            _downloads.RecentBps(unlimited: true, now),
            measured is null ? 0 : _downloads.AverageBps(unlimited: true, measured.From, measured.To));

    /// <summary>Current state of the upload measurement.</summary>
    public UploadReading Measurement() => _meter.Read(_clock());

    private void OnReleased(ReservationInfo reservation, ReleaseReason reason)
    {
        try
        {
            var reserved = ReservedMbps();
            if (reason == ReleaseReason.Paused)
            {
                _logger.LogInformation(
                    "Upload Shaper: Stream inactive after {Minutes} min paused: user {User}, device {Device}, title {Item}, {Limit}, {Reserved} Mbps still reserved",
                    (int)(reservation.PausedFor?.TotalMinutes ?? 0), reservation.UserName, reservation.DeviceName, reservation.ItemName, LimitText(reservation.LimitBps), reserved);
                return;
            }

            _logger.LogInformation(
                "Upload Shaper: Stream limit released ({Reason}): user {User}, device {Device}, title {Item}, {Limit}, {Reserved} Mbps still reserved",
                reason, reservation.UserName, reservation.DeviceName, reservation.ItemName, LimitText(reservation.LimitBps), reserved);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not log the release.");
        }
    }

    private void OnResumed(ReservationInfo reservation)
    {
        try
        {
            _logger.LogInformation(
                "Upload Shaper: Stream resumed: user {User}, device {Device}, title {Item}, {Limit}, {Reserved} Mbps reserved in total",
                reservation.UserName, reservation.DeviceName, reservation.ItemName, LimitText(reservation.LimitBps), ReservedMbps());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Upload Shaper: Could not log the resume.");
        }
    }

    private double ReservedMbps() => ToMbps(_allocator?.Snapshot(null, default, _clock()).Usage.ReservedBps ?? 0);

    private static double ToMbps(long bps) => Math.Round(bps / 1_000_000d, 2);

    // For the log: a stream that was already running has no limit.
    private static string LimitText(long? bps) =>
        bps is { } value ? string.Create(CultureInfo.InvariantCulture, $"{ToMbps(value)} Mbps") : "limit unknown";
}
