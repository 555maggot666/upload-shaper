namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>Lets the same message (key) through at most once per minute so that recurring errors do not flood the log.</summary>
public sealed class LogThrottle
{
    private const int MaxKeys = 64;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, DateTimeOffset> _last = new();

    public LogThrottle(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool ShouldLog(string key)
    {
        var now = _clock();
        lock (_last)
        {
            if (_last.TryGetValue(key, out var at) && now - at >= TimeSpan.Zero && now - at < Interval)
            {
                return false;
            }

            if (_last.Count >= MaxKeys)
            {
                _last.Clear();
            }

            _last[key] = now;
            return true;
        }
    }
}
