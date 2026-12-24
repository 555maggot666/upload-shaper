using System.Xml.Serialization;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

public class ConfigValidatorTests
{
    private const long M = 1_000_000;

    private const string CapacityError = "Upload capacity must be greater than 0 Mbps.";
    private const string ReserveError = "Safety reserve must be 0 Mbps or more and lower than the upload capacity.";
    private const string NoLimitError = "Add at least one stream limit.";
    private const string LimitError = "Each stream limit must be greater than 0 Mbps.";
    private const string CapacityBelowLimitError = "Upload capacity must not be lower than the lowest stream limit.";
    private const string UrlError = "Measurement URL must be a valid http or https address.";
    private const string WindowError = "Averaging window must be between 10 and 3600 seconds.";
    private const string GraceError = "Grace period must not be negative.";

    private static readonly XmlSerializer Serializer = new(typeof(PluginConfiguration));

    private static PluginConfiguration Load(string xml) => (PluginConfiguration)Serializer.Deserialize(new StringReader(xml))!;

    private static void AssertError(PluginConfiguration config, string error)
    {
        var result = ConfigValidator.Validate(config);
        Assert.Null(result.Settings);
        Assert.Equal(error, Assert.Single(result.Errors));
    }

    private static AllocatorSettings Valid(PluginConfiguration config)
    {
        var result = ConfigValidator.Validate(config);
        Assert.Empty(result.Errors);
        return result.Settings!;
    }

    private static void AssertDefaults(PluginConfiguration config)
    {
        Assert.True(config.Enabled);
        Assert.Equal(30, config.UploadCapacityMbps);
        Assert.Equal(3, config.SafetyReserveMbps);
        Assert.Equal(new[] { 10.0, 6, 4 }, config.LimitsMbps);
        Assert.Equal(string.Empty, config.MeasurementUrl);
        Assert.Equal(60, config.AveragingWindowSeconds);
    }

    [Fact]
    public void Default_configuration_is_valid()
    {
        var config = new PluginConfiguration();
        AssertDefaults(config);
        Assert.Equal(30, config.GraceSeconds);

        var s = Valid(config);
        Assert.Equal(30 * M, s.CapacityBps);
        Assert.Equal(3 * M, s.SafetyReserveBps);
        Assert.Equal(new[] { 10 * M, 6 * M, 4 * M }, s.LimitsBps);
        Assert.Equal(TimeSpan.FromSeconds(60), s.AveragingWindow);
        Assert.Equal(TimeSpan.FromSeconds(30), s.Grace);
    }

    [Fact]
    public void Limits_are_rounded_sorted_descending_and_distinct()
    {
        var s = Valid(new PluginConfiguration { LimitsMbps = new[] { 0.1 + 0.2, 4, 10, 1.0000004, 4 }, UploadCapacityMbps = 8.1 });
        Assert.Equal(new[] { 10 * M, 4 * M, 1 * M, 300_000L }, s.LimitsBps);
        Assert.Equal(8_100_000L, s.CapacityBps);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0.0000004)] // rounds to 0 bit/s
    public void Capacity_must_be_positive(double capacity) =>
        AssertError(new PluginConfiguration { UploadCapacityMbps = capacity }, CapacityError);

    [Theory]
    [InlineData(-1)]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(double.NaN)]
    public void Reserve_must_be_between_zero_and_capacity(double reserve) =>
        AssertError(new PluginConfiguration { SafetyReserveMbps = reserve }, ReserveError);

    [Fact]
    public void Zero_reserve_is_valid() =>
        Assert.Equal(0, Valid(new PluginConfiguration { SafetyReserveMbps = 0 }).SafetyReserveBps);

    [Fact]
    public void Limits_must_not_be_empty()
    {
        AssertError(new PluginConfiguration { LimitsMbps = Array.Empty<double>() }, NoLimitError);
        AssertError(new PluginConfiguration { LimitsMbps = null! }, NoLimitError);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Each_limit_must_be_positive(double bad) =>
        AssertError(new PluginConfiguration { LimitsMbps = new[] { 10, bad, bad } }, LimitError);

    [Fact]
    public void Capacity_must_cover_the_lowest_limit()
    {
        AssertError(new PluginConfiguration { UploadCapacityMbps = 3.9, SafetyReserveMbps = 0 }, CapacityBelowLimitError);
        Valid(new PluginConfiguration { UploadCapacityMbps = 4, SafetyReserveMbps = 0 });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("http://router.test/upload.json")]
    [InlineData(" https://user:pw@10.0.0.1:8443/x?token=1 ")]
    public void Measurement_url_may_be_empty_or_http(string? url) =>
        Valid(new PluginConfiguration { MeasurementUrl = url! });

    [Theory]
    [InlineData("router.test/upload.json")]
    [InlineData("/upload.json")]
    [InlineData("ftp://router.test/upload.json")]
    [InlineData("file:///etc/hosts")]
    [InlineData("http://")]
    public void Measurement_url_must_be_absolute_http(string url) =>
        AssertError(new PluginConfiguration { MeasurementUrl = url }, UrlError);

    [Theory]
    [InlineData(9)]
    [InlineData(3601)]
    public void Window_outside_range_is_an_error(int seconds) =>
        AssertError(new PluginConfiguration { AveragingWindowSeconds = seconds }, WindowError);

    [Theory]
    [InlineData(10)]
    [InlineData(3600)]
    public void Window_bounds_are_valid(int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Valid(new PluginConfiguration { AveragingWindowSeconds = seconds }).AveragingWindow);

    [Fact]
    public void Grace_must_not_be_negative()
    {
        AssertError(new PluginConfiguration { GraceSeconds = -1 }, GraceError);
        Assert.Equal(TimeSpan.Zero, Valid(new PluginConfiguration { GraceSeconds = 0 }).Grace);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(10, 10)]
    [InlineData(1440, 1440)]
    public void Paused_streams_are_released_after_the_configured_minutes(int minutes, int? expected) =>
        Assert.Equal(
            expected is { } value ? TimeSpan.FromMinutes(value) : (TimeSpan?)null,
            Valid(new PluginConfiguration { ReleasePausedAfterMinutes = minutes }).ReleasePausedAfter);

    [Theory]
    [InlineData(-1)]
    [InlineData(1441)]
    public void Release_of_paused_streams_outside_range_is_an_error(int minutes) =>
        AssertError(
            new PluginConfiguration { ReleasePausedAfterMinutes = minutes },
            "Release paused streams after must be a whole number of minutes from 0 to 1440.");

    [Fact]
    public void Values_above_the_limits_of_the_config_page_are_errors()
    {
        AssertError(new PluginConfiguration { UploadCapacityMbps = 100_001 }, "Upload capacity must not exceed 100,000 Mbps.");
        AssertError(new PluginConfiguration { LimitsMbps = new double[] { 100_001, 4 } }, "Each stream limit must not exceed 100,000 Mbps.");
        AssertError(new PluginConfiguration { GraceSeconds = 86_401 }, "Enter a whole number of seconds from 0 to 86400.");
        Valid(new PluginConfiguration { UploadCapacityMbps = 100_000, LimitsMbps = new double[] { 100_000 }, GraceSeconds = 86_400 });
    }

    private static DownloadSettings? ValidDownloads(PluginConfiguration config)
    {
        var result = ConfigValidator.Validate(config);
        Assert.Empty(result.Errors);
        return result.Downloads;
    }

    [Theory]
    [InlineData(30, null, null, 4, 20)]
    [InlineData(10, null, null, 4, 10)]
    [InlineData(30, null, 2.0, 2, 2)]
    [InlineData(30, 25.0, 30.0, 25, 30)]
    [InlineData(30, 20.0, null, 20, 20)]
    public void Unset_download_bounds_follow_the_capacity(double capacity, double? min, double? max, long expectedMin, long expectedMax) =>
        Assert.Equal(
            new DownloadSettings(expectedMin * M, expectedMax * M),
            ValidDownloads(new PluginConfiguration { UploadCapacityMbps = capacity, DownloadMinMbps = min, DownloadMaxMbps = max }));

    [Theory]
    [InlineData(0.0, null, "Minimum must be greater than 0 Mbps.")]
    [InlineData(-1.0, null, "Minimum must be greater than 0 Mbps.")]
    [InlineData(0.0000004, null, "Minimum must be greater than 0 Mbps.")]
    [InlineData(double.NaN, null, "Minimum must be greater than 0 Mbps.")]
    [InlineData(null, 0.0, "Maximum must be greater than 0 Mbps.")]
    [InlineData(null, -1.0, "Maximum must be greater than 0 Mbps.")]
    [InlineData(null, double.NaN, "Maximum must be greater than 0 Mbps.")]
    [InlineData(2.0, 0.0, "Maximum must be greater than 0 Mbps.")]
    [InlineData(21.0, null, "Minimum must not exceed the maximum.")]
    [InlineData(5.0, 4.0, "Minimum must not exceed the maximum.")]
    [InlineData(null, 31.0, "Maximum must not exceed the upload capacity.")]
    public void Download_bounds_are_only_checked_while_downloads_are_limited(double? min, double? max, string error)
    {
        AssertError(new PluginConfiguration { DownloadMinMbps = min, DownloadMaxMbps = max }, error);
        Assert.Null(ValidDownloads(new PluginConfiguration { DownloadMinMbps = min, DownloadMaxMbps = max, LimitDownloads = false }));
    }

    [Fact]
    public void Downloads_are_not_limited_when_switched_off() =>
        Assert.Null(ValidDownloads(new PluginConfiguration { LimitDownloads = false }));

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public void Configuration_file_without_download_settings_loads_with_defaults(int capacity)
    {
        var config = Load($"""
            <?xml version="1.0" encoding="utf-8"?>
            <PluginConfiguration>
              <Enabled>true</Enabled>
              <UploadCapacityMbps>{capacity}</UploadCapacityMbps>
              <SafetyReserveMbps>3</SafetyReserveMbps>
              <LimitsMbps>
                <Mbps>6</Mbps>
                <Mbps>4</Mbps>
              </LimitsMbps>
              <MeasurementUrl />
              <AveragingWindowSeconds>60</AveragingWindowSeconds>
              <GraceSeconds>30</GraceSeconds>
            </PluginConfiguration>
            """);

        Assert.True(config.LimitDownloads);
        Assert.Null(config.DownloadMinMbps);
        Assert.Null(config.DownloadMaxMbps);
        Assert.Equal(new DownloadSettings(4 * M, Math.Min(20, capacity) * M), ValidDownloads(config));
    }

    [Fact]
    public void All_errors_are_reported_together()
    {
        var result = ConfigValidator.Validate(new PluginConfiguration
        {
            UploadCapacityMbps = 0,
            SafetyReserveMbps = -1,
            LimitsMbps = new double[] { 0 },
            MeasurementUrl = "nope",
            AveragingWindowSeconds = 0,
            GraceSeconds = -1,
        });

        Assert.Null(result.Settings);
        Assert.Equal(new[] { CapacityError, ReserveError, LimitError, UrlError, WindowError, GraceError }, result.Errors);
    }

    [Fact]
    public void Xml_roundtrip_preserves_values_without_duplicating_defaults()
    {
        var original = new PluginConfiguration
        {
            Enabled = false,
            UploadCapacityMbps = 42.5,
            SafetyReserveMbps = 1.5,
            LimitsMbps = new double[] { 8, 2.5 },
            MeasurementUrl = "http://router.test/upload.json",
            AveragingWindowSeconds = 90,
            GraceSeconds = 45,
            LimitDownloads = false,
            DownloadMinMbps = 2.5,
            UnlimitedDownloadUserIds = new[] { "0123456789abcdef0123456789abcdef" },
        };
        using var writer = new StringWriter();
        Serializer.Serialize(writer, original);
        var xml = writer.ToString();
        Assert.Contains("<LimitsMbps>", xml);
        Assert.Contains("<Mbps>8</Mbps>", xml);

        var copy = Load(xml);
        Assert.False(copy.Enabled);
        Assert.Equal(42.5, copy.UploadCapacityMbps);
        Assert.Equal(1.5, copy.SafetyReserveMbps);
        Assert.Equal(new[] { 8.0, 2.5 }, copy.LimitsMbps);
        Assert.Equal("http://router.test/upload.json", copy.MeasurementUrl);
        Assert.Equal(90, copy.AveragingWindowSeconds);
        Assert.Equal(45, copy.GraceSeconds);
        Assert.False(copy.LimitDownloads);
        Assert.Equal(2.5, copy.DownloadMinMbps);
        Assert.Null(copy.DownloadMaxMbps);
        Assert.Contains("<UserId>0123456789abcdef0123456789abcdef</UserId>", xml);
        Assert.Equal(original.UnlimitedDownloadUserIds, copy.UnlimitedDownloadUserIds);
    }

    [Fact]
    public void Configuration_file_without_unlimited_users_loads_with_none()
    {
        var config = Load("""
            <?xml version="1.0" encoding="utf-8"?>
            <PluginConfiguration>
              <Enabled>true</Enabled>
              <UploadCapacityMbps>30</UploadCapacityMbps>
              <SafetyReserveMbps>3</SafetyReserveMbps>
              <LimitsMbps>
                <Mbps>10</Mbps>
              </LimitsMbps>
              <MeasurementUrl />
              <AveragingWindowSeconds>60</AveragingWindowSeconds>
              <GraceSeconds>30</GraceSeconds>
              <LimitDownloads>true</LimitDownloads>
              <DownloadMinMbps>5</DownloadMinMbps>
            </PluginConfiguration>
            """);

        Assert.Empty(config.UnlimitedDownloadUserIds);
        Assert.Equal(new DownloadSettings(5 * M, 20 * M), ValidDownloads(config));
    }

    [Fact]
    public void Unreadable_and_all_zero_user_ids_are_ignored()
    {
        var id = Guid.NewGuid();
        var ids = new[] { id.ToString("N"), id.ToString("D").ToUpperInvariant(), "nope", string.Empty, null!, Guid.Empty.ToString("N") };

        Assert.Equal(new[] { id }, ConfigValidator.ParseUserIds(ids));
        Assert.Empty(ConfigValidator.ParseUserIds(null));
        Assert.Empty(ConfigValidator.ParseUserIds(Array.Empty<string>()));
        Valid(new PluginConfiguration { UnlimitedDownloadUserIds = ids });
    }

    [Theory]
    [InlineData(30)]
    [InlineData(45)]
    public void Configuration_file_with_unknown_elements_loads_with_valid_settings(int grace)
    {
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <Enabled>true</Enabled>
              <UnknownSetting>Value</UnknownSetting>
              <UnknownList>
                <Mbps>10</Mbps>
                <Mbps>6</Mbps>
              </UnknownList>
              <GraceSeconds>{grace}</GraceSeconds>
            </PluginConfiguration>
            """;

        var config = Load(xml);

        AssertDefaults(config);
        Assert.Equal(grace, config.GraceSeconds);
        Assert.Equal(TimeSpan.FromSeconds(grace), Valid(config).Grace);
    }

    [Fact]
    public void The_bandwidth_saver_is_off_by_default_and_changes_nothing()
    {
        var config = new PluginConfiguration();

        Assert.False(config.BandwidthSaver);
        Assert.Null(Valid(config).FixedLimitBps);
        Assert.Equal((2.5, 3d), ConfigValidator.SaverMbps(config));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_bandwidth_saver_fixes_the_stream_limit_and_the_download_pool(bool limitDownloads)
    {
        var config = new PluginConfiguration { BandwidthSaver = true, LimitDownloads = limitDownloads };

        Assert.Equal(2_500_000, Valid(config).FixedLimitBps);
        Assert.Equal(new DownloadSettings(3 * M, 3 * M), ValidDownloads(config));

        config.BandwidthSaverStreamMbps = 1.5;
        config.BandwidthSaverDownloadMbps = 30;
        Assert.Equal(1_500_000, Valid(config).FixedLimitBps);
        Assert.Equal(new DownloadSettings(30 * M, 30 * M), ValidDownloads(config));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bandwidth_saver_values_are_checked_also_while_it_is_off(bool on)
    {
        PluginConfiguration With(double? stream = null, double? pool = null) =>
            new() { BandwidthSaver = on, BandwidthSaverStreamMbps = stream, BandwidthSaverDownloadMbps = pool };

        foreach (var value in new[] { 0, -1, 0.0000004, double.NaN })
        {
            AssertError(With(stream: value), "Limit per new stream must be greater than 0 Mbps.");
            AssertError(With(pool: value), "Download pool must be greater than 0 Mbps.");
        }

        foreach (var value in new[] { 30.1, double.PositiveInfinity })
        {
            AssertError(With(stream: value), "Limit per new stream must not exceed the upload capacity.");
            AssertError(With(pool: value), "Download pool must not exceed the upload capacity.");
        }

        Valid(With(30, 30));
    }

    [Fact]
    public void Unset_bandwidth_saver_values_follow_a_small_capacity()
    {
        var config = new PluginConfiguration
        {
            UploadCapacityMbps = 2,
            SafetyReserveMbps = 0,
            LimitsMbps = new[] { 1.0 },
            BandwidthSaver = true,
        };

        Assert.Equal(2 * M, Valid(config).FixedLimitBps);
        Assert.Equal(new DownloadSettings(2 * M, 2 * M), ValidDownloads(config));
    }

    [Fact]
    public void Configuration_file_without_bandwidth_saver_settings_loads_with_the_saver_off()
    {
        var config = Load("""
            <?xml version="1.0" encoding="utf-8"?>
            <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <Enabled>true</Enabled>
              <UploadCapacityMbps>2</UploadCapacityMbps>
              <SafetyReserveMbps>0</SafetyReserveMbps>
              <LimitsMbps>
                <Mbps>1</Mbps>
              </LimitsMbps>
              <MeasurementUrl />
              <AveragingWindowSeconds>60</AveragingWindowSeconds>
              <GraceSeconds>30</GraceSeconds>
              <LimitDownloads>true</LimitDownloads>
              <DownloadMinMbps xsi:nil="true" />
              <DownloadMaxMbps xsi:nil="true" />
              <UnlimitedDownloadUserIds />
            </PluginConfiguration>
            """);

        Assert.False(config.BandwidthSaver);
        Assert.Null(config.BandwidthSaverStreamMbps);
        Assert.Null(config.BandwidthSaverDownloadMbps);
        Assert.Null(Valid(config).FixedLimitBps);
    }

    [Fact]
    public void Bandwidth_saver_settings_survive_saving_and_loading()
    {
        var original = new PluginConfiguration { BandwidthSaver = true, BandwidthSaverStreamMbps = 1.5, BandwidthSaverDownloadMbps = 2 };
        using var writer = new StringWriter();
        Serializer.Serialize(writer, original);

        var copy = Load(writer.ToString());

        Assert.Equal((true, 1.5, 2d), (copy.BandwidthSaver, copy.BandwidthSaverStreamMbps, copy.BandwidthSaverDownloadMbps));
    }
}
