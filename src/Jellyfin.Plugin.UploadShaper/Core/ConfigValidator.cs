using Jellyfin.Plugin.UploadShaper.Configuration;

namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>Checks a <see cref="PluginConfiguration"/> and builds the <see cref="AllocatorSettings"/>. The config page applies the same rules.</summary>
public static class ConfigValidator
{
    private const double MaxMbps = 100_000;
    private const int MinWindowSeconds = 10;
    private const int MaxWindowSeconds = 3600;
    private const int MaxGraceSeconds = 86_400;
    private const int MaxPausedMinutes = 1440;
    private const double DefaultDownloadMinMbps = 4;
    private const double DefaultDownloadMaxMbps = 20;
    private const double DefaultSaverStreamMbps = 2.5;
    private const double DefaultSaverDownloadMbps = 3;

    public static ConfigResult Validate(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = new List<string>();

        var hasCapacity = TryToBps(config.UploadCapacityMbps, out var capacity);
        if (!hasCapacity)
        {
            errors.Add(IsTooHigh(config.UploadCapacityMbps)
                ? "Upload capacity must not exceed 100,000 Mbps."
                : "Upload capacity must be greater than 0 Mbps.");
        }

        var hasReserve = TryToBps(config.SafetyReserveMbps, out var reserve) || config.SafetyReserveMbps == 0;
        if (!hasReserve || (hasCapacity && reserve >= capacity))
        {
            errors.Add("Safety reserve must be 0 Mbps or more and lower than the upload capacity.");
        }

        var limits = ParseLimits(config.LimitsMbps, errors);
        if (hasCapacity && limits.Length > 0 && capacity < limits[^1])
        {
            errors.Add("Upload capacity must not be lower than the lowest stream limit.");
        }

        var url = config.MeasurementUrl?.Trim();
        if (!string.IsNullOrEmpty(url) && !IsHttpUrl(url))
        {
            errors.Add("Measurement URL must be a valid http or https address.");
        }

        if (config.AveragingWindowSeconds is < MinWindowSeconds or > MaxWindowSeconds)
        {
            errors.Add("Averaging window must be between 10 and 3600 seconds.");
        }

        if (config.GraceSeconds < 0)
        {
            errors.Add("Grace period must not be negative.");
        }
        else if (config.GraceSeconds > MaxGraceSeconds)
        {
            errors.Add("Enter a whole number of seconds from 0 to 86400.");
        }

        if (config.ReleasePausedAfterMinutes is < 0 or > MaxPausedMinutes)
        {
            errors.Add("Release paused streams after must be a whole number of minutes from 0 to 1440.");
        }

        // Unset values follow the capacity, so a configuration without them stays valid. Not checked when downloads are not limited.
        var downloadMax = config.DownloadMaxMbps ?? Math.Min(DefaultDownloadMaxMbps, config.UploadCapacityMbps);
        var downloadMin = config.DownloadMinMbps ?? Math.Min(DefaultDownloadMinMbps, downloadMax);
        if (hasCapacity && config.LimitDownloads)
        {
            // Below half a bit per second the value rounds to 0.
            var maxPositive = downloadMax * 1_000_000 >= 0.5;

            // An unset minimum follows the maximum, so it is never the field to correct.
            if (config.DownloadMinMbps is not null && !(downloadMin * 1_000_000 >= 0.5))
            {
                errors.Add("Minimum must be greater than 0 Mbps.");
            }
            else if (maxPositive && !(downloadMin <= downloadMax))
            {
                errors.Add("Minimum must not exceed the maximum.");
            }

            if (!maxPositive)
            {
                errors.Add("Maximum must be greater than 0 Mbps.");
            }
            else if (!(downloadMax <= config.UploadCapacityMbps))
            {
                errors.Add("Maximum must not exceed the upload capacity.");
            }
        }

        // Also checked while the saver is off, so that switching it on never makes the configuration invalid.
        var (saverStream, saverPool) = SaverMbps(config);
        if (hasCapacity)
        {
            CheckSaverValue("Limit per new stream", saverStream, config.UploadCapacityMbps, errors);
            CheckSaverValue("Download pool", saverPool, config.UploadCapacityMbps, errors);
        }

        if (errors.Count > 0)
        {
            return new ConfigResult(null, null, errors);
        }

        var settings = new AllocatorSettings(
            capacity,
            reserve,
            limits,
            TimeSpan.FromSeconds(config.AveragingWindowSeconds),
            TimeSpan.FromSeconds(config.GraceSeconds),
            ReleasePausedAfter: config.ReleasePausedAfterMinutes == 0 ? null : TimeSpan.FromMinutes(config.ReleasePausedAfterMinutes));
        TryToBps(downloadMin, out var minBps);
        TryToBps(downloadMax, out var maxBps);
        var downloads = config.LimitDownloads ? new DownloadSettings(minBps, maxBps) : null;
        if (config.BandwidthSaver)
        {
            TryToBps(saverStream, out var streamBps);
            TryToBps(saverPool, out var poolBps);
            settings = settings with { FixedLimitBps = streamBps };
            // Downloads are limited in this mode, also when they are not otherwise.
            downloads = new DownloadSettings(poolBps, poolBps);
        }

        return new ConfigResult(settings, downloads, errors);
    }

    /// <returns>The bandwidth saver's values in effect; unset ones follow the capacity.</returns>
    public static (double StreamMbps, double DownloadPoolMbps) SaverMbps(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return (
            config.BandwidthSaverStreamMbps ?? Math.Min(DefaultSaverStreamMbps, config.UploadCapacityMbps),
            config.BandwidthSaverDownloadMbps ?? Math.Min(DefaultSaverDownloadMbps, config.UploadCapacityMbps));
    }

    /// <returns>The readable user ids. Others are dropped, they are never a configuration error.</returns>
    public static IReadOnlySet<Guid> ParseUserIds(IReadOnlyList<string>? ids)
    {
        var result = new HashSet<Guid>();
        foreach (var id in ids ?? Array.Empty<string>())
        {
            // The all-zero id stands for requests without a user (API key); it must not exempt those.
            if (Guid.TryParse(id, out var userId) && userId != Guid.Empty)
            {
                result.Add(userId);
            }
        }

        return result;
    }

    /// <returns>The valid limits, descending and distinct.</returns>
    private static long[] ParseLimits(IReadOnlyList<double>? values, List<string> errors)
    {
        if (values is null || values.Count == 0)
        {
            errors.Add("Add at least one stream limit.");
            return Array.Empty<long>();
        }

        var result = new List<long>(values.Count);
        foreach (var value in values)
        {
            if (TryToBps(value, out var bps))
            {
                result.Add(bps);
            }
        }

        var tooHigh = values.Count(IsTooHigh);
        if (tooHigh > 0)
        {
            errors.Add("Each stream limit must not exceed 100,000 Mbps.");
        }

        if (result.Count + tooHigh < values.Count)
        {
            errors.Add("Each stream limit must be greater than 0 Mbps.");
        }

        return result.Distinct().OrderByDescending(v => v).ToArray();
    }

    private static void CheckSaverValue(string name, double mbps, double capacityMbps, List<string> errors)
    {
        // Below half a bit per second the value rounds to 0.
        if (!(mbps * 1_000_000 >= 0.5))
        {
            errors.Add($"{name} must be greater than 0 Mbps.");
        }
        else if (!(mbps <= capacityMbps))
        {
            errors.Add($"{name} must not exceed the upload capacity.");
        }
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0;

    private static bool IsTooHigh(double mbps) => double.IsFinite(mbps) && mbps > MaxMbps;

    private static bool TryToBps(double mbps, out long bps)
    {
        bps = 0;
        if (!double.IsFinite(mbps) || mbps <= 0 || mbps > MaxMbps)
        {
            return false;
        }

        bps = (long)Math.Round(mbps * 1_000_000, MidpointRounding.AwayFromZero);
        return bps > 0;
    }
}
