using System.Globalization;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Api;

[ApiController]
[Route("UploadShaper")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces("application/json")]
public class UploadShaperController : ControllerBase
{
    private readonly ReservationService _reservations;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly IUserManager _users;
    private readonly IStatusLookup _lookup;
    private readonly DownloadThrottle _throttle;
    private readonly StreamStopper _stopper;
    private readonly ILogger<UploadShaperController> _logger;

    public UploadShaperController(
        ReservationService reservations,
        IServerConfigurationManager serverConfig,
        IUserManager users,
        IStatusLookup lookup,
        DownloadThrottle throttle,
        StreamStopper stopper,
        ILogger<UploadShaperController> logger)
    {
        _reservations = reservations;
        _serverConfig = serverConfig;
        _users = users;
        _lookup = lookup;
        _throttle = throttle;
        _stopper = stopper;
        _logger = logger;
    }

    /// <summary>
    /// Upload use, direct downloads, active streams, bandwidth saver, remote sessions, configuration errors and warnings about
    /// Jellyfin limits that are too low.
    /// </summary>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatusResponse> GetStatus() =>
        BuildStatus(
            _reservations,
            _serverConfig.Configuration.RemoteClientBitrateLimit,
            _users.GetUsers().Select(u => (u.Id, u.Username, u.RemoteClientBitrateLimit)),
            _lookup.GetItemDetails,
            _lookup.GetPlayback(),
            DateTimeOffset.UtcNow,
            _throttle.Status(),
            _stopper.RemoteStreams());

    /// <summary>Switches the bandwidth saver. Stored and applied at once, the other settings stay as they are.</summary>
    [HttpPut("BandwidthSaver")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<BandwidthSaverDto> SetBandwidthSaver([FromQuery, BindRequired] bool enabled)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (plugin.SetBandwidthSaver(enabled))
        {
            _logger.LogInformation("Upload Shaper: Bandwidth saver switched {State} by {Admin}", enabled ? "on" : "off", AdminName());
        }

        return ToDto(plugin.Configuration);
    }

    /// <summary>Stops all playing remote sessions and tells which of them really stopped.</summary>
    [HttpPost("StopStreams")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<StopStreamsResponse>> StopStreams()
    {
        var admin = AdminName();
        var result = await _stopper.StopAsync(User.JellyfinUserId() ?? Guid.Empty).ConfigureAwait(false);
        _logger.LogInformation(
            "Upload Shaper: Stop of active streams by {Admin}: {Stopped} of {Total} stopped, not confirmed: {NotConfirmed}",
            admin, result.Stopped, result.Total,
            result.NotConfirmed.Count == 0 ? "none" : string.Join(", ", result.NotConfirmed.Select(s => $"{s.UserName} ({s.DeviceName})")));
        return result;
    }

    /// <summary>All Jellyfin users, also hidden and disabled ones, for the setting of unlimited users.</summary>
    [HttpGet("Users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<NameIdPair>> GetUserList() => Ok(ToPairs(_users.GetUsers().Select(u => (u.Id, u.Username))));

    public static IReadOnlyList<NameIdPair> ToPairs(IEnumerable<(Guid Id, string Name)> users) =>
        users.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .Select(u => new NameIdPair { Id = u.Id.ToString("N"), Name = u.Name })
            .ToList();

    public static StatusResponse BuildStatus(
        ReservationService reservations,
        int globalLimitBps,
        IEnumerable<(Guid Id, string Name, int? LimitBps)> users,
        Func<Guid, ItemDetails?> itemDetails,
        IReadOnlyList<PlaybackSession> sessions,
        DateTimeOffset now,
        DownloadStatus? downloads = null,
        IReadOnlyList<RemoteStreamDto>? remoteStreams = null)
    {
        var config = reservations.Configuration;
        var snapshot = reservations.Snapshot();
        var highestLimitBps = config is null ? 0 : HighestLimitBps(config);

        var userList = users.ToList();
        var warnings = new List<WarningDto>();
        // A user's own limit above 0 replaces the global one, so that one only matters if a user has none.
        if (IsBelow(globalLimitBps, highestLimitBps) && userList.Any(u => u.LimitBps is not > 0))
        {
            warnings.Add(new WarningDto("Global", null, Mbps(globalLimitBps)));
        }

        var names = new Dictionary<Guid, string>();
        foreach (var (id, name, limit) in userList)
        {
            names[id] = name;
            if (limit is { } value && IsBelow(value, highestLimitBps))
            {
                warnings.Add(new WarningDto("User", name, Mbps(value)));
            }
        }

        var streams = (snapshot?.Reservations ?? Array.Empty<ReservationInfo>())
            .Select(t => ToDto(t, itemDetails(t.ItemId), sessions, now))
            .ToList();
        var upload = snapshot is null
            ? null
            : ToDto(snapshot.Usage, downloads, reservations.Measurement(), config?.AveragingWindowSeconds ?? 0, now);

        return new StatusResponse(
            config?.Enabled ?? false,
            reservations.Active,
            reservations.RuntimeError ?? (config is null ? "The plugin is not initialized: no configuration has been applied yet." : null),
            reservations.ConfigErrors,
            upload,
            Mbps(highestLimitBps),
            streams,
            warnings,
            downloads is null || !reservations.Active ? null : ToDto(downloads, itemDetails, names),
            config is null ? null : ToDto(config),
            remoteStreams,
            reservations.ReleasePausedAfterMinutes);
    }

    // An API key has no user; Jellyfin's user lookup rejects the empty id.
    private string AdminName() =>
        User.JellyfinUserId() is { } id && id != Guid.Empty && _users.GetUserById(id)?.Username is { } name ? name : "API key";

    private static BandwidthSaverDto ToDto(PluginConfiguration config)
    {
        var (stream, pool) = ConfigValidator.SaverMbps(config);
        // JSON has no NaN or infinity, and the status must survive an invalid configuration.
        return new(config.BandwidthSaver, double.IsFinite(stream) ? stream : 0, double.IsFinite(pool) ? pool : 0);
    }

    private static DownloadsDto ToDto(DownloadStatus d, Func<Guid, ItemDetails?> itemDetails, IReadOnlyDictionary<Guid, string> names) =>
        new(
            d.Items.Count,
            Mbps(d.RateBps),
            Mbps(d.BudgetBps),
            Mbps(d.TargetBps),
            Mbps(d.Settings?.MinBps),
            Mbps(d.Settings?.MaxBps),
            d.Failing,
            d.Items.Select(i => ToDto(i, i.Info.ItemId == Guid.Empty ? null : itemDetails(i.Info.ItemId), names)).ToList(),
            d.Items.GroupBy(i => i.Info.UserId).Select(g => ToDto(g.Key, g.ToList(), names)).ToList());

    private static DownloadDto ToDto(DownloadItem d, ItemDetails? details, IReadOnlyDictionary<Guid, string> names)
    {
        var image = details is { ImageItemId: not null, ImageTag: not null } ? details : null;
        return new DownloadDto(
            d.Id.ToString(CultureInfo.InvariantCulture),
            d.Info.ItemId.ToString("N"),
            details?.SeriesName,
            details?.Season,
            details?.Episode,
            image?.ImageItemId?.ToString("N"),
            image?.ImageTag,
            details?.Name,
            d.Info.UserId.ToString("N"),
            names.GetValueOrDefault(d.Info.UserId, string.Empty),
            d.Info.DeviceName,
            d.Info.ClientName,
            Mbps(d.RateBps),
            Mbps(d.BudgetBps),
            d.Unlimited,
            // Rounded down: 100 only when everything was sent.
            d.Progress is { } progress ? Math.Floor(progress * 1000) / 10 : null,
            d.Since.ToUniversalTime());
    }

    // Summed in bit/s, rounded once. No user budget if one of the downloads has none.
    private static DownloadUserDto ToDto(Guid userId, IReadOnlyList<DownloadItem> items, IReadOnlyDictionary<Guid, string> names) =>
        new(
            userId.ToString("N"),
            names.GetValueOrDefault(userId, string.Empty),
            items.Count,
            Mbps(items.Sum(i => i.RateBps)),
            Mbps(items.Any(i => i.BudgetBps is null) ? null : items.Sum(i => i.BudgetBps)),
            items.All(i => i.Unlimited));

    private static UploadDto ToDto(UploadUsage usage, DownloadStatus? downloads, UploadReading reading, int windowSeconds, DateTimeOffset now)
    {
        // Capped at the budget: right after the budget dropped, the average rate is still higher.
        // Not while failing: unlimited downloads really use more, and that must show.
        var downloadBps = downloads is null ? 0
            : downloads.Failing || downloads.BudgetBps is not { } budget ? downloads.RateBps
            : Math.Min(downloads.RateBps, budget);
        return new(
            Mbps(usage.CapacityBps),
            Mbps(usage.SafetyReserveBps),
            Mbps(usage.ReservedBps),
            Mbps(usage.OtherBps),
            Mbps(downloadBps),
            Mbps(usage.UsedBps + downloadBps),
            Mbps(usage.AvailableBps),
            new MeasurementDto(
                reading.State.ToString(),
                reading.AverageBps is { } average ? Mbps(average) : null,
                reading.LatestBps is { } latest ? Mbps(latest) : null,
                reading.LatestAt is { } at ? (int)Math.Max(0, (now - at).TotalSeconds) : null,
                windowSeconds));
    }

    private static StreamDto ToDto(ReservationInfo t, ItemDetails? details, IReadOnlyList<PlaybackSession> sessions, DateTimeOffset now)
    {
        var session = sessions.FirstOrDefault(s =>
            s.UserId == t.Session.UserId
            && string.Equals(s.DeviceId, t.Session.DeviceId, StringComparison.Ordinal)
            && s.ItemId == t.ItemId);
        var image = details is { ImageItemId: not null, ImageTag: not null } ? details : null;

        return new StreamDto(
            $"{t.Session.UserId:N}|{t.Session.DeviceId}",
            t.ItemId.ToString("N"),
            details?.SeriesName,
            details?.Season,
            details?.Episode,
            image?.ImageItemId?.ToString("N"),
            image?.ImageTag,
            t.SourceBps is { } source ? Mbps(source) : null,
            t.Reason.ToString(),
            Mbps(t.AvailableAtStartBps),
            session is null ? null : new PlaybackDto(session.Method.ToString(), session.VideoDirect, session.TargetBps is { } target ? Mbps(target) : null),
            t.UserName,
            t.DeviceName,
            t.ClientName,
            t.ItemName,
            Mbps(t.LimitBps),
            Mbps(t.ReservedBps),
            t.State.ToString(),
            t.Since.ToUniversalTime(),
            t.State == ReservationState.Releasing && t.ExpiresAt is { } expires
                ? (int)Math.Max(0, Math.Ceiling((expires - now).TotalSeconds))
                : null,
            t.State is ReservationState.Active or ReservationState.Inactive && t.PausedFor is { } pausedFor
                ? (int)pausedFor.TotalSeconds
                : null);
    }

    /// <summary>Highest configured stream limit from the raw values; 0 = unknown.</summary>
    private static long HighestLimitBps(PluginConfiguration config)
    {
        var max = (config.LimitsMbps ?? Array.Empty<double>()).Where(v => double.IsFinite(v) && v > 0).DefaultIfEmpty(0).Max();
        return (long)Math.Round(max * 1_000_000);
    }

    private static bool IsBelow(long limitBps, long highestLimitBps) => limitBps > 0 && limitBps < highestLimitBps;

    private static double Mbps(long bps) => Math.Round(bps / 1_000_000d, 2);

    private static double? Mbps(long? bps) => bps is { } value ? Mbps(value) : null;
}
