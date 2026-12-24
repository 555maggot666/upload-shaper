namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>
/// Bytes the downloads write, limited and unlimited ones apart, and the number of open limited downloads.
/// Thread-safe; its lock is a leaf, nothing is called while holding it.
/// </summary>
public sealed class DownloadMeter
{
    private readonly object _lock = new();
    private readonly ByteHistory _limited = new();
    private readonly ByteHistory _unlimited = new();
    private int _limitedCount;

    /// <summary>Open downloads that are limited; set by the throttle.</summary>
    public int LimitedCount
    {
        get
        {
            lock (_lock)
            {
                return _limitedCount;
            }
        }

        set
        {
            lock (_lock)
            {
                _limitedCount = value;
            }
        }
    }

    /// <param name="window">Averaging window of the upload measurement.</param>
    public void Configure(TimeSpan window)
    {
        lock (_lock)
        {
            _limited.Window = window;
            _unlimited.Window = window;
        }
    }

    public void Record(long bytes, bool unlimited, DateTimeOffset now)
    {
        lock (_lock)
        {
            (unlimited ? _unlimited : _limited).Add(bytes, now);
        }
    }

    /// <summary>Average rate between the two times.</summary>
    public long AverageBps(bool unlimited, DateTimeOffset from, DateTimeOffset to)
    {
        lock (_lock)
        {
            return (unlimited ? _unlimited : _limited).AverageBps(from, to);
        }
    }

    /// <summary>Current rate, see <see cref="ByteHistory.RecentBps"/>.</summary>
    public long RecentBps(bool unlimited, DateTimeOffset now)
    {
        lock (_lock)
        {
            return (unlimited ? _unlimited : _limited).RecentBps(now);
        }
    }
}
