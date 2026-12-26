using System.Net;
using System.Reflection;
using System.Xml.Serialization;
using Jellyfin.Plugin.UploadShaper.Configuration;
using Jellyfin.Plugin.UploadShaper.Core;
using Jellyfin.Plugin.UploadShaper.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.UploadShaper.Tests;

/// <summary>The real <see cref="Plugin"/> with its configuration file in a temporary folder.</summary>
[Collection(PluginConfigurationTests.Collection)]
public sealed class PluginConfigurationTests : IDisposable
{
    /// <summary><see cref="Plugin.Instance"/> is static: every test class that creates a plugin belongs here.</summary>
    public const string Collection = "Plugin";

    private readonly string _directory = Directory.CreateTempSubdirectory("us-config-").FullName;
    private bool _diskFull;
    private readonly ManualTime _time = new();
    private readonly FakeSessions _sessions = new();
    private readonly FakeLookup _lookup = new();
    private readonly ListLogger<ReservationService> _log = new();

    public void Dispose() => Directory.Delete(_directory, true);

    /// <summary>A plugin as the server creates it at its start, and every configuration it announces.</summary>
    private (Plugin Plugin, List<bool> Announced) Start()
    {
        var plugin = Create(_directory, () => _diskFull);
        var announced = new List<bool>();
        plugin.ConfigurationChanged += (_, c) => announced.Add(((PluginConfiguration)c).BandwidthSaver);
        return (plugin, announced);
    }

    internal static Plugin Create(string directory, Func<bool>? diskFull = null)
    {
        var paths = Fake.Create<IApplicationPaths>((method, _) => method.ReturnType == typeof(string) ? directory : null);
        var xml = Fake.Create<IXmlSerializer>((method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IXmlSerializer.DeserializeFromFile):
                    using (var input = File.OpenRead((string)args[1]!))
                    {
                        return new XmlSerializer((Type)args[0]!).Deserialize(input);
                    }

                case nameof(IXmlSerializer.SerializeToFile):
                    if (diskFull?.Invoke() == true)
                    {
                        throw new IOException("disk full");
                    }

                    using (var output = File.Create((string)args[1]!))
                    {
                        new XmlSerializer(args[0]!.GetType()).Serialize(output, args[0]);
                    }

                    return null;
                default:
                    throw new NotSupportedException(method.Name);
            }
        });
        return new Plugin(paths, xml);
    }

    private static string Xml(PluginConfiguration config)
    {
        using var writer = new StringWriter();
        new XmlSerializer(typeof(PluginConfiguration)).Serialize(writer, config);
        return writer.ToString();
    }

    [Fact]
    public void The_switch_is_stored_announced_and_survives_a_restart()
    {
        var (plugin, announced) = Start();

        Assert.False(plugin.SetBandwidthSaver(false));
        Assert.True(plugin.SetBandwidthSaver(true));
        Assert.False(plugin.SetBandwidthSaver(true));

        Assert.True(plugin.Configuration.BandwidthSaver);
        Assert.Equal(new[] { true }, announced);
        Assert.True(Start().Plugin.Configuration.BandwidthSaver);
    }

    [Fact]
    public void A_switch_that_cannot_be_stored_changes_nothing()
    {
        var (plugin, announced) = Start();
        var before = plugin.Configuration;
        _diskFull = true;

        Assert.Throws<IOException>(() => plugin.SetBandwidthSaver(true));

        Assert.Same(before, plugin.Configuration);
        Assert.False(before.BandwidthSaver);
        Assert.Empty(announced);
        Assert.False(Start().Plugin.Configuration.BandwidthSaver);
    }

    [Fact]
    public void A_normal_save_that_cannot_be_stored_leaves_nothing_for_the_switch_to_store()
    {
        var (plugin, announced) = Start();
        var before = plugin.Configuration;
        _diskFull = true;

        Assert.Throws<IOException>(() => plugin.UpdateConfiguration(new PluginConfiguration { UploadCapacityMbps = 50 }));

        Assert.Same(before, plugin.Configuration);
        Assert.Empty(announced);
        _diskFull = false;
        plugin.SetBandwidthSaver(true);
        Assert.Equal(before.UploadCapacityMbps, Start().Plugin.Configuration.UploadCapacityMbps);
    }

    [Fact]
    public async Task The_service_applies_the_switch_at_its_start_and_on_every_change()
    {
        var (plugin, _) = Start();
        var (service, reservations) = await StartService();
        using (service)
        {
            Assert.Equal(10, reservations.Acquire(T.Req(1, sourceMbps: 12))!.Mbps());

            plugin.SetBandwidthSaver(true);

            Assert.Equal(2_500_000, reservations.Acquire(T.Req(2, sourceMbps: 12))!.LimitBps);
            await service.StopAsync(CancellationToken.None);
        }

        // After a server restart the stored switch counts.
        Start();
        var (restarted, restartedReservations) = await StartService();
        using (restarted)
        {
            Assert.Equal(2_500_000, restartedReservations.Acquire(T.Req(1, sourceMbps: 12))!.LimitBps);
            await restarted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Configuration_file_without_a_pause_setting_releases_paused_streams_after_10_minutes()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <PluginConfiguration>
              <Enabled>true</Enabled>
              <UploadCapacityMbps>40</UploadCapacityMbps>
              <GraceSeconds>45</GraceSeconds>
              <BandwidthSaver>true</BandwidthSaver>
            </PluginConfiguration>
            """;
        using var reader = new StringReader(xml);
        var config = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;

        Assert.Equal((10, 45, true), (config.ReleasePausedAfterMinutes, config.GraceSeconds, config.BandwidthSaver));
        Assert.Equal(TimeSpan.FromMinutes(10), ConfigValidator.Validate(config).Settings!.ReleasePausedAfter);

        config.ReleasePausedAfterMinutes = 0;
        using var saved = new StringReader(Xml(config));
        var copy = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(saved)!;
        Assert.Equal(0, copy.ReleasePausedAfterMinutes);
    }

    // The start event never says "paused", so the session's state counts.
    [Theory]
    [InlineData(true, ReservationState.Inactive)]
    [InlineData(false, ReservationState.Active)]
    public async Task A_progress_report_tells_the_reservations_whether_the_session_is_paused(bool paused, ReservationState expected)
    {
        var (service, reservations) = await Run();
        using var running = service;
        reservations.Acquire(T.Req(1));
        var session = _sessions.Add(1);
        session.PlayState.IsPaused = paused;

        _sessions.Progress!(null, new PlaybackProgressEventArgs { Session = session, DeviceId = session.DeviceId });
        _time.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(expected, Assert.Single(reservations.Snapshot()!.Reservations).State);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    public async Task The_next_episode_stays_reserved_through_a_late_stop_of_the_previous_one(int graceSeconds)
    {
        var (service, reservations) = await Run(graceSeconds);
        using var running = service;
        var session = _sessions.Add(1, playing: false);
        reservations.Acquire(T.Req(1, 2, 12));
        Plays(session, 2);
        _sessions.Start!(null, Report(session, 2, "ep2"));
        _time.Advance(TimeSpan.FromSeconds(100));
        var start = _time.GetUtcNow();
        void At(double seconds) => _time.Advance(start + TimeSpan.FromSeconds(seconds) - _time.GetUtcNow());

        reservations.Acquire(T.Req(1, 3, 12));
        At(0.112);
        Plays(session, 3);
        _sessions.Start!(null, Report(session, 3, "ep3"));
        At(1.484);
        // The late stop of the previous episode empties the session.
        session.NowPlayingItem = null;
        _sessions.Stopped!(null, Stop(session, 2, "ep2"));
        At(5.03);
        reservations.Sweep(service.PlayingSessions);

        At(10.035);
        var reservation = Assert.Single(reservations.Snapshot()!.Reservations);
        Assert.Equal((T.Item(3), (long?)(10 * T.M), 10 * T.M), (reservation.ItemId, reservation.LimitBps, reservation.ReservedBps));

        At(13);
        Plays(session, 3);
        _sessions.Progress!(null, Report(session, 3, "ep3"));
        At(120);
        reservations.Sweep(service.PlayingSessions);

        Assert.Equal((T.Item(3), ReservationState.Active), reservations.Snapshot()!.Reservations.Select(t => (t.ItemId, t.State)).Single());
        Assert.Contains("title item2", Assert.Single(_log.Entries, e => e.Message.StartsWith("Upload Shaper: Stream limit released", StringComparison.Ordinal)).Message);
        Assert.Empty(TakenOver());
    }

    // The client is silent for so long that the orphan wait releases the episode.
    [Theory]
    [InlineData(5)]
    [InlineData(30)]
    public async Task The_next_episode_gets_its_limit_back_when_it_reports_after_the_orphan_release(int graceSeconds)
    {
        var (service, reservations) = await Run(graceSeconds);
        using var running = service;
        var session = _sessions.Add(1, playing: false);
        reservations.Acquire(T.Req(1, 2, 12));
        Plays(session, 2);
        _sessions.Start!(null, Report(session, 2, "ep2"));
        _time.Advance(TimeSpan.FromSeconds(100));
        reservations.Acquire(T.Req(1, 3, 12));
        Plays(session, 3);
        _sessions.Start!(null, Report(session, 3, "ep3"));
        session.NowPlayingItem = null;
        _sessions.Stopped!(null, Stop(session, 2, "ep2"));
        // For 30 seconds after its start the new play still counts as playing.
        _time.Advance(TimeSpan.FromSeconds(31));
        reservations.Sweep(service.PlayingSessions);
        _time.Advance(TimeSpan.FromSeconds(35));
        Assert.Empty(reservations.Snapshot()!.Reservations);

        Plays(session, 3);
        _sessions.Progress!(null, Report(session, 3, "ep3"));

        var reservation = Assert.Single(reservations.Snapshot()!.Reservations);
        Assert.Equal((T.Item(3), (long?)(10 * T.M)), (reservation.ItemId, reservation.LimitBps));
    }

    [Fact]
    public async Task A_lost_session_end_does_not_block_the_takeover()
    {
        var (service, reservations) = await Run();
        using var running = service;
        var session = _sessions.Add(1);
        reservations.Acquire(T.Req(1));
        Plays(session, 1);
        _sessions.Start!(null, Report(session, 1));

        // The last report is as recent as the disconnect.
        _sessions.Ended!(null, new SessionEventArgs { SessionInfo = session });
        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Empty(reservations.Snapshot()!.Reservations);
        reservations.Sweep(service.PlayingSessions);

        Assert.Equal(10 * T.M, Assert.Single(reservations.Snapshot()!.Reservations).LimitBps);
    }

    // The session still shows the stopped item, so the id of the report about another one must not lift its block.
    [Fact]
    public async Task The_play_id_of_a_report_about_another_item_is_not_used()
    {
        var (service, reservations) = await Run(0);
        using var running = service;
        var session = _sessions.Add(1);
        Plays(session, 1);
        _sessions.Stopped!(null, Stop(session, 1, "a"));

        _sessions.Progress!(null, Report(session, 2, "b"));

        Assert.Empty(reservations.Snapshot()!.Reservations);
    }

    [Theory]
    [InlineData(true, 12)]
    [InlineData(false, 0)]
    public async Task Only_a_start_report_keeps_a_taken_over_stream_out_of_the_measurement(bool start, long otherMbps)
    {
        var meter = new UploadMeter();
        const string url = "http://meter.test/upload";
        var (service, reservations) = await Run(meter: meter, measurementUrl: url);
        using var running = service;
        meter.Record(url, 12 * T.M, _time.GetUtcNow(), _time.GetUtcNow());
        _lookup.SourceBps = 12 * T.M;
        var session = _sessions.Add(1);
        Plays(session, 1);

        (start ? _sessions.Start : _sessions.Progress)!(null, Report(session, 1));

        // No limit known, so the 12 Mbps source is reserved; a new stream takes nothing out of the measurement.
        Assert.Equal((12 * T.M, otherMbps * T.M), (reservations.Snapshot()!.Usage.ReservedBps, reservations.Snapshot()!.Usage.OtherBps));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not an address")]
    public void An_unreadable_address_of_a_playing_session_is_warned_about_once(string? endPoint)
    {
        var log = new ListLogger<ReservationSweepService>();
        using var service = Sweeper(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()), log);
        _sessions.Add(1, endPoint);
        _sessions.Add(2, endPoint: "", playing: false);

        service.PlayingSessions();
        Assert.False(service.PlayingSessions()[T.Sess(1)].IsRemote);

        var warning = Assert.Single(log.Entries).Message;
        Assert.Contains($"user user1, device device1: '{endPoint ?? "(null)"}'", warning);
    }

    [Fact]
    public void A_failing_remote_check_keeps_the_session_in_the_reconciliation()
    {
        var log = new ListLogger<ReservationSweepService>();
        using var service = Sweeper(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()), log);
        _lookup.RemoteThrows = true;
        _sessions.Add(1);
        _sessions.Add(2);

        var playing = service.PlayingSessions();
        service.PlayingSessions();

        Assert.Equal(new[] { false, false }, playing.Values.Select(p => p.IsRemote));
        Assert.Contains("user user1, device device1", Assert.Single(log.Entries).Message);
    }

    [Fact]
    public async Task A_failing_takeover_neither_skips_the_others_nor_floods_the_log()
    {
        Start().Plugin.UpdateConfiguration(new PluginConfiguration());
        var reservations = new ReservationService(new BrokenLogger(), new UploadMeter(), new DownloadMeter());
        var log = new ListLogger<ReservationSweepService>();
        using var service = Sweeper(reservations, log);
        await service.StartAsync(CancellationToken.None);
        await _sessions.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var first = _sessions.Add(1);
        var second = _sessions.Add(2);

        reservations.Sweep(service.PlayingSessions);

        Assert.Equal(2, reservations.Snapshot()!.Reservations.Count);
        Assert.Contains("broken log", reservations.RuntimeError);

        // The same failure in an event handler is logged once.
        foreach (var session in new[] { _sessions.Add(3), _sessions.Add(4) })
        {
            _sessions.Progress!(null, Report(session, 1));
        }

        Assert.Single(log.Entries);
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Of_two_sessions_with_one_user_and_device_a_remote_one_counts(bool remoteFirst)
    {
        using var service = Sweeper(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()));
        _lookup.LocalAddress = IPAddress.Parse("192.168.1.5");
        foreach (var remote in new[] { remoteFirst, !remoteFirst })
        {
            var session = _sessions.Add(1, remote ? FakeSessions.Remote : "192.168.1.5");
            Plays(session, remote ? 1 : 2);
            // The LAN one reported last.
            session.LastPlaybackCheckIn = _time.GetUtcNow().UtcDateTime.AddSeconds(remote ? -1 : 0);
        }

        Assert.Equal(T.Item(1), service.PlayingSessions()[T.Sess(1)].ItemId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task After_a_server_restart_a_playing_stream_is_taken_over_once(bool byEvent)
    {
        var (service, reservations) = await Run();
        using var running = service;
        _lookup.SourceBps = 12 * T.M;
        var session = _sessions.Add(1);
        session.PlayState.MediaSourceId = "source1";
        Plays(session, 1);

        if (byEvent)
        {
            _sessions.Progress!(null, Report(session, 1));
        }
        else
        {
            reservations.Sweep(service.PlayingSessions);
        }

        _sessions.Progress!(null, Report(session, 1));
        reservations.Sweep(service.PlayingSessions);

        var reservation = Assert.Single(reservations.Snapshot()!.Reservations);
        Assert.Equal(
            (T.Item(1), (long?)null, 12 * T.M, LimitReason.AlreadyRunning, ReservationState.Active),
            (reservation.ItemId, reservation.LimitBps, reservation.ReservedBps, reservation.Reason, reservation.State));
        Assert.Equal("source1", _lookup.LastMediaSourceId);
        Assert.Equal(
            "Upload Shaper: Running stream taken over: user user1, device device1, title item1, limit unknown, 12 Mbps reserved",
            Assert.Single(TakenOver()));
        Assert.Null(reservations.RuntimeError);
    }

    [Theory]
    [InlineData("a", false)]
    [InlineData(null, false)]
    [InlineData("b", true)]
    public async Task A_late_report_after_a_stop_is_only_taken_over_once_the_client_goes_on(string? reported, bool atOnce)
    {
        var (service, reservations) = await Run(5);
        using var running = service;
        var session = _sessions.Add(1);
        reservations.Acquire(T.Req(1));
        Plays(session, 1);
        _sessions.Start!(null, Report(session, 1, "a"));
        _time.Advance(TimeSpan.FromMinutes(1));
        session.NowPlayingItem = null;
        _sessions.Stopped!(null, Stop(session, 1, "a"));
        _time.Advance(TimeSpan.FromSeconds(6));
        reservations.Sweep(service.PlayingSessions);
        Assert.Empty(reservations.Snapshot()!.Reservations);

        // A report that is delivered after the stop finds a session that plays nothing.
        _sessions.Progress!(null, Report(session, 1, "a"));
        Assert.Empty(reservations.Snapshot()!.Reservations);

        Plays(session, 1);
        _sessions.Progress!(null, Report(session, 1, reported));
        _time.Advance(TimeSpan.FromMinutes(3));
        reservations.Sweep(service.PlayingSessions);
        Assert.Equal(atOnce ? 1 : 0, reservations.Snapshot()!.Reservations.Count);

        Plays(session, 1);
        _sessions.Progress!(null, Report(session, 1, reported));
        Assert.Single(reservations.Snapshot()!.Reservations);
    }

    [Fact]
    public async Task A_stop_of_an_earlier_play_of_the_same_item_is_ignored()
    {
        var (service, reservations) = await Run();
        using var running = service;
        var session = _sessions.Add(1);
        reservations.Acquire(T.Req(1));
        Plays(session, 1);
        _sessions.Start!(null, Report(session, 1, "b"));

        _sessions.Stopped!(null, Stop(session, 1, "a"));
        Assert.Equal(ReservationState.Active, Assert.Single(reservations.Snapshot()!.Reservations).State);

        _sessions.Stopped!(null, Stop(session, 1, "b"));
        Assert.Equal(ReservationState.Releasing, Assert.Single(reservations.Snapshot()!.Reservations).State);
    }

    [Fact]
    public async Task A_dropped_session_keeps_its_reservation_for_at_least_30_seconds()
    {
        var (service, reservations) = await Run(5);
        using var running = service;
        var session = _sessions.Add(1);
        reservations.Acquire(T.Req(1));
        _sessions.Start!(null, Report(session, 1));

        _sessions.Ended!(null, new SessionEventArgs { SessionInfo = session });
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(ReservationState.Releasing, Assert.Single(reservations.Snapshot()!.Reservations).State);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(reservations.Snapshot()!.Reservations);
    }

    [Theory]
    [InlineData(false, FakeSessions.Remote, false)]
    [InlineData(true, "not an address", false)]
    [InlineData(true, FakeSessions.Remote, true)]
    public async Task Local_sessions_and_sessions_without_a_user_are_never_taken_over(bool remote, string endPoint, bool noUser)
    {
        var (service, reservations) = await Run();
        using var running = service;
        _lookup.Remote = remote;
        var session = _sessions.Add(1, endPoint);
        if (noUser)
        {
            session.UserId = Guid.Empty;
        }

        _sessions.Progress!(null, Report(session, 1));
        reservations.Sweep(service.PlayingSessions);

        Assert.Empty(reservations.Snapshot()!.Reservations);
        // The reconciliation still sees them.
        Assert.Single(service.PlayingSessions());
    }

    [Fact]
    public async Task A_client_that_ignores_stop_all_is_taken_over_30_seconds_later_without_a_limit()
    {
        var (service, reservations) = await Run();
        using var running = service;
        var session = _sessions.Add(1);
        Plays(session, 1);
        _sessions.OnStop = _ => Task.CompletedTask;

        await Control(reservations).StopAsync(Guid.NewGuid());
        _time.Advance(TimeSpan.FromSeconds(29));
        Plays(session, 1);
        reservations.Sweep(service.PlayingSessions);
        Assert.Empty(reservations.Snapshot()!.Reservations);

        _time.Advance(TimeSpan.FromSeconds(1));
        Plays(session, 1);
        reservations.Sweep(service.PlayingSessions);

        Assert.Null(Assert.Single(reservations.Snapshot()!.Reservations).LimitBps);
    }

    [Fact]
    public async Task A_stream_that_obeys_stop_all_is_not_brought_back_by_a_late_report()
    {
        var (service, reservations) = await Run();
        using var running = service;
        var session = _sessions.Add(1);
        reservations.Acquire(T.Req(1));
        Plays(session, 1);
        _sessions.Start!(null, Report(session, 1));
        // An obedient client also reports the stop; without it the answer waits for the silence.
        _sessions.OnStop = _ =>
        {
            session.NowPlayingItem = null;
            _sessions.Stopped!(null, Stop(session, 1));
            return Task.CompletedTask;
        };

        await Control(reservations).StopAsync(Guid.NewGuid());
        Assert.Empty(reservations.Snapshot()!.Reservations);

        Plays(session, 1);
        _sessions.Progress!(null, Report(session, 1));
        reservations.Sweep(service.PlayingSessions);

        Assert.Empty(reservations.Snapshot()!.Reservations);
    }

    [Fact]
    public void Of_two_sessions_with_one_user_and_device_the_one_that_reported_last_counts()
    {
        using var service = Sweeper(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()));
        var newer = _sessions.Add(1);
        Plays(newer, 2);
        _sessions.Add(1).LastPlaybackCheckIn = newer.LastPlaybackCheckIn.AddSeconds(-1);

        Assert.Equal(T.Item(2), service.PlayingSessions()[T.Sess(1)].ItemId);
    }

    [Theory]
    [InlineData(PlayMethod.Transcode, 6_000_000, 6_000_000L)]
    [InlineData(PlayMethod.Transcode, 0, null)]
    [InlineData(PlayMethod.DirectPlay, 6_000_000, null)]
    public void The_transcode_bitrate_only_counts_while_transcoding(PlayMethod method, int bitrate, long? expected)
    {
        using var service = Sweeper(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()));
        var session = _sessions.Add(1);
        Plays(session, 1);
        session.PlayState.PlayMethod = method;
        session.TranscodingInfo = new TranscodingInfo { Bitrate = bitrate };

        var stream = service.PlayingSessions()[T.Sess(1)];

        Assert.Equal((expected, true, _time.GetUtcNow()), (stream.TranscodeBps, stream.IsRemote, stream.ReportedAt));
    }

    [Theory]
    [InlineData(PlayMethod.DirectPlay, true)]
    [InlineData(PlayMethod.DirectStream, true)]
    [InlineData(PlayMethod.Transcode, false)]
    [InlineData(null, null)]
    public void The_reconciliation_reads_whether_the_source_is_sent_as_it_is(PlayMethod? method, bool? direct)
    {
        using var service = Sweeper(new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter()));
        var session = _sessions.Add(1);
        Plays(session, 1);
        session.PlayState.PlayMethod = method;

        Assert.Equal(direct, service.PlayingSessions()[T.Sess(1)].Direct);
    }

    [Theory]
    [InlineData(true, 1, 8_240_000)]
    [InlineData(false, 1, 8_240_000)]
    // The session already shows another item than the report is about.
    [InlineData(false, 2, 4_000_000)]
    public async Task A_playback_report_of_a_direct_play_corrects_the_reservation(bool start, int shown, long reserved)
    {
        var (service, reservations) = await Run();
        using var running = service;
        reservations.Acquire(T.Req(1) with { SourceBps = 8_240_000, ClientMaxBps = 4 * T.M });
        var session = _sessions.Add(1);
        Plays(session, shown);
        session.PlayState.PlayMethod = PlayMethod.DirectPlay;

        (start ? _sessions.Start : _sessions.Progress)!(null, Report(session, 1));

        Assert.Equal(reserved, Assert.Single(reservations.Snapshot()!.Reservations).ReservedBps);
    }

    [Fact]
    public void The_reconciliation_reads_since_when_a_session_is_paused()
    {
        var sessions = new FakeSessions();
        var pausedAt = new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Unspecified);
        // Left over from an earlier pause: a playing session is not paused.
        sessions.Add(1).LastPausedDate = pausedAt;
        var withDate = sessions.Add(2);
        withDate.PlayState.IsPaused = true;
        withDate.LastPausedDate = pausedAt;
        sessions.Add(3).PlayState.IsPaused = true;
        var reservations = new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter());
        using var service = new ReservationSweepService(reservations, sessions.Manager, _lookup, new PlaybackTracker(_time), NullLogger<ReservationSweepService>.Instance);
        var before = DateTimeOffset.UtcNow;

        var playing = service.PlayingSessions();

        Assert.Equal((T.Item(1), (DateTimeOffset?)null), (playing[T.Sess(1)].ItemId, playing[T.Sess(1)].PausedSince));
        Assert.Equal(
            (T.Item(2), (DateTimeOffset?)new DateTimeOffset(2026, 1, 1, 11, 0, 0, TimeSpan.Zero)),
            (playing[T.Sess(2)].ItemId, playing[T.Sess(2)].PausedSince));
        Assert.InRange(playing[T.Sess(3)].PausedSince!.Value, before, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task A_restart_is_told_apart_by_whether_a_report_is_a_start()
    {
        var (service, reservations) = await Run();
        using var running = service;
        var session = _sessions.Add(1);
        var request = T.Req(1);
        reservations.Acquire(request);
        // The old play session id is unknown, so only a start event can confirm.
        var restart = reservations.BeginRestart(request.Session, request.ItemId)!;
        reservations.Acquire(request);

        _sessions.Progress!(null, Report(session, 1, "new"));
        Assert.True(reservations.IsRestarting(request.Session));

        _sessions.Start!(null, Report(session, 1, "new"));
        Assert.False(reservations.IsRestarting(request.Session));
        Assert.Equal(RestartResult.Confirmed, await restart.Completion);
    }

    private ReservationSweepService Sweeper(ReservationService reservations, ILogger<ReservationSweepService>? log = null) =>
        new(reservations, _sessions.Manager, _lookup, Tracker, log ?? NullLogger<ReservationSweepService>.Instance);

    /// <summary>Fails on the line about a taken over stream, which is written after the takeover.</summary>
    private sealed class BrokenLogger : ILogger<ReservationService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Upload Shaper: Running stream taken over", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("broken log");
            }
        }
    }

    private PlaybackTracker? _tracker;

    // One for the sweep service and the stream control, as on the server.
    private PlaybackTracker Tracker => _tracker ??= new PlaybackTracker(_time);

    private StreamControl Control(ReservationService reservations) =>
        new(_sessions.Manager, _lookup, reservations, Tracker, NullLogger<StreamControl>.Instance, TimeSpan.Zero);

    /// <summary>A started plugin and sweep service on <see cref="_sessions"/>; events and sweeps come from the test.</summary>
    private async Task<(ReservationSweepService Service, ReservationService Reservations)> Run(
        int graceSeconds = 30, UploadMeter? meter = null, string? measurementUrl = null)
    {
        Start().Plugin.UpdateConfiguration(new PluginConfiguration { GraceSeconds = graceSeconds, MeasurementUrl = measurementUrl ?? string.Empty });
        var reservations = new ReservationService(_log, meter ?? new UploadMeter(), new DownloadMeter(), _time.GetUtcNow, _time);
        var service = Sweeper(reservations);
        await service.StartAsync(CancellationToken.None);
        await _sessions.Subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return (service, reservations);
    }

    /// <summary>The client reports that it plays the item.</summary>
    private void Plays(SessionInfo session, int item)
    {
        session.NowPlayingItem = new BaseItemDto { Id = T.Item(item), Name = "item" + item };
        session.LastPlaybackCheckIn = _time.GetUtcNow().UtcDateTime;
    }

    private static PlaybackProgressEventArgs Report(SessionInfo session, int item, string? playSessionId = null) =>
        new() { Session = session, DeviceId = session.DeviceId, Item = new Movie { Id = T.Item(item) }, PlaySessionId = playSessionId };

    private static PlaybackStopEventArgs Stop(SessionInfo session, int item, string? playSessionId = null) =>
        new() { Session = session, DeviceId = session.DeviceId, Item = new Movie { Id = T.Item(item) }, PlaySessionId = playSessionId };

    private IEnumerable<string> TakenOver() =>
        _log.Entries.Select(e => e.Message).Where(m => m.StartsWith("Upload Shaper: Running stream taken over", StringComparison.Ordinal));

    private async Task<(ReservationSweepService Service, ReservationService Reservations)> StartService()
    {
        var subscribed = new TaskCompletionSource();
        var sessions = Fake.Create<ISessionManager>((method, _) =>
        {
            if (method.Name == "add_" + nameof(ISessionManager.SessionEnded))
            {
                subscribed.TrySetResult();
            }

            return null;
        });
        var reservations = new ReservationService(NullLogger<ReservationService>.Instance, new UploadMeter(), new DownloadMeter());
        var service = new ReservationSweepService(reservations, sessions, _lookup, new PlaybackTracker(), NullLogger<ReservationSweepService>.Instance);
        await service.StartAsync(CancellationToken.None);
        // The service runs in the background; the configuration is applied before it subscribes to the sessions.
        await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return (service, reservations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_normal_save_never_changes_the_switch(bool on)
    {
        var (plugin, announced) = Start();
        plugin.SetBandwidthSaver(on);

        // From a page that was loaded before the switch was used.
        plugin.UpdateConfiguration(new PluginConfiguration { BandwidthSaver = !on, UploadCapacityMbps = 50 });

        Assert.Equal((on, 50d), (plugin.Configuration.BandwidthSaver, plugin.Configuration.UploadCapacityMbps));
        Assert.Equal(on, announced[^1]);
        var restarted = Start().Plugin.Configuration;
        Assert.Equal((on, 50d), (restarted.BandwidthSaver, restarted.UploadCapacityMbps));
    }

    [Fact]
    public void The_switch_changes_no_other_setting()
    {
        var (plugin, _) = Start();
        plugin.UpdateConfiguration(new PluginConfiguration
        {
            Enabled = false,
            UploadCapacityMbps = 50,
            LimitsMbps = new[] { 8.0 },
            MeasurementUrl = "http://meter.test/upload",
            BandwidthSaverStreamMbps = 1.5,
            UnlimitedDownloadUserIds = new[] { "0123456789abcdef0123456789abcdef" },
        });
        var before = Xml(plugin.Configuration);

        plugin.SetBandwidthSaver(true);

        Assert.Equal(before.Replace("<BandwidthSaver>false<", "<BandwidthSaver>true<"), Xml(plugin.Configuration));
        Assert.NotEqual(before, Xml(plugin.Configuration));
    }

    public class Fake : DispatchProxy
    {
        private Func<MethodInfo, object?[], object?> _handler = null!;

        public static T Create<T>(Func<MethodInfo, object?[], object?> handler)
            where T : class
        {
            var proxy = DispatchProxy.Create<T, Fake>();
            ((Fake)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handler(targetMethod!, args ?? Array.Empty<object?>());
    }
}
