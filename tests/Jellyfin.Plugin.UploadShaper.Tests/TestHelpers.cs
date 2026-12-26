using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Tests;

internal static class T
{
    public const long M = 1_000_000;
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    public static AllocatorSettings Settings(
        long capacityMbps = 30,
        long reserveMbps = 3,
        long[]? limits = null,
        TimeSpan? grace = null) =>
        new(capacityMbps * M, reserveMbps * M, (limits ?? new long[] { 10, 6, 4 }).Select(l => l * M).ToArray(),
            TimeSpan.FromSeconds(60), grace ?? Grace);

    /// <summary>A measurement whose samples cover the minute before <paramref name="now"/>.</summary>
    public static MeasuredUpload? Measured(long? bps, DateTimeOffset now) =>
        bps is { } value ? new(value, now.AddSeconds(-60), now) : null;

    /// <summary>Acquire without a measurement.</summary>
    public static AcquireResult Acquire(this ReservationAllocator allocator, ReservationRequest request, DateTimeOffset now) =>
        allocator.Acquire(request, (long?)null, now);

    /// <summary>Acquire without downloads.</summary>
    public static AcquireResult Acquire(this ReservationAllocator allocator, ReservationRequest request, long? measuredBps, DateTimeOffset now) =>
        allocator.Acquire(request, Measured(measuredBps, now), default, now);

    /// <summary>Snapshot without a measurement.</summary>
    public static AllocatorSnapshot Snapshot(this ReservationAllocator allocator, DateTimeOffset now) =>
        allocator.Snapshot((long?)null, now);

    /// <summary>Snapshot without downloads.</summary>
    public static AllocatorSnapshot Snapshot(this ReservationAllocator allocator, long? measuredBps, DateTimeOffset now) =>
        allocator.Snapshot(Measured(measuredBps, now), default, now);

    public static SessionKey Sess(int n) => new(new Guid(n, 0, 0, new byte[8]), "dev" + n);

    public static Guid Item(int n) => new(0, 0, 0, new byte[] { 1, 0, 0, 0, 0, 0, 0, (byte)n });

    public static ReservationRequest Req(int session, int item = 1, long? sourceMbps = null, bool remote = true) =>
        new(Sess(session), Item(item), remote, sourceMbps is null ? null : sourceMbps * M,
            "user" + session, "device" + session, "client", "item" + item);

    /// <summary>A remote session playing an item; the client last reported at <see cref="T0"/> unless said otherwise.</summary>
    public static PlayingStream Stream(
        int session,
        int item = 1,
        bool remote = true,
        DateTimeOffset? pausedSince = null,
        DateTimeOffset? reportedAt = null,
        long? transcodeMbps = null,
        string? playSessionId = null) =>
        new(Sess(session), Item(item), remote, pausedSince, reportedAt ?? T0, transcodeMbps * M, () => null,
            "user" + session, "device" + session, "client", "item" + item, playSessionId);

    /// <summary>Session number -> number of the item it is playing.</summary>
    public static IReadOnlyDictionary<SessionKey, PlayingStream> Playing(params (int Session, int Item)[] playing) =>
        playing.ToDictionary(p => Sess(p.Session), p => Stream(p.Session, p.Item));

    /// <summary>Like <see cref="Playing"/>, but every session is paused since <paramref name="since"/>.</summary>
    public static IReadOnlyDictionary<SessionKey, PlayingStream> Paused(DateTimeOffset since, params (int Session, int Item)[] paused) =>
        paused.ToDictionary(p => Sess(p.Session), p => Stream(p.Session, p.Item, pausedSince: since));

    public static long Mbps(this AcquireResult r) => r.LimitBps!.Value / M;

    /// <summary>Opens a download of which only the user matters.</summary>
    public static DownloadThrottle.Download Open(this DownloadThrottle throttle, Guid userId) => throttle.Open(new DownloadInfo(userId));
}

/// <summary>Collects log entries for assertions.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = new();

    public int Count(LogLevel level) => Entries.Count(e => e.Level == level);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));
}

/// <summary>Time that only moves through <see cref="Advance"/>; due timers fire there.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly List<ManualTimer> _timers = new();
    private TimeSpan _elapsed;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _elapsed.Ticks;

    public override DateTimeOffset GetUtcNow() => T.T0 + _elapsed;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        _timers.Add(timer);
        return timer;
    }

    public void Advance(TimeSpan time)
    {
        _elapsed += time;
        foreach (var timer in _timers.Where(t => t.Due <= _elapsed).ToList())
        {
            timer.Due = null;
            timer.Fire();
        }
    }

    private sealed class ManualTimer(ManualTime time, Action fire) : ITimer
    {
        public TimeSpan? Due { get; set; }

        public Action Fire { get; } = fire;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == global::System.Threading.Timeout.InfiniteTimeSpan ? null : time._elapsed + dueTime;
            return true;
        }

        public void Dispose() => Due = null;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
