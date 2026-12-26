using Xunit;
using Jellyfin.Plugin.UploadShaper.Core;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Dlna;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class PlaybackInfoLimitFilterTests
{
    private const int TenMbps = 10_000_000;

    [Fact]
    public async Task Client_wish_above_the_reserved_limit_is_capped_to_it()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(query: 20_000_000);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Null(ctx.Result);
        Assert.Equal(TenMbps, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Client_wish_below_the_reserved_limit_is_kept()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(query: 3_000_000);
        await h.RunAsync(ctx);
        Assert.Equal(3_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Missing_client_wish_gets_the_reserved_limit()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context();
        await h.RunAsync(ctx);
        Assert.Equal(TenMbps, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Body_wish_is_considered_when_query_is_missing()
    {
        var h = new FilterHarness();
        var low = FilterHarness.Context(body: new FakeBody { MaxStreamingBitrate = 3_000_000 });
        await h.RunAsync(low);
        Assert.Equal(3_000_000, low.ActionArguments["maxStreamingBitrate"]);

        var h2 = new FilterHarness();
        var high = FilterHarness.Context(body: new FakeBody { MaxStreamingBitrate = 50_000_000 });
        await h2.RunAsync(high);
        Assert.Equal(TenMbps, high.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Body_media_source_id_is_used_for_lookup()
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context(body: new FakeBody { MediaSourceId = "abc" }));
        Assert.Equal("abc", h.Lookup.LastMediaSourceId);
    }

    [Fact]
    public async Task Body_of_unexpected_type_only_sets_query_argument()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(body: new object());
        await h.RunAsync(ctx);
        Assert.Equal(TenMbps, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Same_session_and_item_reuses_reservation()
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context());
        var again = FilterHarness.Context();
        await h.RunAsync(again);
        Assert.Equal(TenMbps, again.ActionArguments["maxStreamingBitrate"]);
        Assert.Single(h.Reservations.Snapshot()!.Reservations);
    }

    [Fact]
    public async Task Local_network_is_left_untouched()
    {
        var h = new FilterHarness();
        h.Lookup.Remote = false;
        var ctx = FilterHarness.Context(query: 20_000_000);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
        Assert.Empty(h.Reservations.Snapshot()!.Reservations);
    }

    [Fact]
    public async Task Full_upload_still_grants_the_lowest_limit_and_never_rejects()
    {
        var h = new FilterHarness(c =>
        {
            c.UploadCapacityMbps = 10;
            c.SafetyReserveMbps = 0;
            c.LimitsMbps = new double[] { 10, 4 };
        });
        await h.RunAsync(FilterHarness.Context());
        h.ResetNext();

        var second = FilterHarness.Context(userId: new Guid(2, 0, 0, new byte[8]), deviceId: "dev2");
        await h.RunAsync(second);

        Assert.True(h.NextCalled);
        Assert.Null(second.Result);
        Assert.Equal(4_000_000, second.ActionArguments["maxStreamingBitrate"]);
        Assert.Equal(2, h.Reservations.Snapshot()!.Reservations.Count);
    }

    [Fact]
    public async Task Other_action_is_left_untouched()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(query: 20_000_000, action: "GetPlaybackInfo");
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
        Assert.Empty(h.Reservations.Snapshot()!.Reservations);
    }

    [Fact]
    public async Task Other_controller_is_left_untouched()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(query: 20_000_000, controller: "Items");
        await h.RunAsync(ctx);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Disabled_plugin_is_left_untouched()
    {
        var h = new FilterHarness(c => c.Enabled = false);
        var ctx = FilterHarness.Context(query: 20_000_000);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Invalid_configuration_is_left_untouched()
    {
        var h = new FilterHarness(c => c.LimitsMbps = Array.Empty<double>());
        var ctx = FilterHarness.Context(query: 20_000_000);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Missing_claims_such_as_api_key_are_left_untouched()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(query: 20_000_000, claims: false);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Failure_in_lookup_fails_open()
    {
        var h = new FilterHarness();
        h.Lookup.Throw = true;
        var ctx = FilterHarness.Context(query: 20_000_000);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Null(ctx.Result);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Reservation_is_capped_by_source_bitrate()
    {
        var h = new FilterHarness();
        h.Lookup.SourceBps = 3_000_000;
        await h.RunAsync(FilterHarness.Context());
        var reservation = Assert.Single(h.Reservations.Snapshot()!.Reservations);
        Assert.Equal(3_000_000, reservation.ReservedBps);
        Assert.Equal("Living room TV", reservation.DeviceName);
        Assert.Equal("Jellyfin Web", reservation.ClientName);
    }

    private sealed class BodyWithoutKnownProperties
    {
    }

    [Fact]
    public async Task Device_profile_limit_below_the_reserved_limit_is_kept()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(body: new FakeBody { DeviceProfile = new DeviceProfile { MaxStreamingBitrate = 3_000_000 } });
        await h.RunAsync(ctx);
        Assert.Equal(3_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Device_profile_limit_above_the_reserved_limit_is_capped_to_it()
    {
        var h = new FilterHarness();
        var ctx = FilterHarness.Context(body: new FakeBody { DeviceProfile = new DeviceProfile { MaxStreamingBitrate = 50_000_000 } });
        await h.RunAsync(ctx);
        Assert.Equal(TenMbps, ctx.ActionArguments["maxStreamingBitrate"]);
    }

    [Fact]
    public async Task Wish_precedence_is_query_then_body_then_device_profile()
    {
        var profile = new DeviceProfile { MaxStreamingBitrate = 2_000_000 };

        var h = new FilterHarness();
        var queryWins = FilterHarness.Context(query: 20_000_000, body: new FakeBody { MaxStreamingBitrate = 3_000_000, DeviceProfile = profile });
        await h.RunAsync(queryWins);
        Assert.Equal(TenMbps, queryWins.ActionArguments["maxStreamingBitrate"]);

        var bodyWins = FilterHarness.Context(body: new FakeBody { MaxStreamingBitrate = 5_000_000, DeviceProfile = profile });
        await new FilterHarness().RunAsync(bodyWins);
        Assert.Equal(5_000_000, bodyWins.ActionArguments["maxStreamingBitrate"]);

        var profileWins = FilterHarness.Context(body: new FakeBody { DeviceProfile = profile });
        await new FilterHarness().RunAsync(profileWins);
        Assert.Equal(2_000_000, profileWins.ActionArguments["maxStreamingBitrate"]);
    }

    [Theory]
    [InlineData(4_000_000, null, null, 4_000_000, 4_000_000)]
    [InlineData(null, 4_000_000, null, 4_000_000, 4_000_000)]
    [InlineData(null, null, 4_000_000, 4_000_000, 4_000_000)]
    [InlineData(4_000_000, 5_000_000, 6_000_000, 4_000_000, 4_000_000)]
    [InlineData(null, 5_000_000, 3_000_000, 5_000_000, 5_000_000)]
    [InlineData(0, 3_000_000, 3_000_000, 8_240_000, TenMbps)]
    [InlineData(null, -1, 3_000_000, 8_240_000, TenMbps)]
    [InlineData(null, null, 0, 8_240_000, TenMbps)]
    public async Task The_client_maximum_is_reserved_and_sent_on_every_request(int? query, int? body, int? profile, long reserved, int sent)
    {
        var h = new FilterHarness();
        h.Lookup.SourceBps = 8_240_000;

        // The second request reuses the reservation.
        for (var request = 0; request < 2; request++)
        {
            var dto = new FakeBody { MaxStreamingBitrate = body, DeviceProfile = new DeviceProfile { MaxStreamingBitrate = profile } };
            var context = FilterHarness.Context(query: query, body: dto);
            await h.RunAsync(context);

            Assert.Equal(sent, context.ActionArguments["maxStreamingBitrate"]);
            Assert.Equal(reserved, Assert.Single(h.Reservations.Snapshot()!.Reservations).ReservedBps);
        }
    }

    [Fact]
    public async Task Media_source_id_query_wins_over_body()
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context(mediaSourceId: "from-query", body: new FakeBody { MediaSourceId = "from-body" }));
        Assert.Equal("from-query", h.Lookup.LastMediaSourceId);
    }

    [Fact]
    public async Task Unknown_item_is_left_untouched()
    {
        var h = new FilterHarness();
        h.Lookup.ItemMissing = true;
        var ctx = FilterHarness.Context(query: 20_000_000);
        await h.RunAsync(ctx);
        Assert.True(h.NextCalled);
        Assert.Null(ctx.Result);
        Assert.Equal(20_000_000, ctx.ActionArguments["maxStreamingBitrate"]);
        Assert.Empty(h.Reservations.Snapshot()!.Reservations);
    }

    [Fact]
    public async Task Ipv4_mapped_address_is_mapped_to_ipv4_for_the_lan_check()
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context(ip: "::ffff:192.168.1.5"));
        Assert.Equal(IPAddress.Parse("192.168.1.5"), h.Lookup.LastAddress);
        Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, h.Lookup.LastAddress!.AddressFamily);
    }

    [Fact]
    public async Task Missing_remote_address_is_treated_as_loopback()
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context(ip: null));
        Assert.Equal(IPAddress.Loopback, h.Lookup.LastAddress);
    }

    [Fact]
    public async Task Body_without_expected_properties_logs_a_warning_once_per_process()
    {
        var first = new FilterHarness();
        var ctx = FilterHarness.Context(body: new BodyWithoutKnownProperties());
        await first.RunAsync(ctx);
        Assert.Equal(1, first.Log.Count(LogLevel.Warning));
        Assert.Equal(TenMbps, ctx.ActionArguments["maxStreamingBitrate"]);

        var second = new FilterHarness();
        await second.RunAsync(FilterHarness.Context(body: new BodyWithoutKnownProperties()));
        Assert.Equal(0, second.Log.Count(LogLevel.Warning));
    }

    [Theory]
    [InlineData(1_000_000_000L, 2_000_000_000L, 1_000_000_000L)]
    [InlineData(null, 2_000_000_000L, 2_000_000_000L)]
    public async Task The_start_position_is_read_from_the_query_then_the_body(long? query, long body, long expected)
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context(startTicks: query, body: new FakeBody { StartTimeTicks = body }));

        // A start report without a position shows what was asked for.
        var session = new SessionInfo(null!, NullLogger.Instance) { Id = "session1", UserId = T.Sess(1).UserId, DeviceId = "dev1" };
        h.Tracker.Report(T.Sess(1), new PlaybackProgressEventArgs { Session = session, MediaInfo = new BaseItemDto { Id = T.Item(1) } }, started: true);

        Assert.Equal(expected, h.Tracker.Of(session)!.PositionTicks);
    }

    [Fact]
    public async Task Body_with_expected_properties_does_not_log_a_warning()
    {
        var h = new FilterHarness();
        await h.RunAsync(FilterHarness.Context(body: new FakeBody()));
        Assert.Equal(0, h.Log.Count(LogLevel.Warning));
    }
}
