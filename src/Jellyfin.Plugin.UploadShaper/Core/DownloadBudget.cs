namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>
/// The bandwidth all downloads share: follows the target down at once and up gradually.
/// Not thread-safe; time is a monotonic value passed in.
/// </summary>
public sealed class DownloadBudget
{
    /// <summary>A budget older than this is calculated again.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(1);

    /// <summary>Time to rise from the minimum to the maximum.</summary>
    public static readonly TimeSpan RiseTime = TimeSpan.FromSeconds(10);

    private TimeSpan? _updatedAt;
    private long _version;

    /// <summary>Current budget; 0 before the first <see cref="Update"/>.</summary>
    public long Bps { get; private set; }

    /// <param name="version">Changes whenever the stream reservations or settings change.</param>
    public bool IsDue(TimeSpan now, long version) =>
        _updatedAt is not { } at || now - at >= MaxAge || version != _version;

    public long Update(long targetBps, DownloadSettings settings, TimeSpan now, long version)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_updatedAt is { } at)
        {
            var rise = (long)((settings.MaxBps - settings.MinBps) * ((now - at) / RiseTime));
            // The minimum holds at once, also when it was just raised (with minimum = maximum there is no rise).
            Bps = Math.Max(settings.MinBps, Math.Min(targetBps, Bps + rise));
        }
        else
        {
            Bps = targetBps;
        }

        _updatedAt = now;
        _version = version;
        return Bps;
    }

    /// <summary>The next <see cref="Update"/> starts directly at its target; call when the first download opens or another configuration applies.</summary>
    public void Reset()
    {
        _updatedAt = null;
        Bps = 0;
    }
}
