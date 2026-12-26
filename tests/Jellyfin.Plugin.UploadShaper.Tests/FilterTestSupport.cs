using System.Net;
using System.Security.Claims;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Filters;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.UploadShaper.Tests;

internal sealed class FakeLookup : IJellyfinLookup
{
    public bool Remote { get; set; } = true;

    public long? SourceBps { get; set; }

    public bool Throw { get; set; }

    public bool ItemMissing { get; set; }

    public string? LastMediaSourceId { get; private set; }

    public IPAddress? LastAddress { get; private set; }

    public bool RemoteThrows { get; set; }

    /// <summary>Local although <see cref="Remote"/> is set.</summary>
    public IPAddress? LocalAddress { get; set; }

    public bool IsRemote(IPAddress address)
    {
        LastAddress = address;
        return RemoteThrows ? throw new InvalidOperationException("broken network") : Remote && !address.Equals(LocalAddress);
    }

    public string GetUserName(Guid userId) => "user-" + userId.ToString("N")[..4];

    public ItemSummary? GetItem(Guid itemId, string? mediaSourceId)
    {
        LastMediaSourceId = mediaSourceId;
        if (Throw)
        {
            throw new InvalidOperationException("boom");
        }

        return ItemMissing ? null : new ItemSummary("Movie", SourceBps);
    }
}

/// <summary>Fake body DTO (the real Jellyfin.Api DTO is only reachable through reflection).</summary>
internal sealed class FakeBody
{
    public int? MaxStreamingBitrate { get; set; }

    public string? MediaSourceId { get; set; }

    public DeviceProfile? DeviceProfile { get; set; }

    public long? StartTimeTicks { get; set; }
}

internal sealed class FilterHarness
{
    public FilterHarness(Action<PluginConfiguration>? configure = null)
    {
        var config = new PluginConfiguration();
        configure?.Invoke(config);
        Reservations = new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter());
        Reservations.ApplyConfiguration(config);
        Filter = new PlaybackInfoLimitFilter(Reservations, Lookup, Tracker, Log);
    }

    public ReservationService Reservations { get; }

    public FakeLookup Lookup { get; } = new();

    public PlaybackTracker Tracker { get; } = new();

    public ListLogger<PlaybackInfoLimitFilter> Log { get; } = new();

    public PlaybackInfoLimitFilter Filter { get; }

    public bool NextCalled { get; private set; }

    public static ActionExecutingContext Context(
        Guid? userId = null,
        string deviceId = "dev1",
        int? query = null,
        object? body = null,
        string action = "GetPostedPlaybackInfo",
        string controller = "MediaInfo",
        bool claims = true,
        string? mediaSourceId = null,
        string? ip = "203.0.113.5",
        long? startTicks = null)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = ip is null ? null : IPAddress.Parse(ip);
        if (claims)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("Jellyfin-UserId", (userId ?? new Guid(1, 0, 0, new byte[8])).ToString("N")),
                new Claim("Jellyfin-DeviceId", deviceId),
                new Claim("Jellyfin-Device", "Living room TV"),
                new Claim("Jellyfin-Client", "Jellyfin Web"),
            }, "test"));
        }

        var args = new Dictionary<string, object?>
        {
            ["itemId"] = T.Item(1),
            ["userId"] = null,
            ["maxStreamingBitrate"] = query,
            ["mediaSourceId"] = mediaSourceId,
            ["startTimeTicks"] = startTicks,
            ["playbackInfoDto"] = body,
        };
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        return new ActionExecutingContext(
            new ActionContext(http, new RouteData(), descriptor), new List<IFilterMetadata>(), args, new object());
    }

    public void ResetNext() => NextCalled = false;

    public async Task RunAsync(ActionExecutingContext context) =>
        await Filter.OnActionExecutionAsync(context, () =>
        {
            NextCalled = true;
            return Task.FromResult(new ActionExecutedContext(context, context.Filters, context.Controller));
        });
}
