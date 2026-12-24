using System.Text.Json;
using Jellyfin.Plugin.UploadShaper.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>
/// Polls the measurement URL every 10 seconds and feeds the <see cref="UploadMeter"/>.
/// The URL and the response body are never logged because the URL may contain credentials.
/// </summary>
public sealed class UploadMeasurementService : BackgroundService
{
    public const string HttpClientName = "UploadShaper.UploadMeasurement";

    private const long MaxResponseBytes = 64 * 1024;
    private const double MaxUploadMbits = 1_000_000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromSeconds(60);

    private readonly UploadMeter _meter;
    private readonly IHttpClientFactory _httpClients;
    private readonly ILogger<UploadMeasurementService> _logger;
    private readonly Func<DateTimeOffset> _clock;
    private readonly LogThrottle _throttle;
    private bool _warned;

    public UploadMeasurementService(
        UploadMeter meter,
        IHttpClientFactory httpClients,
        ILogger<UploadMeasurementService> logger,
        Func<DateTimeOffset>? clock = null)
    {
        _meter = meter;
        _httpClients = httpClients;
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _throttle = new LogThrottle(_clock);
    }

    /// <summary>Requests the measurement once. Only throws when the server is stopping.</summary>
    public async Task PollOnceAsync(CancellationToken stoppingToken)
    {
        if (_meter.Url is not { } url)
        {
            return;
        }

        try
        {
            using var client = _httpClients.CreateClient(HttpClientName);
            client.Timeout = RequestTimeout;
            client.MaxResponseContentBufferSize = MaxResponseBytes;
            var body = await client.GetByteArrayAsync(url, stoppingToken).ConfigureAwait(false);

            var now = _clock();
            if (Parse(body, now, out var uploadBps, out var at) is { } problem)
            {
                Fail(url, MeasurementState.InvalidResponse, problem);
                return;
            }

            _meter.Record(url, uploadBps, at, now);
            var state = _meter.Read(now).State;
            if (state == MeasurementState.Stale)
            {
                Warn("value is stale");
            }
            else if (state == MeasurementState.Valid && _warned)
            {
                _warned = false;
                _logger.LogInformation("Upload Shaper: Upload measurement recovered.");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            Fail(url, MeasurementState.Unreachable, "timeout");
        }
        catch (HttpRequestException ex)
        {
            Fail(url, MeasurementState.Unreachable, ex.StatusCode is { } status ? $"HTTP {(int)status}" : ex.HttpRequestError.ToString());
        }
        catch (Exception ex)
        {
            // The exception message can contain the URL, so only the type is logged.
            Fail(url, MeasurementState.Unreachable, ex.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(UploadMeter.PollInterval);
            do
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // The service is stopping.
        }
    }

    /// <returns>Null on success, else a fixed reason without any part of the body (it is logged).</returns>
    private static string? Parse(byte[] body, DateTimeOffset now, out long uploadBps, out DateTimeOffset at)
    {
        uploadBps = 0;
        at = default;
        try
        {
            // The stream overload also accepts a UTF-8 byte order mark.
            using var document = JsonDocument.Parse(new MemoryStream(body));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetNumber(root, "upload_mbits", out var mbits)
                || !TryGetNumber(root, "last_update", out var unixSeconds))
            {
                return "missing field";
            }

            if (mbits is not (>= 0 and <= MaxUploadMbits))
            {
                return "value out of range";
            }

            // Range check before the conversion, which would throw for absurd values.
            if (unixSeconds < 0 || unixSeconds > (now + MaxClockSkew - DateTimeOffset.UnixEpoch).TotalSeconds)
            {
                return "timestamp out of range";
            }

            uploadBps = (long)Math.Round(mbits * 1_000_000);
            at = DateTimeOffset.UnixEpoch.AddSeconds(unixSeconds);
            return null;
        }
        catch (JsonException)
        {
            return "invalid JSON";
        }
    }

    private static bool TryGetNumber(JsonElement root, string name, out double value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out value);
    }

    private void Fail(string url, MeasurementState failure, string kind)
    {
        _meter.RecordFailure(url, failure);
        Warn(kind);
    }

    private void Warn(string kind)
    {
        if (_throttle.ShouldLog(kind))
        {
            _warned = true;
            _logger.LogWarning("Upload Shaper: Upload measurement failed ({Kind}).", kind);
        }
    }
}
