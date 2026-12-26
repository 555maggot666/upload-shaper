using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Model.Session;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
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
                    services.AddSingleton<PlaybackTracker>();
                    services.AddSingleton<StreamControl>();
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
                        (method, _) => method.Name == nameof(IStatusLookup.GetPlayback) ? Array.Empty<PlaybackSession>() : null!));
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

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user = "1", string? body = null)
    {
        var request = DownloadServer.Request(path, user, ip: null, method: method);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return _client.SendAsync(request);
    }

    private static string Body(string key, Guid itemId) => JsonSerializer.Serialize(new { Key = key, ItemId = itemId.ToString("N") });

    private ReservationService Activate()
    {
        var reservations = _host.Services.GetRequiredService<ReservationService>();
        reservations.ApplyConfiguration(new PluginConfiguration());
        return reservations;
    }

    /// <summary>A stream with a reservation whose client obeys a restart.</summary>
    private SessionInfo Obedient(string deviceId = "dev1")
    {
        var reservations = Activate();
        var session = _sessions.Add(1);
        session.DeviceId = deviceId;
        var request = T.Req(1) with { Session = new SessionKey(session.UserId, deviceId) };
        reservations.Acquire(request);
        _sessions.OnPlay = _ =>
        {
            reservations.Acquire(request);
            reservations.Confirm(request.Session, request.ItemId, playSessionId: "new", started: true);
            return Task.CompletedTask;
        };
        return session;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Theory]
    [InlineData("PUT", "BandwidthSaver?enabled=true")]
    [InlineData("POST", "StopStreams")]
    [InlineData("POST", "RestartStreams")]
    [InlineData("POST", "StopStream")]
    [InlineData("POST", "RestartStream")]
    public async Task Only_administrators_may_switch_and_stop(string method, string path)
    {
        Activate();
        _sessions.Add(1);
        var body = Body(T.Sess(1).ToString(), T.Item(1));

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(new(method), path, "2", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(new(method), path, null, body)).StatusCode);

        Assert.False(_plugin.Configuration.BandwidthSaver);
        Assert.Empty(_sessions.Sent);
        Assert.Empty(_sessions.Played);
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
    public async Task An_administrator_restarts_the_streams_and_the_result_is_logged()
    {
        Obedient();
        _sessions.Add(2).PlayState.IsPaused = true;

        var result = await Json(await Send(HttpMethod.Post, "RestartStreams"));

        Assert.Equal(1, result.GetProperty("total").GetInt32());
        Assert.Equal(1, result.GetProperty("restarted").GetInt32());
        Assert.Equal(0, result.GetProperty("notConfirmed").GetArrayLength());
        var skipped = Assert.Single(result.GetProperty("skipped").EnumerateArray());
        Assert.Equal("Paused", skipped.GetProperty("reason").GetString());
        Assert.Equal(T.Sess(2).ToString(), skipped.GetProperty("key").GetString());
        Assert.Equal(
            "Upload Shaper: Restart of active streams by boss: 1 of 1 restarted, not confirmed: none, skipped: user2 (device2, Paused)",
            Assert.Single(_log.Entries).Message);
    }

    [Theory]
    [InlineData("RestartStream", "restarted", "Restart")]
    [InlineData("StopStream", "stopped", "Stop")]
    public async Task One_stream_is_found_by_a_key_with_special_characters(string path, string count, string action)
    {
        var session = Obedient("a+b|c d/\u00fc\"");

        var result = await Json(await Send(HttpMethod.Post, path, body: Body(new SessionKey(session.UserId, session.DeviceId).ToString(), T.Item(1))));

        Assert.Equal((1, 1), (result.GetProperty("total").GetInt32(), result.GetProperty(count).GetInt32()));
        Assert.Equal($"Upload Shaper: {action} of user1 (device1), item1 by boss: {count}", Assert.Single(_log.Entries).Message);
    }

    [Theory]
    [InlineData("StopStream", "stopped")]
    [InlineData("RestartStream", "restarted")]
    public async Task The_gap_is_no_404(string path, string count)
    {
        var session = Obedient();
        var key = new SessionKey(session.UserId, session.DeviceId);
        var tracker = _host.Services.GetRequiredService<PlaybackTracker>();
        tracker.Report(
            key,
            new PlaybackProgressEventArgs
            {
                Session = session,
                MediaInfo = session.NowPlayingItem,
                PlaybackPositionTicks = 10_000_000,
                PlaySessionId = "a",
            },
            started: true);
        // A late stop of the replaced play cleared the session.
        session.NowPlayingItem = null;
        session.PlayState = new PlayerStateInfo();
        _sessions.OnStop = _ =>
        {
            tracker.Stopped(key, T.Item(1), "a");
            return Task.CompletedTask;
        };

        var result = await Json(await Send(HttpMethod.Post, path, body: Body(key.ToString(), T.Item(1))));

        Assert.Equal((1, 1), (result.GetProperty("total").GetInt32(), result.GetProperty(count).GetInt32()));
    }

    [Fact]
    public async Task A_restart_the_client_cannot_take_is_reported()
    {
        Activate();
        _sessions.Add(1);
        _sessions.OnPlay = _ => throw new ArgumentException("not allowed to play");

        var result = await Json(await Send(HttpMethod.Post, "RestartStream", body: Body(T.Sess(1).ToString(), T.Item(1))));

        Assert.Equal("SendFailed", Assert.Single(result.GetProperty("notConfirmed").EnumerateArray()).GetProperty("reason").GetString());
        Assert.Equal("Upload Shaper: Restart of user1 (device1), item1 by boss: not confirmed (SendFailed)", Assert.Single(_log.Entries).Message);
    }

    [Fact]
    public async Task A_stream_that_cannot_be_restarted_is_refused_with_the_reason()
    {
        Activate();
        _sessions.Add(1).PlayState.IsPaused = true;

        var response = await Send(HttpMethod.Post, "RestartStream", body: Body(T.Sess(1).ToString(), T.Item(1)));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("""{"reason":"Paused"}""", await response.Content.ReadAsStringAsync());
        Assert.Empty(_sessions.Played);
        Assert.Equal("Upload Shaper: Restart of user1 (device1), item1 by boss: refused (Paused)", Assert.Single(_log.Entries).Message);
    }

    [Fact]
    public async Task A_second_restart_of_a_stream_is_refused_as_busy()
    {
        var reservations = Activate();
        _sessions.Add(1);
        var pending = reservations.BeginRestart(T.Sess(1), T.Item(1))!;

        var response = await Send(HttpMethod.Post, "RestartStream", body: Body(T.Sess(1).ToString(), T.Item(1)));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("""{"reason":"Busy"}""", await response.Content.ReadAsStringAsync());
        Assert.Empty(_sessions.Played);
        reservations.EndRestart(pending);
    }

    [Theory]
    [InlineData("RestartStream", "Restart")]
    [InlineData("StopStream", "Stop")]
    public async Task A_session_that_plays_something_else_is_not_found(string path, string action)
    {
        Activate();
        _sessions.Add(1);

        var response = await Send(HttpMethod.Post, path, body: Body(T.Sess(1).UserId.ToString("N") + "|dev1\nforged", T.Item(2)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_sessions.Played);
        Assert.Empty(_sessions.Sent);
        Assert.Equal(
            $"Upload Shaper: {action} of user {T.Sess(1).UserId:N}, item {T.Item(2):N} by boss: not playing",
            Assert.Single(_log.Entries).Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"key":"00000001000000000000000000000000|dev1"}""")]
    [InlineData("""{"itemId":"00000000000001000000000000000001"}""")]
    [InlineData("""{"key":"dev1","itemId":"00000000000001000000000000000001"}""")]
    [InlineData("""{"key":"00000001000000000000000000000000|dev1","itemId":"item"}""")]
    public async Task A_single_action_without_a_usable_target_is_rejected(string? body)
    {
        Activate();
        _sessions.Add(1);

        foreach (var path in new[] { "RestartStream", "StopStream" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, path, body: body)).StatusCode);
        }

        Assert.Empty(_sessions.Played);
        Assert.Empty(_sessions.Sent);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public async Task The_status_tells_what_each_card_can_do()
    {
        Obedient();

        var status = await Json(await Send(HttpMethod.Get, "Status"));

        var remote = Assert.Single(status.GetProperty("remoteStreams").EnumerateArray());
        var card = Assert.Single(status.GetProperty("streams").EnumerateArray());
        Assert.Equal(card.GetProperty("key").GetString(), remote.GetProperty("key").GetString());
        Assert.Equal(card.GetProperty("itemId").GetString(), remote.GetProperty("itemId").GetString());
        Assert.True(card.GetProperty("playing").GetBoolean());
        Assert.Equal(JsonValueKind.Null, card.GetProperty("restartBlocked").ValueKind);
        Assert.Equal(JsonValueKind.Null, remote.GetProperty("restartBlocked").ValueKind);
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
