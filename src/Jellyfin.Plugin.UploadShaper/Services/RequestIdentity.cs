using System.Net;
using System.Security.Claims;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>Who sends a request, read the same way for streams and downloads.</summary>
internal static class RequestIdentity
{
    /// <summary>Client address (IPv4 where mapped); unknown counts as local.</summary>
    public static IPAddress ClientAddress(this HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress ?? IPAddress.Loopback;
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    /// <summary>
    /// By the session, not by the reservations: those are gone after a server restart. An unreadable address counts as local.
    /// </summary>
    public static bool IsRemoteSession(this IJellyfinLookup lookup, SessionInfo session) =>
        IPAddress.TryParse(session.RemoteEndPoint, out var address)
        && lookup.IsRemote(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    public static Guid? JellyfinUserId(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var userId) ? userId : null;

    public static string JellyfinDevice(this ClaimsPrincipal user) => user.FindFirst("Jellyfin-Device")?.Value ?? string.Empty;

    public static string JellyfinClient(this ClaimsPrincipal user) => user.FindFirst("Jellyfin-Client")?.Value ?? string.Empty;
}
