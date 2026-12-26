using Jellyfin.Plugin.UploadShaper.Api;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class StatusMappingTests
{
    private const string Url = "http://meter.test/upload";
    private static readonly Guid Series = new(9, 0, 0, new byte[8]);

    private readonly UploadMeter _meter = new();
    private readonly ManualTime _time = new();
    private DateTimeOffset _now = T.T0;

    private ReservationService Service(Action<PluginConfiguration>? configure = null)
    {
        var config = new PluginConfiguration();
        configure?.Invoke(config);
        var service = new ReservationService(NullLogger<ReservationService>.Instance, _meter, new DownloadMeter(), () => _now, _time);
        service.ApplyConfiguration(config);
        return service;
    }

    private StatusResponse Build(
        ReservationService service,
        Func<Guid, ItemDetails?>? details = null,
        params PlaybackSession[] sessions) =>
        UploadShaperController.BuildStatus(
            service, 0, Array.Empty<(Guid, string, int?)>(), details ?? (_ => null), sessions, _now);

    private StatusResponse Build(
        ReservationService service,
        DownloadStatus? downloads,
        Func<Guid, ItemDetails?>? details = null,
        params (Guid, string, int?)[] users) =>
        UploadShaperController.BuildStatus(
            service, 0, users, details ?? (_ => null), Array.Empty<PlaybackSession>(), _now, downloads);

    private static DownloadStatus Downloads(
        double rate, double? budget, bool failing = false, params DownloadItem[] items) =>
        new(
            (long)(rate * T.M),
            (long?)(budget * T.M),
            budget is null ? null : 8 * T.M,
            new DownloadSettings(4 * T.M, 20 * T.M),
            failing,
            items);

    private static DownloadItem Item(
        long id, Guid user, long rateBps, long? budgetBps, bool unlimited = false, Guid itemId = default, double? progress = null) =>
        new(id, new DownloadInfo(user, itemId, "Phone", "Web"), T.T0, rateBps, budgetBps, unlimited, progress);

    private static PlaybackSession Session(
        int session, int item, PlaybackMethod? method, bool? videoDirect = null, long? targetBps = null,
        double? position = null, double? runtime = null, bool paused = false) =>
        new(T.Sess(session).UserId, T.Sess(session).DeviceId, T.Item(item), method, videoDirect, targetBps,
            paused, Ticks(position), Ticks(runtime));

    private static long? Ticks(double? seconds) => seconds is { } value ? TimeSpan.FromSeconds(value).Ticks : null;

    [Fact]
    public void Paused_streams_report_the_pause_and_an_inactive_one_reserves_nothing()
    {
        var service = Service();
        foreach (var n in new[] { 1, 2, 3 })
        {
            service.Acquire(T.Req(n, sourceMbps: 4));
        }

        // Not playing yet: no pause to show.
        Assert.All(Build(service).Streams, s => Assert.Null(s.PausedForSeconds));
        foreach (var n in new[] { 1, 2, 3 })
        {
            service.Confirm(T.Sess(n), null);
        }

        service.Confirm(T.Sess(2), null, _now);
        _time.Advance(TimeSpan.FromMinutes(7));
        service.Confirm(T.Sess(3), null, _now);
        _time.Advance(TimeSpan.FromSeconds(180.9));

        var response = Build(service);
        var streams = response.Streams.ToDictionary(s => s.UserName);
        (string, double, int?) Values(string user) => (streams[user].State, streams[user].ReservedMbps, streams[user].PausedForSeconds);

        Assert.Equal(("Active", 4d, (int?)null), Values("user1"));
        Assert.Equal(("Inactive", 0d, (int?)600), Values("user2"));
        Assert.Equal(("Active", 4d, (int?)180), Values("user3"));
        Assert.Equal((4d, (int?)null), (streams["user2"].LimitMbps, streams["user2"].ReleasingInSeconds));
        Assert.Equal(8, response.Upload!.StreamsMbps);
        Assert.Equal(10, response.ReleasePausedAfterMinutes);

        service.BeginRelease(T.Sess(3), null);
        var releasing = Build(service).Streams.Single(s => s.UserName == "user3");
        Assert.Equal(("Releasing", (int?)null), (releasing.State, releasing.PausedForSeconds));
    }

    [Fact]
    public void The_pause_threshold_in_effect_is_reported()
    {
        var service = Service(c => c.ReleasePausedAfterMinutes = 0);
        Assert.Equal(0, Build(service).ReleasePausedAfterMinutes);

        service.ApplyConfiguration(new PluginConfiguration { ReleasePausedAfterMinutes = 25 });
        Assert.Equal(25, Build(service).ReleasePausedAfterMinutes);

        // An invalid configuration leaves the allocator as it was.
        service.ApplyConfiguration(new PluginConfiguration { ReleasePausedAfterMinutes = 1441 });
        Assert.Equal(25, Build(service).ReleasePausedAfterMinutes);
    }

    [Fact]
    public void Movie_with_poster_maps_item_image_and_identity()
    {
        var service = Service();
        service.Acquire(T.Req(1, item: 3, sourceMbps: 8));
        var movieId = T.Item(3);
        var stream = Assert.Single(Build(service, id => id == movieId ? new ItemDetails(null, null, null, null, movieId, "abc") : null).Streams);

        Assert.Equal($"{T.Sess(1).UserId:N}|dev1", stream.Key);
        Assert.Equal(movieId.ToString("N"), stream.ItemId);
        Assert.Equal(movieId.ToString("N"), stream.ImageItemId);
        Assert.Equal("abc", stream.ImageTag);
        Assert.Null(stream.SeriesName);
        Assert.Null(stream.SeasonNumber);
        Assert.Null(stream.EpisodeNumber);
        Assert.Equal(T.T0, stream.SinceUtc);
    }

    [Fact]
    public void Episode_uses_series_poster_and_numbers()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));
        var stream = Assert.Single(Build(service, _ => new ItemDetails(null, "Series", 2, 7, Series, "stag")).Streams);

        Assert.Equal("item1", stream.ItemName);
        Assert.Equal("Series", stream.SeriesName);
        Assert.Equal(2, stream.SeasonNumber);
        Assert.Equal(7, stream.EpisodeNumber);
        Assert.Equal(Series.ToString("N"), stream.ImageItemId);
        Assert.Equal("stag", stream.ImageTag);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Item_without_image_has_no_image_fields(bool detailsMissing)
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));
        var stream = Assert.Single(Build(service, detailsMissing ? _ => null : _ => new ItemDetails(null, null, null, null, null, null)).Streams);

        Assert.Null(stream.ImageItemId);
        Assert.Null(stream.ImageTag);
        Assert.Equal(T.Item(1).ToString("N"), stream.ItemId);
    }

    [Fact]
    public void Unknown_bitrate_gives_null_source()
    {
        var service = Service();
        service.Acquire(T.Req(1));
        service.Acquire(T.Req(2, sourceMbps: 8));
        var streams = Build(service).Streams;

        Assert.Null(streams.Single(t => t.UserName == "user1").SourceMbps);
        Assert.Equal(8, streams.Single(t => t.UserName == "user2").SourceMbps);
    }

    [Fact]
    public void The_client_maximum_is_only_reported_if_it_lowers_the_stream()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 8) with { ClientMaxBps = 4 * T.M });
        service.Acquire(T.Req(2, sourceMbps: 8) with { ClientMaxBps = 20 * T.M });
        var streams = Build(service).Streams.ToDictionary(t => t.UserName);

        Assert.Equal((4d, "FitsClientLimit", 4d), (streams["user1"].ClientMaxMbps, streams["user1"].Reason, streams["user1"].ReservedMbps));
        Assert.Equal((null, "FitsSource"), (streams["user2"].ClientMaxMbps, streams["user2"].Reason));
    }

    [Fact]
    public void No_matching_session_gives_null_playback()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));
        // Another session and another device of the same user do not match.
        var otherDevice = Session(1, 1, PlaybackMethod.DirectPlay) with { DeviceId = "other" };

        Assert.Null(Assert.Single(Build(service, null, Session(2, 1, PlaybackMethod.DirectPlay), otherDevice).Streams).Playback);
        Assert.Null(Assert.Single(Build(service).Streams).Playback);
    }

    [Fact]
    public void Session_playing_another_item_gives_null_playback()
    {
        var service = Service();
        service.Acquire(T.Req(1, item: 1, sourceMbps: 5));

        Assert.Null(Assert.Single(Build(service, null, Session(1, 2, PlaybackMethod.Transcode, false, 4_000_000)).Streams).Playback);
    }

    [Fact]
    public void Device_id_is_matched_case_sensitively()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));
        var upper = Session(1, 1, PlaybackMethod.DirectPlay) with { DeviceId = "DEV1" };

        Assert.Null(Assert.Single(Build(service, null, upper).Streams).Playback);
    }

    [Theory]
    [InlineData(754.9, 2710.0, 754L, 2710L)]
    [InlineData(754.0, null, 754L, null)]
    [InlineData(null, 2710.0, null, 2710L)]
    public void Position_and_runtime_are_whole_seconds_rounded_down(
        double? position, double? runtime, long? expectedPosition, long? expectedRuntime)
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));

        var stream = Assert.Single(
            Build(service, null, Session(1, 1, PlaybackMethod.DirectPlay, position: position, runtime: runtime)).Streams);

        Assert.Equal((expectedPosition, expectedRuntime, false), (stream.PositionSeconds, stream.RuntimeSeconds, stream.Paused));
    }

    [Fact]
    public void Without_a_session_on_the_item_there_is_no_position()
    {
        var service = Service();
        service.Acquire(T.Req(1, item: 1, sourceMbps: 5));
        var otherItem = Session(1, 2, PlaybackMethod.DirectPlay, position: 10, runtime: 600, paused: true);

        foreach (var stream in new[] { Build(service, null, otherItem), Build(service) }.Select(s => Assert.Single(s.Streams)))
        {
            Assert.Equal(((long?)null, (long?)null, (bool?)null), (stream.PositionSeconds, stream.RuntimeSeconds, stream.Paused));
        }
    }

    [Fact]
    public void A_session_without_a_play_method_still_has_a_position()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));

        var stream = Assert.Single(Build(service, null, Session(1, 1, null, position: 10, runtime: 600)).Streams);

        Assert.Null(stream.Playback);
        Assert.Equal((10L, 600L), (stream.PositionSeconds, stream.RuntimeSeconds));
    }

    [Fact]
    public void A_session_with_a_play_method_wins_over_one_without()
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));

        var stream = Assert.Single(Build(
            service, null, Session(1, 1, null, position: 10), Session(1, 1, PlaybackMethod.DirectPlay, position: 20)).Streams);

        Assert.NotNull(stream.Playback);
        Assert.Equal(20L, stream.PositionSeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_paused_player_is_marked_also_on_an_inactive_stream(bool inactive)
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));
        service.Confirm(T.Sess(1), null, _now);
        _time.Advance(TimeSpan.FromMinutes(inactive ? 11 : 1));

        var stream = Assert.Single(Build(service, null, Session(1, 1, PlaybackMethod.DirectPlay, position: 10, paused: true)).Streams);

        Assert.Equal((inactive ? "Inactive" : "Active", (bool?)true, 10L), (stream.State, stream.Paused, stream.PositionSeconds));
    }

    [Theory]
    [InlineData(PlaybackMethod.DirectPlay, "DirectPlay")]
    [InlineData(PlaybackMethod.DirectStream, "DirectStream")]
    public void Direct_methods_have_no_target(PlaybackMethod method, string expected)
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 5));
        var playback = Assert.Single(Build(service, null, Session(1, 1, method)).Streams).Playback!;

        Assert.Equal(expected, playback.Method);
        Assert.Null(playback.VideoDirect);
        Assert.Null(playback.TargetMbps);
    }

    [Theory]
    [InlineData(false, 5_000_000L, 5d)]
    [InlineData(true, null, null)]
    public void Transcode_maps_video_direct_and_optional_target(bool videoDirect, long? targetBps, double? expectedMbps)
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 8));
        var playback = Assert.Single(Build(service, null, Session(1, 1, PlaybackMethod.Transcode, videoDirect, targetBps)).Streams).Playback!;

        Assert.Equal("Transcode", playback.Method);
        Assert.Equal(videoDirect, playback.VideoDirect);
        Assert.Equal(expectedMbps, playback.TargetMbps);
    }

    [Theory]
    [InlineData(3.0, 0.0, "FitsSource", 4, 3, 27)]
    [InlineData(12.0, 19.7, "LimitedByAvailable", 6, 6, 7.3)]
    [InlineData(12.0, 0.0, "CappedAtHighest", 10, 10, 27)]
    [InlineData(12.0, 25.0, "MinimumApplied", 4, 4, 2)]
    [InlineData(null, 0.0, "BitrateUnknown", 10, 10, 27)]
    public void Stream_maps_reason_limit_reservation_and_available_at_start(
        double? source, double measured, string reason, double limit, double reserved, double available)
    {
        var service = Service(c => c.MeasurementUrl = Url);
        _meter.Record(Url, (long)(measured * T.M), _now, _now);
        service.Acquire(T.Req(1) with { SourceBps = (long?)(source * T.M) });

        var stream = Assert.Single(Build(service).Streams);

        Assert.Equal(reason, stream.Reason);
        Assert.Equal(limit, stream.LimitMbps);
        Assert.Equal(reserved, stream.ReservedMbps);
        Assert.Equal(available, stream.AvailableAtStartMbps);
    }

    [Fact]
    public void A_stream_that_was_already_running_has_no_limit_but_a_reservation_and_its_playback()
    {
        var service = Service();
        service.Adopt(T.Stream(1, transcodeMbps: 6) with { SourceBps = () => 12 * T.M });

        var stream = Assert.Single(Build(service, null, Session(1, 1, PlaybackMethod.Transcode, true, 6 * T.M)).Streams);

        Assert.Equal(("AlreadyRunning", (double?)null, 6d, 0d), (stream.Reason, stream.LimitMbps, stream.ReservedMbps, stream.AvailableAtStartMbps));
        Assert.Equal((12d, "Active", T.T0), (stream.SourceMbps, stream.State, stream.SinceUtc));
        Assert.Equal(6, stream.Playback!.TargetMbps);
    }

    [Fact]
    public void Upload_maps_all_segments_and_the_measurement()
    {
        var service = Service(c => c.MeasurementUrl = Url);
        _meter.Record(Url, 15 * T.M, _now, _now);
        service.Acquire(T.Req(1, sourceMbps: 12));
        _now = T.T0.AddSeconds(8);

        var status = Build(service);

        Assert.Equal(
            new UploadDto(30, 3, 10, 15, 0, 25, 2, new MeasurementDto("Valid", 15, 15, 8, 60)),
            status.Upload);
        Assert.Equal(10, status.HighestLimitMbps);
    }

    [Theory]
    [InlineData(true, true, 4d)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    public void Downloads_are_reported_while_the_plugin_is_active_also_without_a_limit(bool enabled, bool limit, double? minMbps)
    {
        var service = Service(c => (c.Enabled, c.LimitDownloads) = (enabled, limit));
        using var throttle = new DownloadThrottle(service, new DownloadMeter(), NullLogger<DownloadThrottle>.Instance);
        using var download = throttle.Open(Guid.NewGuid());

        var downloads = Build(service, throttle.Status()).Downloads;

        Assert.Equal(enabled, downloads is not null);
        if (downloads is not null)
        {
            Assert.Equal(minMbps, downloads.MinMbps);
            Assert.Equal((1, !limit), (downloads.ActiveCount, Assert.Single(downloads.Items).Unlimited));
        }
    }

    [Theory]
    [InlineData(6.8, 7d, 6.8, false)]
    [InlineData(18, 7d, 7, false)] // The budget just dropped, the average is still higher.
    [InlineData(18, 7d, 18, true)] // Not limited: the overload shows.
    [InlineData(18, null, 18, true)] // The budget cannot be calculated.
    public void Downloads_are_mapped_and_count_as_used_up_to_their_budget(double rate, double? budget, double used, bool failing)
    {
        var service = Service();
        service.Acquire(T.Req(1, sourceMbps: 10));

        var status = Build(service, Downloads(rate, budget, failing));

        var downloads = status.Downloads!;
        Assert.Equal(
            (0, rate, budget, budget is null ? null : (double?)8, (double?)4, (double?)20, failing),
            (downloads.ActiveCount, downloads.RateMbps, downloads.BudgetMbps, downloads.TargetMbps, downloads.MinMbps, downloads.MaxMbps, downloads.Failing));
        Assert.Empty(downloads.Items);
        Assert.Empty(downloads.Users);
        Assert.Equal(used, status.Upload!.DownloadsMbps);
        Assert.Equal(10 + used, status.Upload.UsedMbps, 2);
        Assert.Equal(17, status.Upload.AvailableMbps);
    }

    [Fact]
    public void A_movie_and_an_episode_download_are_mapped()
    {
        var anna = Guid.NewGuid();
        var (movie, episode) = (T.Item(3), T.Item(4));
        ItemDetails? Details(Guid id) =>
            id == movie ? new ItemDetails("Movie", null, null, null, movie, "mtag")
            : id == episode ? new ItemDetails("Pilot", "Series", 1, 2, Series, "stag")
            : null;
        var downloads = Downloads(
            8,
            16,
            items: new[]
            {
                Item(7, anna, 6_800_000, 7 * T.M, itemId: movie, progress: 0.6349),
                Item(8, anna, 1_200_000, 7 * T.M, itemId: episode),
            });

        var mapped = Build(Service(), downloads, Details, (anna, "Anna", null)).Downloads!;

        Assert.Equal(2, mapped.ActiveCount);
        Assert.Equal(
            new DownloadDto(
                "7", movie.ToString("N"), null, null, null, movie.ToString("N"), "mtag", "Movie",
                anna.ToString("N"), "Anna", "Phone", "Web", 6.8, 7, false, 63.4, T.T0),
            mapped.Items[0]);
        Assert.Equal(
            new DownloadDto(
                "8", episode.ToString("N"), "Series", 1, 2, Series.ToString("N"), "stag", "Pilot",
                anna.ToString("N"), "Anna", "Phone", "Web", 1.2, 7, false, null, T.T0),
            mapped.Items[1]);
    }

    [Fact]
    public void Each_user_gets_one_total_over_all_downloads()
    {
        var (anna, ben, exempt) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var downloads = Downloads(
            12,
            16,
            items: new[]
            {
                // Rounded once, after adding up: 0.01 and not 2 x 0.
                Item(1, anna, 4_000, 4 * T.M),
                Item(2, ben, 2 * T.M, 8 * T.M),
                Item(3, anna, 4_000, 4 * T.M),
                Item(4, exempt, 30 * T.M, null, unlimited: true),
                Item(5, exempt, 10 * T.M, null, unlimited: true),
            });

        var mapped = Build(Service(), downloads, null, (anna, "Anna", null), (exempt, "Eve", null)).Downloads!;

        Assert.Equal(
            new[]
            {
                new DownloadUserDto(anna.ToString("N"), "Anna", 2, 0.01, 8, false),
                // A user Jellyfin does not know (any more) has no name.
                new DownloadUserDto(ben.ToString("N"), string.Empty, 1, 2, 8, false),
                new DownloadUserDto(exempt.ToString("N"), "Eve", 2, 40, null, true),
            },
            mapped.Users);
        Assert.Equal(new double?[] { 4, 8, 4, null, null }, mapped.Items.Select(i => i.BudgetMbps));
    }

    [Theory]
    [InlineData(0.9996, 99.9)]
    [InlineData(1d, 100d)]
    [InlineData(0.63, 63d)]
    public void Progress_is_rounded_down(double progress, double percent)
    {
        var downloads = Downloads(1, 16, items: new[] { Item(1, Guid.NewGuid(), T.M, 16 * T.M, progress: progress) });

        Assert.Equal(percent, Assert.Single(Build(Service(), downloads).Downloads!.Items).ProgressPercent);
    }

    [Fact]
    public void A_user_with_a_download_that_is_not_limited_has_no_budget()
    {
        var anna = Guid.NewGuid();
        var downloads = Downloads(1, 16, true, Item(1, anna, T.M, null), Item(2, anna, T.M, 8 * T.M));

        Assert.Null(Assert.Single(Build(Service(), downloads).Downloads!.Users).BudgetMbps);
    }

    [Fact]
    public void A_download_without_user_and_title_is_not_looked_up()
    {
        var lookups = new List<Guid>();
        ItemDetails? Details(Guid id)
        {
            lookups.Add(id);
            return null;
        }

        var item = T.Item(2);
        var downloads = Downloads(0, 16, items: new[] { Item(1, Guid.Empty, 0, 8 * T.M), Item(2, Guid.Empty, 0, 8 * T.M, itemId: item) });

        var mapped = Build(Service(), downloads, Details).Downloads!;

        Assert.Equal(new[] { item }, lookups);
        Assert.All(mapped.Items, i =>
        {
            Assert.Equal(new string('0', 32), i.UserId);
            Assert.Equal(string.Empty, i.UserName);
            Assert.Null(i.ItemName);
            Assert.Null(i.ImageItemId);
        });
        Assert.Equal(2, Assert.Single(mapped.Users).ActiveCount);
    }

    [Fact]
    public void The_user_list_is_sorted_by_name_with_ids_without_dashes()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());

        var pairs = UploadShaperController.ToPairs(new[] { (first, "ben"), (second, "Anna") });

        Assert.Equal(new[] { ("Anna", second.ToString("N")), ("ben", first.ToString("N")) }, pairs.Select(p => (p.Name, p.Id)));
    }

    [Fact]
    public void Measurement_without_url_is_not_configured()
    {
        var upload = Build(Service()).Upload!;

        Assert.Equal(new MeasurementDto("NotConfigured", null, null, null, 60), upload.Measurement);
    }

    [Fact]
    public void Measurement_states_are_mapped()
    {
        var service = Service(c =>
        {
            c.MeasurementUrl = Url;
            c.AveragingWindowSeconds = 120;
        });
        MeasurementDto Measurement() => Build(service).Upload!.Measurement;

        Assert.Equal(new MeasurementDto("Waiting", null, null, null, 120), Measurement());

        _meter.RecordFailure(Url, MeasurementState.Unreachable);
        Assert.Equal(new MeasurementDto("Unreachable", null, null, null, 120), Measurement());

        _meter.Record(Url, 7 * T.M, T.T0, T.T0);
        Assert.Equal(new MeasurementDto("Valid", 7, 7, 0, 120), Measurement());

        _now = T.T0.AddSeconds(95);
        Assert.Equal(new MeasurementDto("Stale", null, 7, 95, 120), Measurement());

        _meter.RecordFailure(Url, MeasurementState.Unreachable);
        Assert.Equal(new MeasurementDto("Unreachable", null, 7, 95, 120), Measurement());

        _meter.RecordFailure(Url, MeasurementState.InvalidResponse);
        Assert.Equal(new MeasurementDto("InvalidResponse", null, 7, 95, 120), Measurement());
    }

    [Fact]
    public void Age_of_a_value_from_a_slightly_fast_source_clock_is_never_negative()
    {
        var service = Service(c => c.MeasurementUrl = Url);
        _meter.Record(Url, T.M, T.T0.AddSeconds(30), T.T0);

        Assert.Equal(0, Build(service).Upload!.Measurement.AgeSeconds);
    }

    [Fact]
    public void Uninitialized_service_has_no_upload()
    {
        var status = Build(new ReservationService(NullLogger<ReservationService>.Instance, _meter, new DownloadMeter()));

        Assert.Null(status.Upload);
        Assert.Empty(status.Streams);
    }

    [Theory]
    [InlineData(false, 30, null, null, 2.5, 3)]
    [InlineData(true, 30, 4.0, 6.0, 4, 6)]
    [InlineData(false, 2, null, null, 2, 2)]
    [InlineData(true, double.NaN, null, null, 0, 0)]
    public void Bandwidth_saver_shows_switch_and_resolved_limits(
        bool on, double capacity, double? stream, double? pool, double expectedStream, double expectedPool)
    {
        var service = Service(c =>
        {
            c.BandwidthSaver = on;
            c.UploadCapacityMbps = capacity;
            c.SafetyReserveMbps = 0;
            c.BandwidthSaverStreamMbps = stream;
            c.BandwidthSaverDownloadMbps = pool;
        });

        Assert.Equal(new BandwidthSaverDto(on, expectedStream, expectedPool), Build(service).BandwidthSaver);
    }

    [Fact]
    public void Without_a_configuration_there_is_no_saver_state()
    {
        var service = new ReservationService(NullLogger<ReservationService>.Instance, _meter, new DownloadMeter(), () => _now);

        Assert.Null(Build(service).BandwidthSaver);
    }

    [Fact]
    public void A_card_knows_whether_its_session_plays_and_can_be_restarted()
    {
        var service = Service();
        foreach (var n in new[] { 1, 2, 3 })
        {
            service.Acquire(T.Req(n, sourceMbps: 4));
        }

        RemoteStreamDto Remote(int session, int item, string? blocked) =>
            new("user", "device", null, null, null, "title", T.Sess(session).ToString(), T.Item(item).ToString("N"), blocked);

        var status = UploadShaperController.BuildStatus(
            service, 0, Array.Empty<(Guid, string, int?)>(), _ => null, Array.Empty<PlaybackSession>(), _now,
            remoteStreams: new[] { Remote(1, 1, null), Remote(2, 1, "Paused"), Remote(3, 2, "Paused") });

        var streams = status.Streams.ToDictionary(s => s.UserName, s => (s.Playing, s.RestartBlocked));
        Assert.Equal((true, (string?)null), streams["user1"]);
        Assert.Equal((true, "Paused"), streams["user2"]);
        // The session plays something else.
        Assert.Equal((false, (string?)null), streams["user3"]);
        Assert.All(Build(service).Streams, s => Assert.False(s.Playing));
    }

    [Fact]
    public void Remote_streams_are_passed_on_and_null_stays_null()
    {
        var streams = new[] { new RemoteStreamDto("Anna", "TV", null, null, null, "Movie", "key", "item") };
        var status = UploadShaperController.BuildStatus(
            Service(), 0, Array.Empty<(Guid, string, int?)>(), _ => null, Array.Empty<PlaybackSession>(), _now, remoteStreams: streams);

        Assert.Same(streams, status.RemoteStreams);
        Assert.Null(Build(Service()).RemoteStreams);
    }
}
