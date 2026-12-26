using Jellyfin.Plugin.UploadShaper.Core;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>A player without media control whose app holds a second session that takes the commands.</summary>
[Collection(PluginConfigurationTests.Collection)]
public sealed class SiblingSessionTests
{
    private const string App = "Jellyfin for Android";
    private static readonly Guid Admin = new(7, 0, 0, new byte[8]);

    private static long Reserved(GapHarness h) => h.Reservations.Snapshot()!.Usage.ReservedBps;

    private static SessionInfo Sibling(GapHarness h, FakeClient player, string deviceId = "phone", int n = 9)
    {
        var sibling = h.Sessions.Add(n, playing: false);
        (sibling.UserId, sibling.DeviceId, sibling.Client) = (player.Session.UserId, deviceId, App);
        return sibling;
    }

    /// <summary>A player that reported a minute of item 1; its device id is "phone" followed by the user id.</summary>
    private static async Task<FakeClient> PlayerAsync(GapHarness h, Func<Guid, string>? rest = null)
    {
        var player = h.Client();
        player.Session.Capabilities = new ClientCapabilities();
        player.Session.Client = App;
        player.Session.DeviceId = "phone" + (rest ?? (id => id.ToString("N")))(player.Session.UserId);
        await player.RequestAsync();
        player.ReportStart("a");
        h.Advance(60);
        player.ReportProgress("a", position: 60);
        return player;
    }

    [Theory]
    [InlineData("D", false)]
    [InlineData("N", false)]
    [InlineData("N", true)]
    [InlineData("D", true)]
    public async Task A_restart_goes_to_the_sibling_and_is_confirmed_by_the_player(string format, bool upper)
    {
        await using var h = await GapHarness.StartAsync();
        var player = await PlayerAsync(h, id => upper ? id.ToString(format).ToUpperInvariant() : id.ToString(format));
        var sibling = Sibling(h, player);
        h.Sessions.OnPlay = _ => player.ObeyPlayAsync(h.Sessions.Played[^1].Request);
        var reserved = Reserved(h);
        Assert.Null(Assert.Single(h.Control.RemoteStreams()!).RestartBlocked);

        var result = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));
        player.ReportStop("a");

        Assert.Equal((1, 1), (result.Total, result.Restarted));
        var (sessionId, request, _) = Assert.Single(h.Sessions.Played);
        Assert.Equal((sibling.Id, (long?)FakeClient.Ticks(60)), (sessionId, request.StartPositionTicks));
        Assert.Equal((ReservationState.Active, reserved), (h.Only.State, Reserved(h)));
        Assert.Equal(player.Key, h.Only.Session);

        // And again while the player is in the gap.
        var again = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, again.Restarted);
        Assert.Equal(sibling.Id, h.Sessions.Played[^1].SessionId);
        Assert.Equal(reserved, Reserved(h));
    }

    public enum Misfit
    {
        None,
        Two,
        OtherUser,
        ItselfPlaying,
        OtherClient,
        EmptyPrefix,
        NotAPrefix,
        OtherRest,
        NoMediaControl,
    }

    [Theory]
    [InlineData(Misfit.None)]
    [InlineData(Misfit.Two)]
    [InlineData(Misfit.OtherUser)]
    [InlineData(Misfit.ItselfPlaying)]
    [InlineData(Misfit.OtherClient)]
    [InlineData(Misfit.EmptyPrefix)]
    [InlineData(Misfit.NotAPrefix)]
    [InlineData(Misfit.OtherRest)]
    [InlineData(Misfit.NoMediaControl)]
    public async Task Without_exactly_one_match_there_is_no_remote_control(Misfit misfit)
    {
        await using var h = await GapHarness.StartAsync();
        var player = await PlayerAsync(
            h,
            misfit switch
            {
                Misfit.OtherRest => _ => Guid.NewGuid().ToString("N"),
                _ => null,
            });
        if (misfit == Misfit.EmptyPrefix)
        {
            // All of it is the user id: nothing is left for the other session.
            player.Session.DeviceId = player.Session.UserId.ToString("N");
        }

        var sibling = misfit == Misfit.None ? null : Sibling(h, player);
        switch (misfit)
        {
            case Misfit.Two:
                Sibling(h, player, "pho", n: 8).DeviceId = "phone";
                break;
            case Misfit.OtherUser:
                sibling!.UserId = T.Sess(5).UserId;
                break;
            case Misfit.ItselfPlaying:
                sibling!.NowPlayingItem = new BaseItemDto { Id = T.Item(2), MediaType = Jellyfin.Data.Enums.MediaType.Video };
                break;
            case Misfit.OtherClient:
                sibling!.Client = "jellyfin for android";
                break;
            case Misfit.EmptyPrefix:
                sibling!.DeviceId = string.Empty;
                break;
            case Misfit.NotAPrefix:
                // As long as "phone", so what follows it is the user id: only the start differs.
                sibling!.DeviceId = "abcde";
                break;
            case Misfit.NoMediaControl:
                sibling!.Capabilities = new ClientCapabilities();
                break;
        }

        var reserved = Reserved(h);
        var listed = h.Control.RemoteStreams()!.Single(s => s.Key == player.Key.ToString());

        var result = await h.Control.RestartAsync(Admin, player.Key, T.Item(1)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("NoRemoteControl", listed.RestartBlocked);
        Assert.Contains(
            h.ControlLog.Entries,
            e => e.Level == LogLevel.Debug && e.Message.Contains($"session {player.Session.Id}: {(misfit == Misfit.Two ? 2 : 0)} matches"));
        Assert.Equal("NoRemoteControl", Assert.Single(result!.Value.Response.Skipped).Reason);
        Assert.Empty(h.Sessions.Played);
        Assert.Equal((ReservationState.Active, reserved), (h.Only.State, Reserved(h)));
    }

    [Fact]
    public async Task A_sibling_that_is_in_the_gap_itself_is_not_used()
    {
        await using var h = await GapHarness.StartAsync();
        var player = await PlayerAsync(h);
        var sibling = h.Client(2);
        (sibling.Session.UserId, sibling.Session.DeviceId, sibling.Session.Client) = (player.Session.UserId, "phone", App);
        await sibling.RequestAsync(item: 2);
        sibling.ReportStart("x", item: 2);
        await sibling.RequestAsync(item: 2);
        sibling.ReportStart("y", item: 2);
        sibling.ReportStop("x", item: 2);
        Assert.Null(sibling.Session.NowPlayingItem);

        var result = await h.Control.RestartAsync(Admin, player.Key, T.Item(1)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("NoRemoteControl", Assert.Single(result!.Value.Response.Skipped).Reason);
        Assert.Empty(h.Sessions.Played);
    }

    [Fact]
    public async Task A_sibling_that_is_gone_before_the_command_skips_the_restart()
    {
        await using var h = await GapHarness.StartAsync();
        // Listed first, so its command goes out before that of the player.
        var other = h.Client(2);
        await other.RequestAsync(item: 2);
        other.ReportStart("x", item: 2);
        var player = await PlayerAsync(h);
        var sibling = Sibling(h, player);
        h.Sessions.OnPlay = _ =>
        {
            h.Sessions.List.Remove(sibling);
            return other.ObeyPlayAsync(h.Sessions.Played[^1].Request);
        };
        var reserved = Reserved(h);

        var result = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((1, 1), (result.Total, result.Restarted));
        Assert.Equal("NoRemoteControl", Assert.Single(result.Skipped).Reason);
        Assert.Equal(other.Session.Id, Assert.Single(h.Sessions.Played).SessionId);
        Assert.False(h.Reservations.IsRestarting(player.Key));
        Assert.Equal(reserved, Reserved(h));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_goes_to_both_and_is_not_confirmed_while_the_player_plays_on(bool obeys)
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var player = await PlayerAsync(h);
        var sibling = Sibling(h, player);
        h.Sessions.OnStop = session =>
        {
            if (obeys && session == player.Session)
            {
                player.Obey();
            }

            return Task.CompletedTask;
        };
        var reserved = Reserved(h);

        var stop = h.Control.StopAsync(Admin);
        if (!obeys)
        {
            await PlaybackGapTests.StepAsync(h, 5);
        }

        var result = await stop.WaitAsync(TimeSpan.FromSeconds(10));
        h.Sweep();

        Assert.Equal(new[] { player.Session.Id, sibling.Id }, h.Sessions.Sent.Select(s => s.SessionId));
        Assert.Equal((1, obeys ? 1 : 0), (result.Total, result.Stopped));
        Assert.Equal(obeys ? Array.Empty<string>() : ["NoRemoteControl"], result.NotConfirmed.Select(s => s.Reason));
        Assert.Equal(obeys ? 0 : reserved, Reserved(h));
        Assert.Equal(obeys ? 0 : 1, h.Control.RemoteStreams()!.Count);
    }

    [Fact]
    public async Task A_player_with_remote_control_never_uses_a_sibling()
    {
        await using var h = await GapHarness.StartAsync(graceSeconds: 0);
        var player = await PlayerAsync(h);
        player.Session.Capabilities = new ClientCapabilities { SupportsMediaControl = true };
        Sibling(h, player);
        var reserved = Reserved(h);

        var restart = await h.Control.RestartAsync(Admin).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(reserved, Reserved(h));
        var stop = await h.Control.StopAsync(Admin);
        h.Sweep();

        Assert.Equal((1, 1), (restart.Restarted, stop.Stopped));
        Assert.Equal(player.Session.Id, Assert.Single(h.Sessions.Played).SessionId);
        Assert.Equal(player.Session.Id, Assert.Single(h.Sessions.Sent).SessionId);
        Assert.Equal(0, Reserved(h));
    }
}
