namespace Jellyfin.Plugin.UploadShaper.Core;

/// <summary>Bytes written per second, kept long enough to average them over the measurement span. Not thread-safe.</summary>
public sealed class ByteHistory
{
    /// <summary>Span of a current rate.</summary>
    public static readonly TimeSpan RecentSpan = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(20);

    // Ascending by Second (seconds since year 1, UTC); seconds without bytes have no entry.
    private readonly List<(long Second, long Bytes)> _buckets = new();

    /// <summary>Averaging window of the measurement; history is kept for at least this long.</summary>
    public TimeSpan Window { get; set; } = UploadMeter.MaxAge;

    public void Add(long bytes, DateTimeOffset now)
    {
        var second = now.UtcTicks / TimeSpan.TicksPerSecond;

        // The clock jumped back: later buckets count as written now.
        while (_buckets.Count > 0 && _buckets[^1].Second >= second)
        {
            bytes += _buckets[^1].Bytes;
            _buckets.RemoveAt(_buckets.Count - 1);
        }

        _buckets.Add((second, bytes));

        var keep = (Window > UploadMeter.MaxAge ? Window : UploadMeter.MaxAge) + Margin;
        var oldest = second - (long)keep.TotalSeconds;
        _buckets.RemoveRange(0, _buckets.FindIndex(b => b.Second >= oldest));
    }

    /// <summary>Average rate of the last full seconds, see <see cref="RecentSpan"/>.</summary>
    /// <param name="since">The span does not start before the second of this time.</param>
    public long RecentBps(DateTimeOffset now, DateTimeOffset? since = null)
    {
        // Full seconds only: the running one is not complete yet.
        var end = FullSecond(now);
        var from = end - RecentSpan;
        if (since is { } start && FullSecond(start) > from)
        {
            from = FullSecond(start);
        }

        return AverageBps(from, end);
    }

    /// <summary>Average rate between the two times; a bucket at an edge counts in proportion. 0 for an empty span.</summary>
    public long AverageBps(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from)
        {
            return 0;
        }

        double bytes = 0;
        foreach (var (second, count) in _buckets)
        {
            var start = second * TimeSpan.TicksPerSecond;
            var overlap = Math.Min(start + TimeSpan.TicksPerSecond, to.UtcTicks) - Math.Max(start, from.UtcTicks);
            if (overlap > 0)
            {
                bytes += count * ((double)overlap / TimeSpan.TicksPerSecond);
            }
        }

        return (long)Math.Round(bytes * 8 / (to - from).TotalSeconds);
    }

    private static DateTimeOffset FullSecond(DateTimeOffset time) => time.AddTicks(-(time.UtcTicks % TimeSpan.TicksPerSecond));
}
