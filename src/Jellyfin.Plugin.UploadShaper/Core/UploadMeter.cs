namespace Jellyfin.Plugin.UploadShaper.Core;

public enum MeasurementState
{
    NotConfigured,
    Waiting,
    Valid,
    Stale,
    Unreachable,
    InvalidResponse
}

/// <summary>Measured upload at one point in time. <paramref name="Average"/> is only set when the state is Valid.</summary>
public sealed record UploadReading(MeasurementState State, MeasuredUpload? Average, long? LatestBps, DateTimeOffset? LatestAt)
{
    public long? AverageBps => Average?.AverageBps;
}

/// <summary>Keeps the recent upload samples of one measurement source and averages them. Thread-safe.</summary>
public sealed class UploadMeter
{
    /// <summary>A sample older than this is no longer usable.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    /// <summary>How often the source is asked; each sample is taken as the average of this time before it.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    // Ascending by At (source timestamp). Seen = min(At, receive time) is what ages: a value from the future gets no extra lifetime.
    private readonly List<(long Bps, DateTimeOffset At, DateTimeOffset Seen)> _samples = new();
    private string? _url;
    private TimeSpan _window = MaxAge;
    private MeasurementState? _failure;

    /// <summary>Null means that no measurement is configured.</summary>
    public string? Url
    {
        get
        {
            lock (_lock)
            {
                return _url;
            }
        }
    }

    public void Configure(string? url, TimeSpan window)
    {
        lock (_lock)
        {
            if (!string.Equals(url, _url, StringComparison.Ordinal))
            {
                _url = url;
                _samples.Clear();
                _failure = null;
            }

            _window = window;
        }
    }

    public void Record(string url, long uploadBps, DateTimeOffset at, DateTimeOffset now)
    {
        lock (_lock)
        {
            // A late answer from a previous URL must not count.
            if (url != _url)
            {
                return;
            }

            _failure = null;
            ClampSeen(now);

            if (_samples.Count > 0)
            {
                // The source repeats its last value until it has a new one.
                if (at == _samples[^1].At)
                {
                    return;
                }

                // The source clock jumped back: the old samples are not comparable any more.
                if (at < _samples[^1].At)
                {
                    _samples.Clear();
                }
            }

            _samples.RemoveAll(s => now - s.Seen > _window);
            _samples.Add((uploadBps, at, at < now ? at : now));
        }
    }

    /// <param name="url">The URL that was requested.</param>
    /// <param name="failure">Unreachable or InvalidResponse.</param>
    public void RecordFailure(string url, MeasurementState failure)
    {
        lock (_lock)
        {
            // Unusable data is only cleared by a usable answer, not by a later connection problem.
            if (url == _url && _failure != MeasurementState.InvalidResponse)
            {
                _failure = failure;
            }
        }
    }

    public UploadReading Read(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_url is null)
            {
                return new(MeasurementState.NotConfigured, null, null, null);
            }

            ClampSeen(now);
            (long Bps, DateTimeOffset At, DateTimeOffset Seen)? latest = _samples.Count > 0 ? _samples[^1] : null;

            // Unusable data counts at once; an unreachable source only once the last sample is too old.
            MeasurementState state;
            if (_failure == MeasurementState.InvalidResponse)
            {
                state = MeasurementState.InvalidResponse;
            }
            else if (latest is null)
            {
                state = _failure is null ? MeasurementState.Waiting : MeasurementState.Unreachable;
            }
            else if (now - latest.Value.Seen > MaxAge)
            {
                state = _failure is null ? MeasurementState.Stale : MeasurementState.Unreachable;
            }
            else
            {
                state = MeasurementState.Valid;
            }

            MeasuredUpload? average = null;
            if (state == MeasurementState.Valid)
            {
                var inWindow = _samples.Where(s => now - s.Seen <= _window).ToList();
                // A window shorter than the sample age falls back to the last sample.
                if (inWindow.Count == 0)
                {
                    inWindow.Add(latest!.Value);
                }

                // The span of these samples, not [now - window, now]: streams are subtracted over the same time.
                average = new((long)Math.Round(inWindow.Average(s => s.Bps)), inWindow[0].Seen - PollInterval, inWindow[^1].Seen);
            }

            return new(state, average, latest?.Bps, latest?.Seen);
        }
    }

    // The host clock jumped back: a receive time in the future would keep its sample valid for too long.
    private void ClampSeen(DateTimeOffset now)
    {
        for (var i = 0; i < _samples.Count; i++)
        {
            if (_samples[i].Seen > now)
            {
                _samples[i] = (_samples[i].Bps, _samples[i].At, now);
            }
        }
    }
}
