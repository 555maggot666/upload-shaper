using System.Net;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>The real controller behind Kestrel; test user 1 is the only administrator.</summary>
[Collection(PluginConfigurationTests.Collection)]
public sealed class ApiAccessTests : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("us-api-").FullName;
    private readonly FakeSessions _sessions = new();
    private readonly ListLogger<UploadShaperController> _log = new();
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false });
    private Plugin _plugin = null!;
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _plugin = PluginConfigurationTests.Create(_directory);
        _host = new HostBuilder()
            .ConfigureWebHostDefaults(web => web
                .UseUrls("http://127.0.0.1:0")
                .ConfigureServices(services =>
                {
                    services.AddSingleton<UploadMeter>();
                    services.AddSingleton<DownloadMeter>();
                    services.AddSingleton<ReservationService>();
                    services.AddSingleton<IJellyfinLookup>(new DownloadServer.LoopbackLookup());
                    services.AddSingleton<DownloadThrottle>();
                    services.AddSingleton(_sessions.Manager);
                    services.AddSingleton<StreamStopper>();
                    services.AddSingleton<ILogger<UploadShaperController>>(_log);
                    services.AddSingleton(PluginConfigurationTests.Fake.Create<IServerConfigurationManager>(
                        (_, _) => new ServerConfiguration()));
                    services.AddSingleton(PluginConfigurationTests.Fake.Create<IUserManager>((method, args) => method.Name switch
                    {
                        nameof(IUserManager.GetUserById) => new User("boss", "auth", "reset"),
                        "GetUsers" => Array.Empty<User>(),
                        _ => throw new NotSupportedException(method.Name),
                    }));
                    services.AddSingleton(PluginConfigurationTests.Fake.Create<IStatusLookup>(
                        (_, _) => Array.Empty<PlaybackSession>()));
                    services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", null);
                    services.AddAuthorization(o => o.AddPolicy(
                        Policies.RequiresElevation,
                        p => p.RequireClaim("Jellyfin-UserId", DownloadServer.UserId(1).ToString("N"))));
                    services.AddControllers().ConfigureApplicationPartManager(manager =>
                    {
                        manager.ApplicationParts.Clear();
                        manager.ApplicationParts.Add(new AssemblyPart(typeof(UploadShaperController).Assembly));
                    });
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                }))
            .ConfigureLogging(logging => logging.ClearProviders())
            .Build();
        await _host.StartAsync();
        var address = _host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client.BaseAddress = new Uri(address + "/UploadShaper/");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        Directory.Delete(_directory, true);
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user = "1") =>
        _client.SendAsync(DownloadServer.Request(path, user, ip: null, method: method));

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Theory]
    [InlineData("PUT", "BandwidthSaver?enabled=true")]
    [InlineData("POST", "StopStreams")]
    public async Task Only_administrators_may_switch_and_stop(string method, string path)
    {
        _sessions.Add(1);

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(new(method), path, "2")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(new(method), path, null)).StatusCode);

        Assert.False(_plugin.Configuration.BandwidthSaver);
        Assert.Empty(_sessions.Sent);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task The_switch_is_idempotent_and_logs_only_a_change()
    {
        var first = await Json(await Send(HttpMethod.Put, "BandwidthSaver?enabled=true"));
        var second = await Json(await Send(HttpMethod.Put, "BandwidthSaver?enabled=true"));

        foreach (var answer in new[] { first, second })
        {
            Assert.True(answer.GetProperty("enabled").GetBoolean());
            Assert.Equal(2.5, answer.GetProperty("streamLimitMbps").GetDouble());
            Assert.Equal(3, answer.GetProperty("downloadPoolMbps").GetDouble());
        }

        Assert.True(_plugin.Configuration.BandwidthSaver);
        Assert.Equal("Upload Shaper: Bandwidth saver switched on by boss", Assert.Single(_log.Entries).Message);

        Assert.False((await Json(await Send(HttpMethod.Put, "BandwidthSaver?enabled=false"))).GetProperty("enabled").GetBoolean());
        Assert.False(_plugin.Configuration.BandwidthSaver);
        Assert.Equal(2, _log.Entries.Count);
    }

    [Theory]
    [InlineData("BandwidthSaver")]
    [InlineData("BandwidthSaver?enabled=maybe")]
    public async Task A_missing_or_unreadable_switch_position_is_rejected(string path)
    {
        _plugin.SetBandwidthSaver(true);

        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, path)).StatusCode);

        Assert.True(_plugin.Configuration.BandwidthSaver);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task An_administrator_stops_the_streams_and_the_result_is_logged()
    {
        _sessions.Add(1);

        var result = await Json(await Send(HttpMethod.Post, "StopStreams"));

        Assert.Equal(1, result.GetProperty("total").GetInt32());
        Assert.Equal(1, result.GetProperty("stopped").GetInt32());
        Assert.Equal(0, result.GetProperty("notConfirmed").GetArrayLength());
        Assert.Equal(
            "Upload Shaper: Stop of active streams by boss: 1 of 1 stopped, not confirmed: none",
            Assert.Single(_log.Entries).Message);
    }

    [Fact]
    public async Task The_status_lists_the_remote_streams()
    {
        _sessions.Add(1);

        var stream = Assert.Single((await Json(await Send(HttpMethod.Get, "Status"))).GetProperty("remoteStreams").EnumerateArray());

        Assert.Equal("user1", stream.GetProperty("userName").GetString());
        Assert.Equal("item1", stream.GetProperty("itemName").GetString());
    }
}
