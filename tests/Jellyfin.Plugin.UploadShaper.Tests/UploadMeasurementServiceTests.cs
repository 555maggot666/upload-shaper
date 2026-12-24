using System.Net;
using System.Text;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class UploadMeasurementServiceTests
{
    private const string Url = "http://user:secret@meter.test/upload?token=secret";

    private readonly UploadMeter _meter = new();
    private readonly FakeHandler _handler = new();
    private readonly ListLogger<UploadMeasurementService> _logger = new();
    private readonly FakeFactory _factory;
    private readonly UploadMeasurementService _service;
    private DateTimeOffset _now = T.T0;

    public UploadMeasurementServiceTests()
    {
        _meter.Configure(Url, TimeSpan.FromSeconds(60));
        _factory = new FakeFactory(_handler);
        _service = new UploadMeasurementService(_meter, _factory, _logger, () => _now);
        Answer(Json(19.7, 0));
    }

    private static string Json(double mbits, int second) =>
        FormattableString.Invariant($$"""{"upload_mbits":{{mbits}},"last_update":{{T.T0.ToUnixTimeSeconds() + second}},"other":"x"}""");

    private void Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        _handler.Respond = _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) });

    private void Throw(Exception exception) => _handler.Respond = _ => Task.FromException<HttpResponseMessage>(exception);

    private async Task<UploadReading> Poll()
    {
        await _service.PollOnceAsync(CancellationToken.None);
        return _meter.Read(_now);
    }

    [Fact]
    public async Task Valid_answer_is_recorded_with_the_source_timestamp()
    {
        Assert.Equal(new UploadReading(MeasurementState.Valid, new(19_700_000, T.T0.AddSeconds(-10), T.T0), 19_700_000, T.T0), await Poll());
        Assert.Equal(TimeSpan.FromSeconds(5), _factory.Last!.Timeout);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task Byte_order_mark_is_accepted()
    {
        _handler.Respond = _ => Task.FromResult(new HttpResponseMessage
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Json(7, 0))).ToArray())
        });

        Assert.Equal(7 * T.M, (await Poll()).AverageBps);
    }

    [Fact]
    public async Task Without_url_no_request_is_sent()
    {
        _meter.Configure(null, TimeSpan.FromSeconds(60));

        Assert.Equal(MeasurementState.NotConfigured, (await Poll()).State);
        Assert.Equal(0, _handler.Requests);
    }

    [Fact]
    public async Task Single_http_error_stays_valid_and_a_lasting_one_becomes_unreachable()
    {
        await Poll();
        Answer("boom", HttpStatusCode.InternalServerError);

        _now = T.T0.AddSeconds(10);
        Assert.Equal(MeasurementState.Valid, (await Poll()).State);

        _now = T.T0.AddSeconds(61);
        Assert.Equal(MeasurementState.Unreachable, (await Poll()).State);
    }

    [Fact]
    public async Task Timeout_counts_as_unreachable_and_does_not_throw()
    {
        Throw(new TaskCanceledException());

        Assert.Equal(MeasurementState.Unreachable, (await Poll()).State);
        Assert.Equal(1, _logger.Count(LogLevel.Warning));
    }

    [Theory]
    [InlineData("connection refused " + Url)]
    [InlineData("boom")]
    public async Task Unexpected_errors_are_caught_and_logged_without_the_url(string message)
    {
        Throw(new InvalidOperationException(message));

        Assert.Equal(MeasurementState.Unreachable, (await Poll()).State);
        var entry = Assert.Single(_logger.Entries);
        Assert.DoesNotContain("meter.test", entry.Message);
        Assert.DoesNotContain("secret", entry.Message);
    }

    [Fact]
    public async Task Too_large_answer_is_not_used()
    {
        Answer(Json(1, 0) + new string(' ', 70_000));

        Assert.Equal(MeasurementState.Unreachable, (await Poll()).State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"last_update":1767268800}""")]
    [InlineData("""{"upload_mbits":5}""")]
    [InlineData("""{"upload_mbits":"5","last_update":1767268800}""")]
    [InlineData("""{"upload_mbits":5,"last_update":"1767268800"}""")]
    [InlineData("""{"upload_mbits":-1,"last_update":1767268800}""")]
    [InlineData("""{"upload_mbits":1e999,"last_update":1767268800}""")]
    [InlineData("""{"upload_mbits":1000001,"last_update":1767268800}""")]
    [InlineData("""{"upload_mbits":5,"last_update":-1}""")]
    [InlineData("""{"upload_mbits":5,"last_update":1e300}""")]
    [InlineData("""{"upload_mbits":5,"last_update":1767268861}""")] // 61 s in the future
    public async Task Unusable_answer_is_an_invalid_response(string body)
    {
        await Poll();
        Answer(body);

        var reading = await Poll();

        Assert.Equal(MeasurementState.InvalidResponse, reading.State);
        Assert.Null(reading.AverageBps);
    }

    [Fact]
    public async Task Small_clock_skew_into_the_future_is_accepted()
    {
        Answer(Json(5, 60));

        Assert.Equal(MeasurementState.Valid, (await Poll()).State);
    }

    [Fact]
    public async Task Recovers_even_if_the_timestamp_did_not_change()
    {
        await Poll();
        Answer("not json");
        await Poll();
        Answer(Json(19.7, 0));

        Assert.Equal(MeasurementState.Valid, (await Poll()).State);
    }

    [Fact]
    public async Task Repeated_errors_are_throttled_and_recovery_is_logged_once()
    {
        Answer("boom", HttpStatusCode.InternalServerError);
        for (var i = 0; i < 5; i++)
        {
            _now = T.T0.AddSeconds(10 * i);
            await Poll();
        }

        Assert.Equal(1, _logger.Count(LogLevel.Warning));

        _now = T.T0.AddSeconds(61);
        await Poll();
        Assert.Equal(2, _logger.Count(LogLevel.Warning));

        Answer(Json(5, 61));
        await Poll();
        await Poll();

        Assert.Equal(1, _logger.Count(LogLevel.Information));
        Assert.All(_logger.Entries, e => Assert.DoesNotContain("meter.test", e.Message));
    }

    [Theory]
    [InlineData("not json", "invalid JSON")]
    [InlineData("""{"upload_mbits":5}""", "missing field")]
    [InlineData("""{"upload_mbits":-1,"last_update":1767268800}""", "value out of range")]
    [InlineData("""{"upload_mbits":1e999,"last_update":1767268800}""", "value out of range")]
    [InlineData("""{"upload_mbits":5,"last_update":1e300}""", "timestamp out of range")]
    public async Task Invalid_response_is_logged_with_a_fixed_reason(string body, string reason)
    {
        Answer(body);

        await Poll();

        Assert.Equal($"Upload Shaper: Upload measurement failed ({reason}).", Assert.Single(_logger.Entries).Message);
    }

    [Fact]
    public async Task A_new_reason_is_logged_despite_the_throttle()
    {
        Answer("not json");
        await Poll();
        Answer("{}");
        await Poll();
        await Poll();

        Assert.Equal(2, _logger.Count(LogLevel.Warning));
    }

    [Fact]
    public async Task Stale_value_is_warned_throttled_and_is_no_recovery()
    {
        Answer("boom", HttpStatusCode.InternalServerError);
        await Poll();
        Answer(Json(5, -120));

        Assert.Equal(MeasurementState.Stale, (await Poll()).State);
        await Poll();

        Assert.Equal(2, _logger.Count(LogLevel.Warning));
        Assert.Contains("stale", _logger.Entries[^1].Message);
        Assert.Equal(0, _logger.Count(LogLevel.Information));

        Answer(Json(5, 0));
        await Poll();

        Assert.Equal(1, _logger.Count(LogLevel.Information));
    }

    [Fact]
    public async Task Server_stop_is_passed_on()
    {
        using var stop = new CancellationTokenSource();
        _handler.Respond = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        };

        var poll = _service.PollOnceAsync(stop.Token);
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        Assert.Equal(MeasurementState.Waiting, _meter.Read(_now).State);
    }

    [Fact]
    public async Task Started_service_polls_immediately_and_stops_while_a_request_hangs()
    {
        var requested = new TaskCompletionSource();
        _handler.Respond = async token =>
        {
            requested.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        };

        await _service.StartAsync(CancellationToken.None);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(_service.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Registered_http_client_does_not_log_the_url()
    {
        var logs = new ListLogger<object>();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(new ListProvider(logs)));
        new PluginServiceRegistrator().RegisterServices(services, null!);
        services.AddHttpClient(UploadMeasurementService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _handler);
        await using var provider = services.BuildServiceProvider();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(UploadMeasurementService.HttpClientName);
        await client.GetByteArrayAsync(Url);

        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("meter.test"));
        // The optional clock parameter must not break dependency injection.
        Assert.NotNull(provider.GetRequiredService<ReservationService>());
        Assert.Contains(services, d => d.ServiceType == typeof(UploadMeter) && d.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(UploadMeasurementService));
    }

    private ReservationService Reservations(string url)
    {
        var reservations = new ReservationService(NullLogger<ReservationService>.Instance, _meter, new DownloadMeter(), () => _now);
        reservations.ApplyConfiguration(new PluginConfiguration { MeasurementUrl = url });
        return reservations;
    }

    [Fact]
    public async Task Applied_configuration_makes_the_measured_upload_count_for_allocations()
    {
        _meter.Configure(null, TimeSpan.FromSeconds(60));
        var reservations = Reservations(Url);

        await _service.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, _handler.Requests);
        Assert.Equal(6 * T.M, reservations.Acquire(T.Req(1, sourceMbps: 12))!.LimitBps);
    }

    [Fact]
    public async Task Allocation_does_not_wait_for_a_hanging_measurement_request()
    {
        var reservations = Reservations(Url);
        using var stop = new CancellationTokenSource();
        _handler.Respond = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        };
        var poll = _service.PollOnceAsync(stop.Token);

        var result = reservations.Acquire(T.Req(1));

        Assert.Equal(AcquireOutcome.Granted, result!.Outcome);
        Assert.False(poll.IsCompleted);
        Assert.Equal(1, _handler.Requests);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = null!;

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Respond(cancellationToken);
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient? Last { get; private set; }

        public HttpClient CreateClient(string name) => Last = new HttpClient(handler, disposeHandler: false);
    }

    private sealed class ListProvider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }
}
