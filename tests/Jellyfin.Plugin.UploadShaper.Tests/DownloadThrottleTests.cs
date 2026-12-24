using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class DownloadThrottleTests
{
    private const int Piece = 16 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly ManualTime _time = new();
    private readonly DownloadMeter _meter = new();
    private readonly UploadMeter _upload = new();
    private readonly ListLogger<DownloadThrottle> _log = new();
    private readonly ReservationService _reservations;
    private readonly DownloadThrottle _throttle;
    private bool _broken;
    private int _failures;

    public DownloadThrottleTests()
    {
        _reservations = new ReservationService(
            NullLogger<ReservationService>.Instance,
            _upload,
            _meter,
            () =>
            {
                if (_broken)
                {
                    _failures++;
                    throw new InvalidOperationException("broken budget");
                }

                return _time.GetUtcNow();
            });
        Apply();
        _throttle = new DownloadThrottle(_reservations, _meter, _log, _time);
    }

    private void Apply(bool limit = true, double min = 4, double max = 16, params Guid[] unlimited) =>
        Apply(false, limit, min, max, unlimited);

    private void Apply(bool saver, bool limit, double min, double max, params Guid[] unlimited) =>
        _reservations.ApplyConfiguration(new PluginConfiguration
        {
            BandwidthSaver = saver,
            UploadCapacityMbps = 100,
            SafetyReserveMbps = 0,
            LimitDownloads = limit,
            DownloadMinMbps = min,
            DownloadMaxMbps = max,
            UnlimitedDownloadUserIds = unlimited.Select(id => id.ToString("N")).ToArray(),
        });

    private Task Wait(DownloadThrottle.Download download, CancellationToken token = default) =>
        _throttle.WaitAsync(download, Piece, token);

    [Fact]
    public async Task The_next_piece_waits_until_the_budget_allows_it()
    {
        using var download = _throttle.Open(Guid.NewGuid());
        await Wait(download).WaitAsync(Limit);
        var second = Wait(download);

        _time.Advance(TimeSpan.FromMilliseconds(7));
        Assert.False(second.IsCompleted);

        // 16 KB at 16 Mbps take 8.192 ms.
        _time.Advance(TimeSpan.FromMilliseconds(3));
        await second.WaitAsync(Limit);
    }

    [Fact]
    public async Task Downloads_one_after_another_keep_to_the_budget()
    {
        using (var first = _throttle.Open(Guid.NewGuid()))
        {
            await Wait(first).WaitAsync(Limit);
        }

        for (var i = 0; i < 8; i++)
        {
            using var next = _throttle.Open(Guid.NewGuid());
            var waiting = Wait(next);
            Assert.False(waiting.IsCompleted);
            // 16 KB at 16 Mbps take 8.192 ms.
            _time.Advance(TimeSpan.FromMilliseconds(9));
            await waiting.WaitAsync(Limit);
        }
    }

    [Fact]
    public void Failing_lasts_until_every_failed_download_has_ended()
    {
        _throttle.BeginFailure();
        _throttle.BeginFailure();
        _throttle.EndFailure();
        Assert.True(_throttle.Status().Failing);

        _throttle.EndFailure();
        Assert.False(_throttle.Status().Failing);
    }

    [Fact]
    public async Task A_failing_budget_releases_everybody_and_warns_once()
    {
        using var first = _throttle.Open(Guid.NewGuid());
        using var second = _throttle.Open(Guid.NewGuid());
        await Wait(first).WaitAsync(Limit);
        var waiting = new[] { Wait(first), Wait(second) };
        Assert.All(waiting, task => Assert.False(task.IsCompleted));

        _broken = true;
        _time.Advance(TimeSpan.FromSeconds(1));

        await Task.WhenAll(waiting).WaitAsync(Limit);
        // Not calculated again for every piece.
        Assert.All(Enumerable.Range(0, 100), _ => Assert.True(Wait(first).IsCompletedSuccessfully));
        Assert.Equal(1, _failures);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(Wait(first).IsCompletedSuccessfully);
        Assert.Equal(2, _failures);
        Assert.Equal(1, _log.Count(LogLevel.Warning));

        // Tried again a second later once the budget works.
        _broken = false;
        _time.Advance(TimeSpan.FromSeconds(1));
        // After the idle second a short burst is allowed (50 ms, about 7 pieces), then pieces wait again.
        Assert.Contains(Enumerable.Range(0, 10), _ => !Wait(first).IsCompleted);
        Assert.False(_throttle.Status().Failing);
    }

    [Fact]
    public async Task Waiting_downloads_are_released_before_logging_and_even_if_logging_throws()
    {
        var logger = new ThrowingLogger();
        using var throttle = new DownloadThrottle(_reservations, _meter, logger, _time);
        using var download = throttle.Open(Guid.NewGuid());
        await throttle.WaitAsync(download, Piece, default).WaitAsync(Limit);
        var waiting = throttle.WaitAsync(download, Piece, default);
        bool? releasedFirst = null;
        // The continuation runs on the thread pool, so give it a moment while the logger still blocks.
        logger.OnLog = () => releasedFirst = SpinWait.SpinUntil(() => waiting.IsCompleted, TimeSpan.FromSeconds(1));

        _broken = true;
        _time.Advance(TimeSpan.FromSeconds(1));

        await waiting.WaitAsync(Limit);
        Assert.True(releasedFirst);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_tiny_budget_does_not_keep_blocking(bool switchedOff)
    {
        Apply(min: 0.001, max: 0.001);
        using var download = _throttle.Open(Guid.NewGuid());
        await Wait(download).WaitAsync(Limit);
        var waiting = Wait(download); // 16 KB at 1 kbps take more than two minutes.

        Apply(limit: !switchedOff);
        _time.Advance(TimeSpan.FromSeconds(1));
        await waiting.WaitAsync(Limit);

        Apply();
        _time.Advance(TimeSpan.FromSeconds(1));
        var next = Wait(download);
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await next.WaitAsync(Limit);
    }

    [Fact]
    public async Task Cancelling_removes_the_waiting_request()
    {
        using var first = _throttle.Open(Guid.NewGuid());
        using var second = _throttle.Open(Guid.NewGuid());
        await Wait(first).WaitAsync(Limit);
        using var abort = new CancellationTokenSource();
        var cancelled = Wait(first, abort.Token);
        var other = Wait(second);

        abort.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Limit));
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await other.WaitAsync(Limit);
        // Would throw if the download were still waiting.
        var again = Wait(first);
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await again.WaitAsync(Limit);
    }

    [Fact]
    public async Task Disposing_the_download_ends_its_wait_and_counts_it_no_more()
    {
        var download = _throttle.Open(Guid.NewGuid());
        await Wait(download).WaitAsync(Limit);
        var waiting = Wait(download);
        Assert.Equal((1, 1), (_throttle.OpenCount, _meter.LimitedCount));

        download.Dispose();
        download.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Limit));
        Assert.Equal((0, 0), (_throttle.OpenCount, _meter.LimitedCount));
        Assert.True(Wait(download).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Switching_the_limit_off_releases_the_waiting_downloads()
    {
        using var download = _throttle.Open(Guid.NewGuid());
        await Wait(download).WaitAsync(Limit);
        var waiting = Wait(download);

        Apply(limit: false);
        _time.Advance(TimeSpan.FromMilliseconds(10));

        await waiting.WaitAsync(Limit);
        Assert.True(Wait(download).IsCompletedSuccessfully);
        var status = _throttle.Status();
        Assert.Equal((null, null, null, false), (status.Settings, status.BudgetBps, status.TargetBps, status.Failing));
        var item = Assert.Single(status.Items);
        Assert.True(item.Unlimited);
        Assert.Null(item.BudgetBps);
    }

    [Fact]
    public async Task Disposing_the_throttle_releases_everybody_for_good()
    {
        using var download = _throttle.Open(Guid.NewGuid());
        await Wait(download).WaitAsync(Limit);
        var waiting = Wait(download);

        _throttle.Dispose();

        await waiting.WaitAsync(Limit);
        Assert.True(Wait(download).IsCompletedSuccessfully);
        Assert.True(Wait(download).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task An_unlimited_download_never_waits_and_is_not_in_the_pool()
    {
        var listed = Guid.NewGuid();
        Apply(unlimited: listed);
        using var unlimited = _throttle.Open(listed);
        using var limited = _throttle.Open(Guid.NewGuid());

        Assert.All(Enumerable.Range(0, 100), _ => Assert.True(Wait(unlimited).IsCompletedSuccessfully));
        Assert.Equal((2, 1), (_throttle.OpenCount, _meter.LimitedCount));
        Assert.Equal(new[] { true, false }, _throttle.Status().Items.Select(i => i.Unlimited));

        // The limited one still waits for its turn.
        await Wait(limited).WaitAsync(Limit);
        Assert.False(Wait(limited).IsCompleted);
    }

    [Fact]
    public async Task A_change_of_the_unlimited_users_reaches_open_downloads_both_ways()
    {
        var user = Guid.NewGuid();
        Apply(min: 0.001, max: 0.001);
        using var download = _throttle.Open(user);
        await Wait(download).WaitAsync(Limit);
        var waiting = Wait(download); // 16 KB at 1 kbps take more than two minutes.
        Assert.False(waiting.IsCompleted);

        Apply(min: 0.001, max: 0.001, unlimited: user);
        _time.Advance(TimeSpan.FromSeconds(1));

        await waiting.WaitAsync(Limit);
        Assert.True(Wait(download).IsCompletedSuccessfully);
        Assert.Equal(0, _meter.LimitedCount);

        Apply();
        await Wait(download).WaitAsync(Limit);
        var next = Wait(download);
        Assert.False(next.IsCompleted);
        Assert.Equal(1, _meter.LimitedCount);
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await next.WaitAsync(Limit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_bandwidth_saver_shares_its_pool_at_once_and_ends_without_a_rise(bool limit)
    {
        var listed = Guid.NewGuid();
        Apply(false, limit, 4, 12, listed);
        using var first = _throttle.Open(Guid.NewGuid());
        using var second = _throttle.Open(Guid.NewGuid());
        using var exempt = _throttle.Open(listed);
        long?[] Budgets() => _throttle.Status().Items.Select(i => i.BudgetBps).ToArray();
        long? normal = limit ? 6 * T.M : null;
        Assert.Equal(new[] { normal, normal, null }, Budgets());

        Apply(true, limit, 4, 12, listed);
        Assert.Equal(new long?[] { 1_500_000, 1_500_000, null }, Budgets());
        Assert.Equal(3 * T.M, _throttle.Status().BudgetBps);
        Assert.All(Enumerable.Range(0, 100), _ => Assert.True(Wait(exempt).IsCompletedSuccessfully));
        await Wait(first).WaitAsync(Limit);
        var waiting = Wait(first);
        // 16 KB at 3 Mbps take 43.7 ms.
        _time.Advance(TimeSpan.FromMilliseconds(40));
        Assert.False(waiting.IsCompleted);
        _time.Advance(TimeSpan.FromMilliseconds(5));
        await waiting.WaitAsync(Limit);

        Apply(false, limit, 4, 12, listed);
        Assert.Equal(new[] { normal, normal, null }, Budgets());
    }

    [Fact]
    public async Task The_all_zero_id_does_not_exempt_downloads_without_a_user()
    {
        Apply(unlimited: Guid.Empty);
        using var download = _throttle.Open(Guid.Empty);
        await Wait(download).WaitAsync(Limit);
        var waiting = Wait(download);

        Assert.False(waiting.IsCompleted);
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await waiting.WaitAsync(Limit);
    }

    [Fact]
    public void A_new_unlimited_download_counts_next_to_measured_upload_until_it_leaves_the_window()
    {
        const string url = "http://meter.test/upload";
        var user = Guid.NewGuid();
        _reservations.ApplyConfiguration(new PluginConfiguration
        {
            UploadCapacityMbps = 100,
            MeasurementUrl = url,
            UnlimitedDownloadUserIds = new[] { user.ToString("N") },
        });
        void Measure(long mbps) => _upload.Record(url, mbps * T.M, _time.GetUtcNow(), _time.GetUtcNow());
        long Other() => _reservations.Snapshot()!.Usage.OtherBps;

        Measure(10); // something unrelated
        using (var download = _throttle.Open(user))
        {
            for (var second = 0; second < 10; second++)
            {
                _throttle.Record(download, T.M); // 8 Mbps
                _time.Advance(TimeSpan.FromSeconds(1));
                if (second == 5)
                {
                    Assert.Equal(18 * T.M, Other()); // not in the measurement yet
                }
            }

            _reservations.ApplyConfiguration(new PluginConfiguration
            {
                UploadCapacityMbps = 100,
                MeasurementUrl = url,
                AveragingWindowSeconds = 10,
                UnlimitedDownloadUserIds = new[] { user.ToString("N") },
            });
            Measure(18); // unrelated and the download
            Assert.Equal(18 * T.M, Other());
        }

        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(18 * T.M, Other()); // still in the measurement
        _time.Advance(TimeSpan.FromSeconds(10));
        Measure(10);
        Assert.Equal(10 * T.M, Other());
    }

    [Theory]
    [InlineData(true, false, 12, 4)]
    [InlineData(false, false, 20, 0)]
    [InlineData(true, true, 20, 0)]
    public void Only_limited_downloads_are_taken_out_of_the_measured_upload(bool limit, bool listed, long otherMbps, long minMbps)
    {
        const string url = "http://meter.test/upload";
        var user = Guid.NewGuid();
        _reservations.ApplyConfiguration(new PluginConfiguration
        {
            UploadCapacityMbps = 100,
            MeasurementUrl = url,
            LimitDownloads = limit,
            UnlimitedDownloadUserIds = listed ? new[] { user.ToString() } : Array.Empty<string>(),
        });
        using var download = _throttle.Open(user);
        for (var second = 0; second < 10; second++)
        {
            _throttle.Record(download, T.M); // 8 Mbps
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        _upload.Record(url, 20 * T.M, _time.GetUtcNow(), _time.GetUtcNow());

        var usage = _reservations.Snapshot()!.Usage;
        Assert.Equal((otherMbps * T.M, minMbps * T.M), (usage.OtherBps, usage.DownloadMinBps));
        Assert.Equal(limit, _reservations.DownloadTarget() is not null);
    }

    [Fact]
    public void Status_shows_the_rate_of_the_last_five_seconds_and_the_budget()
    {
        var idle = _throttle.Status();
        Assert.Equal((0L, 16 * T.M, 16 * T.M), (idle.RateBps, idle.BudgetBps, idle.TargetBps));
        Assert.Equal(new DownloadSettings(4 * T.M, 16 * T.M), idle.Settings);
        Assert.Empty(idle.Items);

        using var download = _throttle.Open(Guid.NewGuid());
        for (var second = 0; second < 5; second++)
        {
            _throttle.Record(download, T.M);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        var busy = _throttle.Status();
        Assert.Equal(8 * T.M, busy.RateBps);
        Assert.Equal(8 * T.M, Assert.Single(busy.Items).RateBps);
    }

    [Fact]
    public void Each_download_gets_an_equal_share_per_user_then_per_download()
    {
        var listed = Guid.NewGuid();
        var (anna, ben) = (Guid.NewGuid(), Guid.NewGuid());
        Apply(unlimited: listed);
        using var first = _throttle.Open(anna);
        using var unlimited = _throttle.Open(listed);
        using var second = _throttle.Open(anna);
        using var third = _throttle.Open(ben);

        var items = _throttle.Status().Items;

        Assert.Equal(new[] { anna, listed, anna, ben }, items.Select(i => i.Info.UserId));
        Assert.Equal(new long?[] { 4 * T.M, null, 4 * T.M, 8 * T.M }, items.Select(i => i.BudgetBps));
        Assert.Equal(new[] { false, true, false, false }, items.Select(i => i.Unlimited));
        Assert.Equal(4, items.Select(i => i.Id).Distinct().Count());

        // Without the other user's download the share of each user is all there is.
        third.Dispose();
        Assert.Equal(new long?[] { 8 * T.M, null, 8 * T.M }, _throttle.Status().Items.Select(i => i.BudgetBps));
    }

    [Fact]
    public void Each_download_has_its_own_rate_from_its_start_on()
    {
        using var old = _throttle.Open(Guid.NewGuid());
        for (var second = 0; second < 5; second++)
        {
            _throttle.Record(old, T.M); // 8 Mbps
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        using var fresh = _throttle.Open(Guid.NewGuid());
        _throttle.Record(fresh, T.M / 2);
        var items = _throttle.Status().Items;
        Assert.Equal(new[] { 8 * T.M, 0L }, items.Select(i => i.RateBps));
        Assert.Equal(T.T0.AddSeconds(5), items[1].Since);

        // Averaged over the seconds it has been open, not over five.
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4 * T.M, _throttle.Status().Items[1].RateBps);
    }

    [Theory]
    [InlineData(0L, 1000L, 0, 0d)]
    [InlineData(0L, 1000L, 250, 0.25)]
    [InlineData(600L, 1000L, 30, 0.63)] // Resumed: does not start at 0.
    [InlineData(0L, 1000L, 1500, 1d)]
    [InlineData(600L, null, 30, null)]
    [InlineData(0L, 0L, 0, null)]
    public void Progress_counts_from_the_offset_of_the_download(long offset, long? total, int sent, double? expected)
    {
        using var download = _throttle.Open(new DownloadInfo(Guid.NewGuid(), Offset: offset, TotalBytes: total));
        _throttle.Record(download, sent);

        Assert.Equal(expected, Assert.Single(_throttle.Status().Items).Progress);
    }

    [Fact]
    public void A_failing_budget_still_reports_the_downloads()
    {
        using var download = _throttle.Open(Guid.NewGuid());
        _broken = true;

        var status = _throttle.Status();

        Assert.True(status.Failing);
        Assert.Equal((null, null), (status.BudgetBps, status.TargetBps));
        Assert.Equal(new DownloadSettings(4 * T.M, 16 * T.M), status.Settings);
        Assert.Null(Assert.Single(status.Items).BudgetBps);
        Assert.Equal(1, _log.Count(LogLevel.Warning));
    }

    [Fact]
    public void Only_the_failed_download_is_reported_without_a_budget()
    {
        using var failed = _throttle.Open(Guid.NewGuid());
        using var other = _throttle.Open(Guid.NewGuid());
        _throttle.BeginFailure(failed);

        var status = _throttle.Status();

        Assert.True(status.Failing);
        Assert.NotNull(status.BudgetBps);
        Assert.Equal(new long?[] { null, 8 * T.M }, status.Items.Select(i => i.BudgetBps));
    }

    [Fact]
    public async Task A_failed_download_shows_its_budget_again_after_the_next_granted_piece()
    {
        using var download = _throttle.Open(Guid.NewGuid());
        _throttle.BeginFailure(download);
        Assert.Null(Assert.Single(_throttle.Status().Items).BudgetBps);

        await Wait(download).WaitAsync(Limit);

        Assert.Equal(16 * T.M, Assert.Single(_throttle.Status().Items).BudgetBps);
    }

    [Fact]
    public void A_working_calculation_ends_the_failure_while_downloads_are_idle()
    {
        using var download = _throttle.Open(Guid.NewGuid());
        _broken = true;
        Assert.True(_throttle.Status().Failing);

        _broken = false;
        var status = _throttle.Status();

        Assert.False(status.Failing);
        Assert.NotNull(Assert.Single(status.Items).BudgetBps);
    }

    private sealed class ThrowingLogger : ILogger<DownloadThrottle>
    {
        public Action? OnLog { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            OnLog?.Invoke();
            throw new InvalidOperationException("broken log");
        }
    }
}
