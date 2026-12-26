using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>Timing tests: they run alone, after all others.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DownloadIntegrationCollection
{
    public const string Name = "Download integration";
}

[Collection(DownloadIntegrationCollection.Name)]
public class DownloadIntegrationTests(TestFiles files, ITestOutputHelper output) : IClassFixture<TestFiles>
{
    private const double Tolerance = 0.15;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);

    private Task<DownloadServer> Start(Action<Configuration.PluginConfiguration>? configure = null) =>
        DownloadServer.StartAsync(files, configure);

    private static Task<Transfer> Download(DownloadServer server, Guid file, int user = 1, bool paused = false) =>
        server.StartTransferAsync(DownloadServer.Request(DownloadServer.Download(file), user.ToString()), paused);

    private async Task<double[]> Rates(TimeSpan window, params Transfer[] transfers)
    {
        var before = transfers.Select(t => t.Received).ToArray();
        var watch = Stopwatch.StartNew();
        await Task.Delay(window);
        var rates = transfers.Select((t, i) => (t.Received - before[i]) * 8 / watch.Elapsed.TotalSeconds / 1_000_000).ToArray();
        output.WriteLine("Mbps: " + string.Join(" / ", rates.Select(r => r.ToString("0.00"))));
        return rates;
    }

    private static void AssertRate(double expectedMbps, double actualMbps) =>
        Assert.InRange(actualMbps, expectedMbps * (1 - Tolerance), expectedMbps * (1 + Tolerance));

    private static async Task WaitForActive(DownloadServer server, int count)
    {
        var watch = Stopwatch.StartNew();
        while (server.ActiveDownloads != count && watch.Elapsed < TimeSpan.FromSeconds(1))
        {
            await Task.Delay(10);
        }

        Assert.Equal(count, server.ActiveDownloads);
    }

    private static void AssertSameBytes(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(SHA256.HashData(expected), SHA256.HashData(actual));
    }

    [Fact]
    public async Task A_stream_lowers_the_budget_of_a_running_download_and_its_end_raises_it_gradually()
    {
        await using var server = await Start();
        using var download = await Download(server, files.Huge);
        await Task.Delay(Settle);
        AssertRate(16, (await Rates(Window, download))[0]);
        Assert.Equal(1, server.ActiveDownloads);

        var session = T.Sess(1);
        server.Reservations.Acquire(T.Req(1));
        server.Reservations.Confirm(session, null);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        AssertRate(10, (await Rates(Window, download))[0]);

        server.Reservations.BeginRelease(session, null);
        // Rising by 1.2 Mbps per second, noticed within a second.
        Assert.InRange((await Rates(TimeSpan.FromSeconds(1.5), download))[0], 8.5, 12.5);
        await Task.Delay(TimeSpan.FromSeconds(5));
        AssertRate(16, (await Rates(Window, download))[0]);
        Assert.InRange(download.LongestGap, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task The_bandwidth_saver_slows_a_running_download_and_releases_it_at_once_but_not_local_ones()
    {
        await using var server = await Start();
        using var download = await Download(server, files.Huge);
        await Task.Delay(Settle);
        AssertRate(16, (await Rates(Window, download))[0]);

        server.Apply(c => c.BandwidthSaver = true);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        AssertRate(3, (await Rates(Window, download))[0]);

        // 16 MB would take 45 s within the pool.
        using var local = await server.StartTransferAsync(DownloadServer.Request(DownloadServer.Download(files.Large), "2", ip: null));
        AssertSameBytes(files.Data(files.Large), await local.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        server.Apply();
        await Task.Delay(Settle);
        AssertRate(16, (await Rates(TimeSpan.FromSeconds(1), download))[0]);
    }

    [Fact]
    public async Task The_budget_is_shared_equally_between_users_then_between_their_downloads()
    {
        await using var server = await Start();
        using var first = await Download(server, files.Large, user: 1);
        using var second = await Download(server, files.Large, user: 2);
        await Task.Delay(Settle);

        var two = await Rates(Window, first, second);
        AssertRate(8, two[0]);
        AssertRate(8, two[1]);

        using var third = await Download(server, files.Large, user: 1);
        using var fourth = await Download(server, files.Large, user: 1);
        await Task.Delay(Settle);

        var four = await Rates(Window, first, second, third, fourth);
        AssertRate(8, four[1]);
        AssertRate(8d / 3, four[0]);
        AssertRate(8d / 3, four[2]);
        AssertRate(8d / 3, four[3]);
    }

    [Fact]
    public async Task Full_range_and_resumed_downloads_are_byte_exact()
    {
        await using var server = await Start();
        var path = DownloadServer.Download(files.Medium);
        var data = files.Data(files.Medium);

        var watch = Stopwatch.StartNew();
        using var full = await Download(server, files.Medium);
        AssertSameBytes(data, await full.CompleteAsync());
        // 3 MB at 16 Mbps take 1.57 s.
        output.WriteLine($"full: {data.Length * 8 / watch.Elapsed.TotalSeconds / 1_000_000:0.00} Mbps");
        AssertRate(16, data.Length * 8 / watch.Elapsed.TotalSeconds / 1_000_000);

        using var range = await server.StartTransferAsync(DownloadServer.Request(path, range: "bytes=1000001-2000000"));
        Assert.Equal(HttpStatusCode.PartialContent, range.Response.StatusCode);
        AssertSameBytes(data[1000001..2000001], await range.CompleteAsync());

        using var interrupted = await Download(server, files.Medium);
        await Task.Delay(Settle);
        var head = await interrupted.AbortAsync();
        Assert.InRange(head.Length, 1, data.Length - 1);
        using var resumed = await server.StartTransferAsync(DownloadServer.Request(path, range: $"bytes={head.Length}-"));
        Assert.Equal(HttpStatusCode.PartialContent, resumed.Response.StatusCode);
        AssertSameBytes(data, head.Concat(await resumed.CompleteAsync()).ToArray());
        await WaitForActive(server, 0);
    }

    [Fact]
    public async Task A_compressed_download_is_limited_and_intact()
    {
        await using var server = await Start();
        var request = DownloadServer.Request(DownloadServer.Download(files.Text));
        request.Headers.Add("Accept-Encoding", "gzip");

        var watch = Stopwatch.StartNew();
        using var download = await server.StartTransferAsync(request);
        Assert.Equal("gzip", Assert.Single(download.Response.Content.Headers.ContentEncoding));
        var compressed = await download.CompleteAsync();

        AssertRate(16, compressed.Length * 8 / watch.Elapsed.TotalSeconds / 1_000_000);
        var plain = new MemoryStream();
        await new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress).CopyToAsync(plain);
        AssertSameBytes(files.Data(files.Text), plain.ToArray());
    }

    [Theory]
    [InlineData("GET", "1", null, false, 200)]
    [InlineData("GET", "1", "bytes=100-199", false, 206)]
    [InlineData("GET", "1", "bytes=-100", false, 206)]
    [InlineData("GET", "1", "bytes=999999999-", false, 416)]
    [InlineData("GET", "1", null, true, 404)]
    [InlineData("GET", null, null, false, 401)]
    [InlineData("GET", "forbidden", null, false, 403)]
    [InlineData("HEAD", "1", null, false, 405)]
    public async Task Status_and_headers_are_the_same_as_without_the_plugin(string method, string? user, string? range, bool unknown, int status)
    {
        await using var with = await Start();
        await using var without = await DownloadServer.StartAsync(files, plugin: false);
        var path = DownloadServer.Download(unknown ? Guid.Empty : files.Small);

        async Task<(string Head, long Length)> Send(DownloadServer server)
        {
            var request = DownloadServer.Request(path, user, range: range, method: new HttpMethod(method));
            using var response = await server.Client.SendAsync(request);
            Assert.Equal(status, (int)response.StatusCode);
            var headers = response.Headers.Concat(response.Content.Headers)
                .Where(h => h.Key is not ("Date" or "Server"))
                .Select(h => $"{h.Key}: {string.Join(",", h.Value)}")
                .Order();
            var body = await response.Content.ReadAsByteArrayAsync();
            return (string.Join("\n", headers), body.Length);
        }

        var expected = await Send(without);
        var actual = await Send(with);

        // Error bodies carry a trace id, so only the length is compared.
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task An_aborted_download_frees_its_share_at_once()
    {
        await using var server = await Start();
        using var first = await Download(server, files.Large, user: 1);
        using var second = await Download(server, files.Large, user: 2);
        await Task.Delay(Settle);
        Assert.Equal(2, server.ActiveDownloads);

        await first.AbortAsync();
        await WaitForActive(server, 1);
        await Task.Delay(Settle);
        AssertRate(16, (await Rates(Window, second))[0]);

        await second.AbortAsync();
        await WaitForActive(server, 0);
    }

    [Fact]
    public async Task A_download_waiting_for_its_turn_can_be_aborted()
    {
        // One piece every 2.6 s.
        await using var server = await Start(c => c.DownloadMinMbps = c.DownloadMaxMbps = 0.05);
        using var download = await Download(server, files.Medium);
        await Task.Delay(Settle);
        Assert.Equal(1, server.ActiveDownloads);

        await download.AbortAsync();

        await WaitForActive(server, 0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Lan_downloads_are_unlimited_and_uncounted_in_every_mode(bool limit, bool listed)
    {
        await using var server = await Start(c =>
        {
            c.LimitDownloads = limit;
            c.UnlimitedDownloadUserIds = listed ? new[] { DownloadServer.UserId(1).ToString("N") } : Array.Empty<string>();
        });
        var request = DownloadServer.Request(DownloadServer.Download(files.Large), ip: null);
        using var transfer = await server.StartTransferAsync(request, paused: true);
        await Task.Delay(300);
        Assert.Equal(0, server.ActiveDownloads);

        // Limited, 16 MB would take 8 s.
        var watch = Stopwatch.StartNew();
        transfer.Resume();
        AssertSameBytes(files.Data(files.Large), await transfer.CompleteAsync());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task An_unlimited_user_leaves_the_whole_budget_to_the_others()
    {
        // So much capacity that the unlimited traffic, at loopback speed, does not lower the budget.
        await using var server = await Start(c =>
        {
            c.UploadCapacityMbps = 100_000;
            c.UnlimitedDownloadUserIds = new[] { DownloadServer.UserId(1).ToString("N") };
        });
        using var normal = await Download(server, files.Large, user: 2);
        await Task.Delay(Settle);

        var rates = Rates(Window, normal);
        var completed = 0;
        while (!rates.IsCompleted)
        {
            using var unlimited = await Download(server, files.Large, user: 1);
            await unlimited.CompleteAsync();
            completed++;
        }

        AssertRate(16, (await rates)[0]);
        // Limited, not even one would be done within the window.
        Assert.InRange(completed, 2, int.MaxValue);
    }

    [Fact]
    public async Task A_change_of_the_unlimited_users_reaches_a_running_download_both_ways()
    {
        var listed = new[] { DownloadServer.UserId(1).ToString("N") };
        // Room for what was just sent unlimited, which counts as other upload for a few seconds.
        Action<Configuration.PluginConfiguration> limited = c => (c.UploadCapacityMbps, c.DownloadMaxMbps) = (1000, 8);
        Action<Configuration.PluginConfiguration> unlimited = limited + (c => c.UnlimitedDownloadUserIds = listed);
        await using var server = await Start(unlimited);
        using var download = await Download(server, files.Huge, paused: true);
        await Task.Delay(300);
        Assert.Equal(1, server.ActiveDownloads);

        server.Apply(limited);
        download.Resume();
        // What was buffered meanwhile arrives at once.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        AssertRate(8, (await Rates(Window, download))[0]);

        var watch = Stopwatch.StartNew();
        server.Apply(unlimited);
        AssertSameBytes(files.Data(files.Huge), await download.CompleteAsync());
        // Most of the 48 MB are left, they would take over 30 s limited.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("Videos/{0}/stream?static=true", "203.0.113.5")]
    [InlineData("Videos/{0}/Download", "203.0.113.5")]
    public async Task Lan_downloads_and_other_endpoints_are_neither_limited_nor_counted(string path, string? ip)
    {
        await using var server = await Start();
        var request = DownloadServer.Request(string.Format(path, files.Large), ip: ip);
        using var transfer = await server.StartTransferAsync(request, paused: true);
        await Task.Delay(300);
        Assert.Equal(0, server.ActiveDownloads);

        // Limited, 16 MB would take 8 s.
        var watch = Stopwatch.StartNew();
        transfer.Resume();
        AssertSameBytes(files.Data(files.Large), await transfer.CompleteAsync());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Switching_the_limit_off_and_on_takes_effect_on_a_running_download()
    {
        // Room for what was just sent unlimited, which counts as other upload for a few seconds.
        Action<Configuration.PluginConfiguration> limit = c => (c.UploadCapacityMbps, c.DownloadMaxMbps) = (1000, 8);
        await using var server = await Start(limit);
        using var limited = await Download(server, files.Large);
        await Task.Delay(Settle);
        AssertRate(8, (await Rates(Window, limited))[0]);

        var watch = Stopwatch.StartNew();
        server.Apply(c => c.LimitDownloads = false);
        AssertSameBytes(files.Data(files.Large), await limited.CompleteAsync());
        // The remaining 14 MB would take 14 s limited.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        await WaitForActive(server, 0);

        // Not limited, but counted, so that switching on reaches it.
        using var open = await Download(server, files.Huge, paused: true);
        await Task.Delay(300);
        Assert.Equal(1, server.ActiveDownloads);
        server.Apply(limit);
        open.Resume();
        // What was buffered meanwhile arrives at once.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        AssertRate(8, (await Rates(Window, open))[0]);
    }

    [Fact]
    public async Task The_status_knows_item_device_and_progress_also_of_a_resumed_download()
    {
        await using var server = await Start();
        var total = files.Data(files.Large).Length;
        var path = DownloadServer.Download(files.Large);
        using var full = await Download(server, files.Large, user: 1, paused: true);
        using var resumed = await server.StartTransferAsync(
            DownloadServer.Request(path, "2", range: $"bytes={total / 4 * 3}-"), paused: true);
        await WaitForActive(server, 2);

        var items = server.Status.Items;

        Assert.Equal(
            new DownloadInfo(DownloadServer.UserId(1), files.Large, "Phone", "Web", 0, total),
            items[0].Info);
        Assert.Equal(
            new DownloadInfo(DownloadServer.UserId(2), files.Large, "Phone", "Web", total / 4 * 3, total),
            items[1].Info);
        // Paused clients: only little was written so far.
        Assert.InRange(items[0].Progress!.Value, 0, 0.2);
        Assert.InRange(items[1].Progress!.Value, 0.75, 0.95);
    }

    [Fact]
    public async Task A_compressed_download_has_no_known_progress()
    {
        await using var server = await Start();
        var request = DownloadServer.Request(DownloadServer.Download(files.Text));
        request.Headers.Add("Accept-Encoding", "gzip");
        using var download = await server.StartTransferAsync(request, paused: true);
        await WaitForActive(server, 1);

        var item = Assert.Single(server.Status.Items);

        Assert.Null(item.Info.TotalBytes);
        Assert.Null(item.Progress);
    }

    [Fact]
    public async Task A_failing_title_lookup_does_not_affect_the_download()
    {
        await using var server = await Start();
        var log = new ListLogger<StatusLookup>();
        var lookup = new StatusLookup(DispatchProxy.Create<ILibraryManager, ThrowingProxy>(), null!, null!, null!, log);
        using var download = await Download(server, files.Medium);
        await WaitForActive(server, 1);

        var status = UploadShaperController.BuildStatus(
            server.Reservations, 0, Array.Empty<(Guid, string, int?)>(), lookup.GetItemDetails,
            Array.Empty<PlaybackSession>(), DateTimeOffset.UtcNow, server.Status);

        var item = Assert.Single(status.Downloads!.Items);
        Assert.Equal((files.Medium.ToString("N"), (string?)null), (item.ItemId, item.ItemName));
        Assert.Equal(1, log.Count(LogLevel.Warning));
        AssertSameBytes(files.Data(files.Medium), await download.CompleteAsync());
    }

    public class ThrowingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("broken library");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failure_in_the_throttle_does_not_break_the_download(bool lookupFails)
    {
        await using var server = await Start();
        if (lookupFails)
        {
            server.Lookup.Throw = true;
        }
        else
        {
            server.BreakBudget();
        }

        var watch = Stopwatch.StartNew();
        using var download = await Download(server, files.Large);
        AssertSameBytes(files.Data(files.Large), await download.CompleteAsync());

        // Unlimited instead of 8 s.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        await WaitForActive(server, 0);

        // A failed decision shows in the status as long as that download is open, whatever others do.
        if (lookupFails)
        {
            await WaitForFailing(server, false);
            using var failed = await Download(server, files.Huge, paused: true);
            server.Lookup.Throw = false;
            using var next = await Download(server, files.Small);
            await next.CompleteAsync();
            Assert.True(server.Status.Failing);

            failed.Resume();
            await failed.CompleteAsync();
            await WaitForFailing(server, false);
        }
    }

    // The server ends a request shortly after the client has the last byte.
    private static async Task WaitForFailing(DownloadServer server, bool failing)
    {
        var watch = Stopwatch.StartNew();
        while (server.Status.Failing != failing && watch.Elapsed < TimeSpan.FromSeconds(1))
        {
            await Task.Delay(10);
        }

        Assert.Equal(failing, server.Status.Failing);
    }
}
