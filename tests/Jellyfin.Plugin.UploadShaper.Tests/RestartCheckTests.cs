using Jellyfin.Data.Enums;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class RestartCheckTests
{
    private readonly FakeSessions _sessions = new();

    private RestartBlock? Of(Action<SessionInfo> change, bool active = true, bool restarting = false)
    {
        var session = _sessions.Add(1);
        change(session);
        return RestartCheck.Of(session, new PlaybackTracker().Of(session)!, session.SupportsMediaControl, active, restarting);
    }

    [Fact]
    public void A_playing_video_with_remote_control_can_be_restarted() => Assert.Null(Of(_ => { }));

    [Fact]
    public void An_inactive_plugin_blocks_first() =>
        Assert.Equal(RestartBlock.PluginInactive, Of(s => s.DeviceId = null, active: false, restarting: true));

    [Fact]
    public void Remote_control_needs_the_capability_a_controller_and_a_device_id()
    {
        Assert.Equal(RestartBlock.NoRemoteControl, Of(s => s.Capabilities = new ClientCapabilities()));
        Assert.Equal(RestartBlock.NoRemoteControl, Of(s => s.SessionControllers = Array.Empty<ISessionController>()));
        Assert.Equal(RestartBlock.NoRemoteControl, Of(s => s.DeviceId = string.Empty));
        Assert.Equal(RestartBlock.NoRemoteControl, Of(s => s.DeviceId = null));
    }

    [Theory]
    [InlineData(MediaType.Audio, BaseItemKind.Audio)]
    [InlineData(MediaType.Unknown, BaseItemKind.Movie)]
    [InlineData(MediaType.Video, BaseItemKind.TvChannel)]
    [InlineData(MediaType.Video, BaseItemKind.LiveTvChannel)]
    [InlineData(MediaType.Video, BaseItemKind.TvProgram)]
    [InlineData(MediaType.Video, BaseItemKind.LiveTvProgram)]
    [InlineData(MediaType.Video, BaseItemKind.Program)]
    public void Only_videos_that_are_not_live_tv(MediaType media, BaseItemKind kind) =>
        Assert.Equal(RestartBlock.NotSupportedMedia, Of(s => (s.NowPlayingItem.MediaType, s.NowPlayingItem.Type) = (media, kind)));

    [Theory]
    [InlineData("Jellyfin for Android TV", "0.20.1", true)]
    [InlineData("jellyfin android tv", "0.19.9", true)]
    [InlineData("Android TV", "0.20.1-beta.1", true)]
    [InlineData("Android TV", "0.20.1+5", true)]
    [InlineData("Android TV", "0.0.0-dev", true)]
    [InlineData("Android TV", "0.20.2", false)]
    [InlineData("Android TV", "0.21.0", false)]
    [InlineData("Android TV", "", false)]
    [InlineData("Android TV", null, false)]
    [InlineData("Android TV", "abc", false)]
    [InlineData("Jellyfin Web", "0.1.0", false)]
    [InlineData("Wholphin", "0.1.0", false)]
    public void Old_versions_of_the_android_tv_app_are_blocked(string client, string? version, bool blocked) =>
        Assert.Equal(
            blocked ? RestartBlock.ClientTooOld : (RestartBlock?)null,
            Of(s => (s.Client, s.ApplicationVersion) = (client, version)));

    [Fact]
    public void The_first_reason_wins()
    {
        static void OldApp(SessionInfo s)
        {
            (s.Client, s.ApplicationVersion) = ("Android TV", "0.1.0");
            s.PlayState.PositionTicks = null;
        }

        static void PausedAudio(SessionInfo s)
        {
            OldApp(s);
            s.PlayState.IsPaused = true;
            s.NowPlayingItem.MediaType = MediaType.Audio;
        }

        Assert.Equal(RestartBlock.NoRemoteControl, Of(
            s =>
            {
                PausedAudio(s);
                s.Capabilities = new ClientCapabilities();
            },
            restarting: true));
        Assert.Equal(RestartBlock.NotSupportedMedia, Of(PausedAudio));
        Assert.Equal(RestartBlock.Paused, Of(s =>
        {
            OldApp(s);
            s.PlayState.IsPaused = true;
        }));
        Assert.Equal(RestartBlock.ClientTooOld, Of(OldApp));
        Assert.Equal(RestartBlock.PositionUnknown, Of(s => s.PlayState.PositionTicks = null, restarting: true));
        Assert.Equal(RestartBlock.Busy, Of(_ => { }, restarting: true));
    }
}
