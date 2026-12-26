using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.UploadShaper.Services;

/// <summary>Why a stream cannot be restarted. The names are part of the API.</summary>
public enum RestartBlock
{
    PluginInactive,
    NoRemoteControl,
    NotSupportedMedia,
    Paused,
    ClientTooOld,
    PositionUnknown,
    Busy,
}

/// <summary>Decides whether a playing session may be told to play its item again.</summary>
public static class RestartCheck
{
    // Older versions of the Android TV app close the new player, or crash, when told to play during a playback.
    private static readonly Version MinimumAndroidTv = new(0, 20, 2);

    private static readonly string[] AndroidTvClients = { "Jellyfin for Android TV", "Jellyfin Android TV", "Android TV" };

    /// <summary>The first reason that applies; null = the stream can be restarted.</summary>
    /// <param name="playback">What the session plays.</param>
    /// <param name="controllable">The session, or its sibling, takes a play command.</param>
    /// <param name="active">The plugin is active.</param>
    /// <param name="restarting">A restart of the session is pending.</param>
    public static RestartBlock? Of(SessionInfo session, Playback playback, bool controllable, bool active, bool restarting)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(playback);
        if (!active)
        {
            return RestartBlock.PluginInactive;
        }

        // Without a device id the session cannot be matched to a reservation.
        if (!controllable || string.IsNullOrEmpty(session.DeviceId))
        {
            return RestartBlock.NoRemoteControl;
        }

        if (playback.Item is not { MediaType: MediaType.Video } item
            || item.Type is BaseItemKind.TvChannel or BaseItemKind.LiveTvChannel or BaseItemKind.TvProgram
                or BaseItemKind.LiveTvProgram or BaseItemKind.Program)
        {
            return RestartBlock.NotSupportedMedia;
        }

        // Playing again would start the playback on a device nobody is watching.
        if (playback.Paused)
        {
            return RestartBlock.Paused;
        }

        if (IsTooOld(session.Client, session.ApplicationVersion))
        {
            return RestartBlock.ClientTooOld;
        }

        if (playback.PositionTicks is null)
        {
            return RestartBlock.PositionUnknown;
        }

        return restarting ? RestartBlock.Busy : null;
    }

    // A version that cannot be read is allowed; a suffix such as "-beta.1" is ignored.
    private static bool IsTooOld(string? client, string? version) =>
        AndroidTvClients.Contains(client, StringComparer.OrdinalIgnoreCase)
        && Version.TryParse(version?.Split('-', '+')[0], out var parsed)
        && parsed < MinimumAndroidTv;
}
