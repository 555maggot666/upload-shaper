using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Middleware;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>Files the test controllers serve, removed after the tests.</summary>
public sealed class TestFiles : IDisposable
{
    private const int MB = 1024 * 1024;
    private readonly string _directory = Directory.CreateTempSubdirectory("us-download-").FullName;
    private readonly Dictionary<Guid, (string Path, string ContentType, byte[] Data)> _files = new();

    public TestFiles()
    {
        Small = Add(64 * 1024, "video/x-matroska");
        Medium = Add(3 * MB, "video/x-matroska");
        Large = Add(16 * MB, "video/x-matroska");
        Huge = Add(48 * MB, "video/x-matroska");
        Text = Add(3 * MB, "text/plain");
    }

    public Guid Small { get; }

    public Guid Medium { get; }

    public Guid Large { get; }

    public Guid Huge { get; }

    /// <summary>A type the response compression picks up.</summary>
    public Guid Text { get; }

    public (string Path, string ContentType)? Find(Guid id) => _files.TryGetValue(id, out var file) ? (file.Path, file.ContentType) : null;

    public byte[] Data(Guid id) => _files[id].Data;

    public void Dispose() => Directory.Delete(_directory, true);

    private Guid Add(int size, string contentType)
    {
        var id = Guid.NewGuid();
        var path = System.IO.Path.Combine(_directory, id.ToString("N"));
        var data = RandomNumberGenerator.GetBytes(size);
        File.WriteAllBytes(path, data);
        _files[id] = (path, contentType, data);
        return id;
    }
}

/// <summary>Stands in for Jellyfin's controller of the same name; its download action has the same shape.</summary>
[ApiController]
public class LibraryController(TestFiles files) : ControllerBase
{
    [HttpGet("Items/{itemId}/Download")]
    [Authorize]
    public ActionResult GetDownload([FromRoute] Guid itemId)
    {
        if (User.HasClaim("forbidden", "true"))
        {
            return Forbid();
        }

        return files.Find(itemId) is var (path, type) ? PhysicalFile(path, type, "movie.mkv", true) : NotFound();
    }
}

[ApiController]
public class VideosController(TestFiles files) : ControllerBase
{
    [HttpGet("Videos/{itemId}/stream")]
    [HttpGet("Videos/{itemId}/Download")]
    public ActionResult GetVideoStream([FromRoute] Guid itemId) =>
        files.Find(itemId) is var (path, type) ? PhysicalFile(path, type, true) : NotFound();
}

/// <summary>Signs in whoever names a user in X-Test-User, with the claims Jellyfin sets.</summary>
internal sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers["X-Test-User"].ToString() is not { Length: > 0 } user)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new("Jellyfin-DeviceId", "device"), new("Jellyfin-Device", "Phone"), new("Jellyfin-Client", "Web") };
        if (user == "forbidden")
        {
            claims.Add(new Claim("forbidden", "true"));
        }
        else
        {
            claims.Add(new Claim("Jellyfin-UserId", DownloadServer.UserId(int.Parse(user)).ToString("N")));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
    }
}

/// <summary>Kestrel with the middleware order of Jellyfin's Startup, below the base URL /jf.</summary>
internal sealed class DownloadServer : IAsyncDisposable
{
    private readonly IHost _host;
    private bool _broken;

    private DownloadServer(TestFiles files, bool plugin)
    {
        _host = new HostBuilder()
            .ConfigureWebHostDefaults(web => web
                .UseUrls("http://127.0.0.1:0")
                .ConfigureServices(services =>
                {
                    services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
                    services.AddSingleton(files);
                    services.AddSingleton<UploadMeter>();
                    services.AddSingleton<DownloadMeter>();
                    services.AddSingleton(provider => new ReservationService(
                        provider.GetRequiredService<ILogger<ReservationService>>(),
                        provider.GetRequiredService<UploadMeter>(),
                        provider.GetRequiredService<DownloadMeter>(),
                        () => _broken ? throw new InvalidOperationException("broken budget") : DateTimeOffset.UtcNow));
                    services.AddSingleton<IJellyfinLookup>(Lookup);
                    if (plugin)
                    {
                        services.AddSingleton<DownloadThrottle>();
                        services.AddSingleton<IStartupFilter, DownloadThrottleStartupFilter>();
                    }

                    services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor);
                    services.AddResponseCompression();
                    services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
                    services.AddAuthorization();
                    services.AddControllers().ConfigureApplicationPartManager(manager =>
                    {
                        manager.ApplicationParts.Clear();
                        manager.ApplicationParts.Add(new AssemblyPart(typeof(LibraryController).Assembly));
                    });
                })
                .Configure(app => app.Map("/jf", main =>
                {
                    main.UseForwardedHeaders();
                    main.UseResponseCompression();
                    main.UseRouting();
                    main.UseAuthentication();
                    main.UseAuthorization();
                    main.UseEndpoints(endpoints => endpoints.MapControllers());
                })))
            .ConfigureLogging(logging => logging.ClearProviders())
            .Build();
    }

    public LoopbackLookup Lookup { get; } = new();

    public HttpClient Client { get; } = new(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 });

    public ReservationService Reservations => _host.Services.GetRequiredService<ReservationService>();

    public int ActiveDownloads => _host.Services.GetRequiredService<DownloadThrottle>().OpenCount;

    public DownloadStatus Status => _host.Services.GetRequiredService<DownloadThrottle>().Status();

    /// <summary>Capacity 20, no reserve, downloads 4 to 16 Mbps, streams of 10 Mbps, no grace period, no measurement.</summary>
    public static async Task<DownloadServer> StartAsync(TestFiles files, Action<PluginConfiguration>? configure = null, bool plugin = true)
    {
        var server = new DownloadServer(files, plugin);
        server.Apply(configure);
        await server._host.StartAsync();
        var address = server._host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Client.BaseAddress = new Uri(address + "/jf/");
        return server;
    }

    public void Apply(Action<PluginConfiguration>? configure = null)
    {
        var config = new PluginConfiguration
        {
            UploadCapacityMbps = 20,
            SafetyReserveMbps = 0,
            LimitsMbps = new[] { 10d },
            GraceSeconds = 0,
            DownloadMinMbps = 4,
            DownloadMaxMbps = 16,
        };
        configure?.Invoke(config);
        Reservations.ApplyConfiguration(config);
    }

    /// <summary>From now on the calculation of the budget throws.</summary>
    public void BreakBudget() => _broken = true;

    /// <param name="user">Null = not signed in.</param>
    /// <param name="ip">Forwarded client address; null = the local proxy itself, so the request counts as LAN.</param>
    public static HttpRequestMessage Request(string path, string? user = "1", string? ip = "203.0.113.5", string? range = null, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (user is not null)
        {
            request.Headers.Add("X-Test-User", user);
        }

        if (ip is not null)
        {
            request.Headers.Add("X-Forwarded-For", ip);
        }

        if (range is not null)
        {
            request.Headers.Add("Range", range);
        }

        return request;
    }

    public static string Download(Guid id) => $"Items/{id}/Download";

    /// <summary>Id of the test user with that number.</summary>
    public static Guid UserId(int user) => new(user, 0, 0, new byte[8]);

    public async Task<Transfer> StartTransferAsync(HttpRequestMessage request, bool paused = false)
    {
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var transfer = new Transfer(response);
        if (!paused)
        {
            transfer.Resume();
        }

        return transfer;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    internal sealed class LoopbackLookup : IJellyfinLookup
    {
        public bool Throw { get; set; }

        public bool IsRemote(IPAddress address) =>
            Throw ? throw new InvalidOperationException("broken lookup") : !IPAddress.IsLoopback(address);

        public string GetUserName(Guid userId) => "user";

        public ItemSummary? GetItem(Guid itemId, string? mediaSourceId) => null;
    }
}

/// <summary>A response body being read by the client.</summary>
internal sealed class Transfer(HttpResponseMessage response) : IDisposable
{
    private readonly CancellationTokenSource _abort = new();
    private readonly MemoryStream _data = new();
    private Task? _reading;
    private long _received;
    private long _longestGapTicks;

    public HttpResponseMessage Response => response;

    public long Received => Interlocked.Read(ref _received);

    /// <summary>Longest time between two pieces since reading started.</summary>
    public TimeSpan LongestGap => TimeSpan.FromTicks(Interlocked.Read(ref _longestGapTicks));

    public void Resume() => _reading = Task.Run(ReadAsync);

    /// <summary>All bytes of the body.</summary>
    public async Task<byte[]> CompleteAsync()
    {
        await _reading!.WaitAsync(TimeSpan.FromSeconds(30));
        return _data.ToArray();
    }

    /// <summary>Drops the connection, as a client that goes away.</summary>
    public async Task<byte[]> AbortAsync()
    {
        _abort.Cancel();
        try
        {
            await _reading!;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // Expected.
        }

        response.Dispose();
        return _data.ToArray();
    }

    public void Dispose()
    {
        _abort.Cancel();
        response.Dispose();
    }

    private async Task ReadAsync()
    {
        await using var body = await response.Content.ReadAsStreamAsync(_abort.Token);
        var buffer = new byte[16 * 1024];
        var last = Stopwatch.GetTimestamp();
        int read;
        while ((read = await body.ReadAsync(buffer, _abort.Token)) > 0)
        {
            var gap = Stopwatch.GetElapsedTime(last).Ticks;
            last = Stopwatch.GetTimestamp();
            if (gap > Interlocked.Read(ref _longestGapTicks))
            {
                Interlocked.Exchange(ref _longestGapTicks, gap);
            }

            _data.Write(buffer, 0, read);
            Interlocked.Add(ref _received, read);
        }
    }
}
