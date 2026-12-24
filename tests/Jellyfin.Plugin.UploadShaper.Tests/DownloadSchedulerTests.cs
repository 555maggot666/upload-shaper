using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class DownloadSchedulerTests
{
    private const int Chunk = 16 * 1024;
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private sealed class Client
    {
        public required DownloadFlow Flow { get; init; }

        /// <summary>Time the client needs after a grant until it asks again.</summary>
        public TimeSpan Delay { get; set; }

        /// <summary>Next request; null = waiting in the scheduler.</summary>
        public TimeSpan? ReadyAt { get; set; }

        public long Bytes { get; set; }
    }

    /// <summary>Drives the scheduler with fake time, without any waiting.</summary>
    private sealed class Sim
    {
        private readonly List<Client> _clients = new();

        public DownloadScheduler Scheduler { get; } = new();

        public long Budget { get; set; }

        public TimeSpan Now { get; private set; } = TimeSpan.FromSeconds(1000);

        public Sim(long budgetMbps) => Budget = budgetMbps * T.M;

        public Client Open(Guid user, double delayMs = 0)
        {
            var client = new Client { Flow = Scheduler.Open(user), Delay = TimeSpan.FromMilliseconds(delayMs), ReadyAt = Now };
            _clients.Add(client);
            return client;
        }

        public void Close(Client client)
        {
            Scheduler.Close(client.Flow);
            _clients.Remove(client);
        }

        /// <summary>Runs for the given time and returns the Mbps of each listed client in it.</summary>
        public double[] Run(double seconds, params Client[] measured)
        {
            var before = measured.Select(c => c.Bytes).ToArray();
            var end = Now + TimeSpan.FromSeconds(seconds);
            while (Now < end)
            {
                foreach (var client in _clients.Where(c => c.ReadyAt <= Now))
                {
                    Request(client);
                }

                while (Scheduler.TryGrant(Now, Budget) is { } flow)
                {
                    var client = _clients.Single(c => c.Flow == flow);
                    client.Bytes += Chunk;
                    if (client.Delay == TimeSpan.Zero)
                    {
                        Request(client);
                    }
                    else
                    {
                        client.ReadyAt = Now + client.Delay;
                    }
                }

                var next = _clients.Select(c => c.ReadyAt).Append(Scheduler.NextGrantAt).Append(end).Min()!.Value;
                Now = next > Now ? next : Now;
            }

            return measured.Select((c, i) => (c.Bytes - before[i]) * 8 / seconds / T.M).ToArray();
        }

        private void Request(Client client)
        {
            Scheduler.Request(client.Flow, Chunk);
            client.ReadyAt = null;
        }
    }

    private static void Near(double expected, double actual, double tolerance = 0.2) =>
        Assert.InRange(actual, expected - tolerance, expected + tolerance);

    [Fact]
    public void Two_users_with_one_download_each_get_half()
    {
        var sim = new Sim(4);
        var a = sim.Open(A);
        var b = sim.Open(B);

        var rates = sim.Run(10, a, b);

        Near(2, rates[0]);
        Near(2, rates[1]);
    }

    [Fact]
    public void Budget_is_split_between_users_first_then_between_their_downloads()
    {
        var sim = new Sim(20);
        var a = new[] { sim.Open(A), sim.Open(A), sim.Open(A) };
        var b = sim.Open(B);

        var rates = sim.Run(10, a[0], a[1], a[2], b);

        Near(10, rates[0] + rates[1] + rates[2]);
        Near(10, rates[3]);
        Assert.All(rates.Take(3), r => Near(10 / 3d, r));
    }

    [Fact]
    public void Remaining_user_gets_everything_at_once_when_the_other_leaves()
    {
        var sim = new Sim(20);
        var a = sim.Open(A);
        var b = sim.Open(B);
        sim.Run(10, a);

        sim.Close(b);

        Near(20, sim.Run(1, a)[0], 0.6);
    }

    [Fact]
    public void Slow_client_leaves_the_rest_to_the_other_user()
    {
        var sim = new Sim(20);
        var slow = sim.Open(A, delayMs: Chunk * 8 / 2000d);
        var fast = sim.Open(B);

        var rates = sim.Run(10, slow, fast);

        Near(2, rates[0]);
        Near(18, rates[1]);
    }

    [Fact]
    public void Slow_download_leaves_the_rest_to_the_same_user_first()
    {
        var sim = new Sim(20);
        var slow = sim.Open(A, delayMs: Chunk * 8 / 2000d);
        var fast = sim.Open(A);
        var other = sim.Open(B);

        var rates = sim.Run(10, slow, fast, other);

        Near(2, rates[0]);
        Near(8, rates[1]);
        Near(10, rates[2]);
    }

    [Fact]
    public void Budget_change_applies_during_the_transfer()
    {
        var sim = new Sim(20);
        var a = sim.Open(A);
        var b = sim.Open(B);
        sim.Run(5, a, b);

        sim.Budget = 4 * T.M;
        var low = sim.Run(5, a, b);
        sim.Budget = 20 * T.M;
        var high = sim.Run(5, a, b);

        Near(2, low[0]);
        Near(2, low[1]);
        Near(10, high[0]);
        Near(10, high[1]);
    }

    // 256 KB of credit are about 2.1 Mbit: a newcomer may be at most that far ahead.
    private const double CreditMbit = DownloadScheduler.CreditBytes * 8d / 1_000_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Late_joiner_neither_catches_up_nor_starves_the_running_download(bool sameUser)
    {
        var sim = new Sim(20);
        var running = sim.Open(A);
        sim.Run(120, running);

        var late = sim.Open(sameUser ? A : B);
        var first = sim.Run(1, running, late);
        var after = sim.Run(10, running, late);

        Assert.InRange(first[1], 9.8, 10 + CreditMbit + 0.2);
        Assert.InRange(first[0], 10 - CreditMbit - 0.2, 10.2);
        Near(10, after[0]);
        Near(10, after[1]);
    }

    [Fact]
    public void Returning_after_a_pause_gives_no_more_than_the_credit()
    {
        var sim = new Sim(20);
        var a = sim.Open(A);
        var b = sim.Open(B);
        sim.Run(5, a);
        b.Delay = TimeSpan.FromSeconds(30);
        sim.Run(30, a);
        b.Delay = TimeSpan.Zero;
        sim.Run(0.1, b);

        var rates = sim.Run(1, a, b);

        Assert.InRange(rates[1], 9.8, 10 + CreditMbit + 0.2);
    }

    [Fact]
    public void Reconnecting_earns_no_new_credit()
    {
        var sim = new Sim(20);
        var a = sim.Open(A);
        var b = sim.Open(B);
        var bytes = 0L;
        for (var i = 0; i < 20; i++)
        {
            sim.Run(0.5, a);
            bytes += b.Bytes;
            sim.Close(b);
            b = sim.Open(B);
        }

        Near(10, (bytes + b.Bytes) * 8 / 10d / T.M, 0.3);
    }

    [Fact]
    public void Cancelled_request_is_not_granted_and_can_be_made_again()
    {
        var scheduler = new DownloadScheduler();
        var a = scheduler.Open(A);
        var b = scheduler.Open(B);
        var now = TimeSpan.FromSeconds(1);
        scheduler.Request(a, Chunk);
        scheduler.Request(b, Chunk);

        scheduler.Cancel(a);

        Assert.Same(b, scheduler.TryGrant(now, 20 * T.M));
        Assert.Null(scheduler.NextGrantAt);
        scheduler.Request(a, Chunk);
        Assert.Same(a, scheduler.TryGrant(now, 20 * T.M));
    }

    [Fact]
    public void Closing_a_waiting_download_removes_it()
    {
        var scheduler = new DownloadScheduler();
        var a = scheduler.Open(A);
        scheduler.Request(a, Chunk);

        scheduler.Close(a);
        scheduler.Close(a);

        Assert.Null(scheduler.NextGrantAt);
        Assert.Null(scheduler.TryGrant(TimeSpan.FromSeconds(1), T.M));
        Assert.Throws<InvalidOperationException>(() => scheduler.Request(a, Chunk));
    }

    [Fact]
    public void A_download_waits_for_only_one_request_at_a_time()
    {
        var scheduler = new DownloadScheduler();
        var a = scheduler.Open(A);
        scheduler.Request(a, Chunk);

        Assert.Throws<InvalidOperationException>(() => scheduler.Request(a, Chunk));
    }

    [Fact]
    public void Idle_time_allows_only_a_short_burst()
    {
        var scheduler = new DownloadScheduler();
        var a = scheduler.Open(A);
        var now = TimeSpan.FromSeconds(100);
        var granted = 0;
        scheduler.Request(a, Chunk);
        while (scheduler.TryGrant(now, 4 * T.M) is not null)
        {
            granted++;
            scheduler.Request(a, Chunk);
        }

        // 50 ms at 4 Mbps are 25_000 bytes.
        Assert.Equal(2, granted);
        Assert.True(scheduler.NextGrantAt > now);
    }
}
