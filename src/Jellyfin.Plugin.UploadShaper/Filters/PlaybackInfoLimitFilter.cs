using System.Collections.Concurrent;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Model.Dlna;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UploadShaper.Filters;

/// <summary>
/// Hooks into <c>POST Items/{itemId}/PlaybackInfo</c> and caps <c>maxStreamingBitrate</c> at the stream limit; a request is never rejected.
/// On any failure the request passes unchanged. The <see cref="PlaybackTracker"/> learns what is asked for and from which position.
/// Client wish as in Jellyfin: query argument, else body, else <c>DeviceProfile.MaxStreamingBitrate</c> of the body (a lower value is kept).
/// Not considered: the device profile stored on the server (IDeviceManager) if the client sends neither a value nor a profile.
/// </summary>
public sealed class PlaybackInfoLimitFilter : IAsyncActionFilter
{
    private const string ControllerName = "MediaInfo";
    private const string ActionName = "GetPostedPlaybackInfo";
    private const string MaxBitrateArgument = "maxStreamingBitrate";

    /// <summary>Body types whose missing property was already reported (once per process and type).</summary>
    private static readonly ConcurrentDictionary<Type, bool> ReportedMisses = new();

    private readonly ReservationService _reservations;
    private readonly IJellyfinLookup _lookup;
    private readonly PlaybackTracker _tracker;
    private readonly ILogger<PlaybackInfoLimitFilter> _logger;

    public PlaybackInfoLimitFilter(ReservationService reservations, IJellyfinLookup lookup, PlaybackTracker tracker, ILogger<PlaybackInfoLimitFilter> logger)
    {
        _reservations = reservations;
        _lookup = lookup;
        _tracker = tracker;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerName: ControllerName, ActionName: ActionName } && _reservations.Active)
        {
            try
            {
                Apply(context);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Upload Shaper: Could not apply a stream limit, the request passes unchanged.");
            }
        }

        await next().ConfigureAwait(false);
    }

    private void Apply(ActionExecutingContext context)
    {
        var user = context.HttpContext.User;
        if (user.JellyfinUserId() is not { } userId
            || user.FindFirst("Jellyfin-DeviceId")?.Value is not { Length: > 0 } deviceId
            || !context.ActionArguments.TryGetValue("itemId", out var itemArgument)
            || itemArgument is not Guid itemId)
        {
            return;
        }

        if (!_lookup.IsRemote(context.HttpContext.ClientAddress()))
        {
            return;
        }

        var body = Argument(context, "playbackInfoDto");
        var mediaSourceId = Argument(context, "mediaSourceId") as string
            ?? ReadBodyProperty(body, "MediaSourceId") as string;
        if (_lookup.GetItem(itemId, mediaSourceId) is not { } item)
        {
            return;
        }

        // A value of 0 or less wins the precedence like any other and then counts as none, as in Jellyfin.
        var wish = Argument(context, MaxBitrateArgument) as int?
            ?? ReadBodyProperty(body, "MaxStreamingBitrate") as int?
            ?? (ReadBodyProperty(body, "DeviceProfile") as DeviceProfile)?.MaxStreamingBitrate;
        wish = wish > 0 ? wish : null;
        var startTicks = Argument(context, "startTimeTicks") as long?
            ?? ReadBodyProperty(body, "StartTimeTicks") as long?;
        var session = new SessionKey(userId, deviceId);
        var request = new ReservationRequest(
            session,
            itemId,
            true,
            item.SourceBps,
            _lookup.GetUserName(userId),
            user.JellyfinDevice(),
            user.JellyfinClient(),
            item.Name,
            wish);

        // Before the allocation, which lets a pending restart count as requested: the tracker has to agree.
        _tracker.Requested(session, itemId, startTicks);
        if (_reservations.Acquire(request) is { LimitBps: { } limitBps })
        {
            context.ActionArguments[MaxBitrateArgument] = (int)Math.Min(wish ?? int.MaxValue, limitBps);
        }
    }

    private static object? Argument(ActionExecutingContext context, string name) =>
        context.ActionArguments.TryGetValue(name, out var value) ? value : null;

    /// <summary>Reads a property of the body DTO (its type lives in Jellyfin.Api and cannot be referenced here); null on failure.</summary>
    private object? ReadBodyProperty(object? body, string name)
    {
        if (body is null)
        {
            return null;
        }

        try
        {
            var type = body.GetType();
            var property = type.GetProperty(name);
            if (property is null && ReportedMisses.TryAdd(type, true))
            {
                _logger.LogWarning(
                    "Upload Shaper: The PlaybackInfo body ({Type}) has no property {Name}, probably an incompatible Jellyfin version. The client request cannot be taken into account.",
                    type.FullName,
                    name);
            }

            return property?.GetValue(body);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Upload Shaper: Property {Name} of the PlaybackInfo body is not readable.", name);
            return null;
        }
    }
}
