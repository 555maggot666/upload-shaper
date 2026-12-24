using Jellyfin.Plugin.UploadShaper.Core;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>What is known about a download when it starts.</summary>
/// <param name="UserId"><see cref="Guid.Empty"/> = no user (API key).</param>
/// <param name="ItemId"><see cref="Guid.Empty"/> = unknown.</param>
/// <param name="Offset">Position in the file of the first byte sent.</param>
/// <param name="TotalBytes">Size of the file; null = unknown.</param>
public sealed record DownloadInfo(Guid UserId, Guid ItemId = default, string DeviceName = "", string ClientName = "", long Offset = 0, long? TotalBytes = null);

/// <summary>One open download at one point in time.</summary>
/// <param name="Id">Running number, unique while the server runs.</param>
/// <param name="RateBps">Average of the last full seconds, see <see cref="ByteHistory.RecentSpan"/>.</param>
/// <param name="BudgetBps">Equal share: per user with limited downloads, then per download. Null if unlimited or not limited after a failure.</param>
/// <param name="Progress">Part of the file the client has, 0 to 1; null = unknown.</param>
public sealed record DownloadItem(long Id, DownloadInfo Info, DateTimeOffset Since, long RateBps, long? BudgetBps, bool Unlimited, double? Progress);

/// <summary>The remote downloads at one point in time.</summary>
/// <param name="RateBps">Limited downloads only: average of the last 5 full seconds, 0 without an open one.</param>
/// <param name="BudgetBps">What all limited downloads may use now; rises gradually towards the target. Null if not limited or not calculable.</param>
/// <param name="TargetBps">What all limited downloads should get; null like <paramref name="BudgetBps"/>.</param>
/// <param name="Settings">Null when downloads are not limited.</param>
/// <param name="Failing">The budget cannot be calculated or an open download could not be limited.</param>
/// <param name="Items">All open downloads, limited or not, oldest first.</param>
public sealed record DownloadStatus(long RateBps, long? BudgetBps, long? TargetBps, DownloadSettings? Settings, bool Failing, IReadOnlyList<DownloadItem> Items);

/// <summary>
/// Lets all limited downloads share one budget: each asks before writing a piece and is resumed by a one-shot timer.
/// Unlimited downloads (see <see cref="DownloadPolicy"/>) never wait and are only counted.
/// No thread blocks and nothing runs while no download waits. Fails open: when the budget cannot be calculated
/// or downloads are not limited, everybody who waits continues at once. After a failure it tries again after
/// <see cref="DownloadBudget.MaxAge"/>.
/// Thread-safe; its lock is taken before those of the allocator and the meters.
/// </summary>
public sealed class DownloadThrottle : IDisposable
{
    private readonly ReservationService _reservations;
    private readonly DownloadMeter _meter;
    private readonly ILogger<DownloadThrottle> _logger;
    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private readonly ITimer _timer;
    private readonly object _lock = new();
    private readonly DownloadScheduler _scheduler = new();
    private readonly DownloadBudget _budget = new();
    private readonly Dictionary<DownloadFlow, Download> _downloads = new();
    private readonly LogThrottle _logThrottle = new();
    private DownloadPolicy _policy;
    private bool _disposed;
    private TimeSpan _retryAt;
    private bool _budgetFailed;
    private int _failedDownloads;
    private long _lastId;

    public DownloadThrottle(ReservationService reservations, DownloadMeter meter, ILogger<DownloadThrottle> logger, TimeProvider? time = null)
    {
        _reservations = reservations;
        _meter = meter;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _policy = reservations.DownloadPolicy;
        _startedAt = _time.GetTimestamp();
        _timer = _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan Elapsed => _time.GetElapsedTime(_startedAt);

    /// <summary>Open downloads, limited or not.</summary>
    public int OpenCount
    {
        get
        {
            lock (_lock)
            {
                return _downloads.Count;
            }
        }
    }

    /// <summary>Registers a download; dispose the handle when it ends.</summary>
    public Download Open(DownloadInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        lock (_lock)
        {
            ApplyPolicy();
            var download = new Download(this, _scheduler.Open(info.UserId), ++_lastId, info, _time.GetUtcNow())
            {
                Unlimited = _policy.IsUnlimited(info.UserId),
            };
            _downloads.Add(download.Flow, download);
            CountLimited();
            return download;
        }
    }

    /// <summary>Completes when the download may write <paramref name="bytes"/>; one call per download at a time.</summary>
    public async Task WaitAsync(Download download, int bytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource waiter;
        lock (_lock)
        {
            ApplyPolicy();
            if (_disposed || !_downloads.ContainsKey(download.Flow) || download.Unlimited || !TryRefresh())
            {
                return;
            }

            _scheduler.Request(download.Flow, bytes);
            download.Waiter = waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Pump();
        }

        using var registration = cancellationToken.Register(() => Withdraw(download, waiter, cancellationToken));
        await waiter.Task.ConfigureAwait(false);
    }

    /// <summary>Counts bytes a download has written.</summary>
    public void Record(Download download, long bytes)
    {
        ArgumentNullException.ThrowIfNull(download);
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            download.SentBytes += bytes;
            download.History.Add(bytes, now);
            _meter.Record(bytes, download.Unlimited, now);
        }
    }

    /// <summary>All open downloads and the budget of the limited ones; never throws for a failing calculation.</summary>
    public DownloadStatus Status()
    {
        lock (_lock)
        {
            ApplyPolicy();
            var active = _meter.LimitedCount;
            long? budget = null;
            long? target = null;
            try
            {
                var version = _reservations.Version;
                if (_reservations.DownloadTarget() is { } limit)
                {
                    target = limit.Bps;
                    budget = active == 0 ? limit.Bps : UpdateBudget(limit.Bps, limit.Settings, Elapsed, version);
                }

                // The calculation works again, also while no download asks: limit from the next piece on.
                _budgetFailed = false;
                _retryAt = default;
            }
            catch (Exception ex)
            {
                Fail(ex);
            }

            var now = _time.GetUtcNow();
            var rate = active == 0 ? 0 : _meter.RecentBps(unlimited: false, now);
            var failing = _policy.Limit is not null && (_budgetFailed || _failedDownloads > 0);
            return new DownloadStatus(rate, budget, target, _policy.Limit, failing, Items(budget, now));
        }
    }

    // Call with the lock held.
    private IReadOnlyList<DownloadItem> Items(long? budgetBps, DateTimeOffset now)
    {
        var limitedPerUser = _downloads.Values.Where(d => !d.Unlimited)
            .GroupBy(d => d.Info.UserId)
            .ToDictionary(g => g.Key, g => g.Count());
        return _downloads.Values
            .OrderBy(d => d.Id)
            .Select(d => new DownloadItem(
                d.Id,
                d.Info,
                d.Since,
                d.History.RecentBps(now, d.Since),
                d.Unlimited || d.Failed ? null : budgetBps / limitedPerUser.Count / limitedPerUser[d.Info.UserId],
                d.Unlimited,
                d.Info.TotalBytes is > 0 and var total ? Math.Min(1d, (double)(d.Info.Offset + d.SentBytes) / total) : null))
            .ToList();
    }

    /// <summary>A download could not be limited, for <see cref="Status"/>; call <see cref="EndFailure"/> once when it ends.</summary>
    /// <param name="download">Null if it was not opened.</param>
    public void BeginFailure(Download? download = null)
    {
        lock (_lock)
        {
            if (download is not null)
            {
                download.Failed = true;
            }

            _failedDownloads++;
        }
    }

    /// <summary>A download reported by <see cref="BeginFailure"/> has ended.</summary>
    public void EndFailure()
    {
        lock (_lock)
        {
            _failedDownloads--;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            // Without the timer nobody may wait any more.
            _disposed = true;
            _timer.Dispose();
            ReleaseAll();
        }
    }

    private void Close(Download download)
    {
        lock (_lock)
        {
            if (!_downloads.Remove(download.Flow))
            {
                return;
            }

            _scheduler.Close(download.Flow);
            download.Waiter?.TrySetCanceled();
            CountLimited();
        }
    }

    // Sorts the open downloads again once another configuration was applied. Call with the lock held; never throws.
    private void ApplyPolicy()
    {
        var policy = _reservations.DownloadPolicy;
        if (ReferenceEquals(policy, _policy))
        {
            return;
        }

        _policy = policy;
        foreach (var download in _downloads.Values)
        {
            download.Unlimited = policy.IsUnlimited(download.Flow.UserId);
            if (download.Unlimited)
            {
                _scheduler.Cancel(download.Flow);
                download.Waiter?.TrySetResult();
            }
        }

        // Send time booked with the former budget must not keep blocking.
        _scheduler.ResetPacing(Elapsed);
        // Directly at the new target, no gradual rise from the former budget.
        _budget.Reset();
        CountLimited();
    }

    private void CountLimited()
    {
        var count = _downloads.Values.Count(d => !d.Unlimited);

        // The first limited download starts directly at the target.
        if (_meter.LimitedCount == 0 && count > 0)
        {
            _budget.Reset();
        }

        _meter.LimitedCount = count;
    }

    private void Withdraw(Download download, TaskCompletionSource waiter, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            // Already granted: nothing to withdraw.
            if (waiter.TrySetCanceled(cancellationToken))
            {
                _scheduler.Cancel(download.Flow);
            }
        }
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            Pump();
        }
    }

    // Grants what is due and sets the timer for the rest. Call with the lock held; never throws.
    private void Pump()
    {
        ApplyPolicy();
        if (_scheduler.NextGrantAt is null || !TryRefresh())
        {
            return;
        }

        try
        {
            var now = Elapsed;
            while (_scheduler.TryGrant(now, _budget.Bps) is { } flow)
            {
                var download = _downloads[flow];
                download.Failed = false;   // limited again
                download.Waiter?.TrySetResult();
            }

            if (_scheduler.NextGrantAt is { } next)
            {
                // Whole milliseconds, rounded up, else the timer fires too early again and again.
                // Not longer than the budget lives, so that switching the limit off reaches everybody soon.
                var delay = Math.Clamp(Math.Ceiling((next - now).TotalMilliseconds), 1, DownloadBudget.MaxAge.TotalMilliseconds);
                _timer.Change(TimeSpan.FromMilliseconds(delay), Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // False = do not limit now; everybody who waits has been released.
    private bool TryRefresh()
    {
        try
        {
            var now = Elapsed;
            // Not once per piece while it keeps failing; nobody waits meanwhile.
            if (now < _retryAt)
            {
                return false;
            }

            var version = _reservations.Version;
            if (!_budget.IsDue(now, version))
            {
                return true;
            }

            var target = _reservations.DownloadTarget();
            _budgetFailed = false;
            if (target is { } limit)
            {
                UpdateBudget(limit.Bps, limit.Settings, now, version);
                return true;
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
            return false;
        }

        ReleaseAll();
        return false;
    }

    private long UpdateBudget(long targetBps, DownloadSettings settings, TimeSpan now, long version)
    {
        var before = _budget.Bps;
        var budget = _budget.Update(targetBps, settings, now, version);
        // Not at a start from 0: that would forget the send time booked by downloads that just ended.
        if (before > 0 && budget > before)
        {
            _scheduler.ResetPacing(now);
        }

        return budget;
    }

    // Releases first: whatever logging does, nobody keeps waiting.
    private void Fail(Exception ex)
    {
        _budgetFailed = true;
        _retryAt = Elapsed + DownloadBudget.MaxAge;
        ReleaseAll();
        LogFailure(ex);
    }

    private void ReleaseAll()
    {
        // Also makes the next piece ask for the target again.
        _budget.Reset();
        _scheduler.ResetPacing(Elapsed);
        foreach (var download in _downloads.Values)
        {
            _scheduler.Cancel(download.Flow);
            download.Waiter?.TrySetResult();
        }
    }

    private void LogFailure(Exception ex)
    {
        try
        {
            if (_logThrottle.ShouldLog(ex.GetType().Name + ex.Message))
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not limit the downloads, they continue unlimited.");
            }
        }
        catch (Exception)
        {
            // A broken log must not break a download or the timer.
        }
    }

    /// <summary>An open download.</summary>
    public sealed class Download : IDisposable
    {
        private readonly DownloadThrottle _owner;

        internal Download(DownloadThrottle owner, DownloadFlow flow, long id, DownloadInfo info, DateTimeOffset since)
        {
            _owner = owner;
            Flow = flow;
            Id = id;
            Info = info;
            Since = since;
        }

        internal DownloadFlow Flow { get; }

        internal long Id { get; }

        internal DownloadInfo Info { get; }

        internal DateTimeOffset Since { get; }

        internal long SentBytes { get; set; }

        internal ByteHistory History { get; } = new();

        internal bool Unlimited { get; set; }

        internal bool Failed { get; set; }

        internal TaskCompletionSource? Waiter { get; set; }

        public void Dispose() => _owner.Close(this);
    }
}
