// Test harness: loads the real configPage.html, mocks ApiClient/Dashboard and fires pageshow.
(function () {
  'use strict';
  var PAGE_URL = '../../src/Jellyfin.Plugin.UploadShaper/Configuration/configPage.html';
  var SCENARIOS = ['several', 'idle', 'one', 'full', 'over',
    'download-one', 'download-several', 'download-streams', 'download-min', 'download-none', 'download-off', 'download-error', 'download-partial',
    'download-user', 'download-unlimited', 'download-no-cover', 'download-progress', 'calc-error',
    'users-empty', 'users-filled', 'users-many', 'users-error', 'measurement-stale', 'measurement-down', 'measurement-invalid', 'measurement-off',
    'no-cover', 'unknown-bitrate', 'states', 'loading', 'warnings', 'error', 'invalid', 'inactive', 'disabled',
    'stored-download', 'saver-on', 'saver-off', 'saver-fail', 'saver-settings', 'saver-lost',
    'stop-full', 'stop-partial', 'stop-none', 'stop-unsupported', 'stop-unreadable',
    'cards-actions', 'restart-full', 'restart-partial', 'restart-none', 'restart-blocked',
    'paused-active', 'paused-inactive', 'paused-mixed', 'adopted', 'client-limit', 'playback',
    'showcase', 'showcase-downloads', 'showcase-saver', 'showcase-paused', 'showcase-phone', 'showcase-settings'];
  var params = new URLSearchParams(location.search);
  var scenario = params.get('scenario') || 'several';
  if (SCENARIOS.indexOf(scenario) < 0) { scenario = 'several'; }
  // Lets the screenshot tool check that it did not get the fallback.
  document.documentElement.dataset.scenario = scenario;
  var auto = params.get('auto') === '1';
  // ?theme=light (light background) or ?theme=nobg (no background and no theme variable, white canvas).
  var theme = params.get('theme');
  if (theme === 'light' || theme === 'nobg') {
    var ts = document.createElement('style');
    ts.textContent = ':root{color-scheme:light;--theme-body-background:initial}html,body{background:' + (theme === 'light' ? '#f5f5f5' : 'transparent') + ';color:#111}'
      + '.fieldDescription{color:#444}.inputLabel{color:#0077a3}input[is=emby-input]{color:#111;background:#fff;border-color:#888}'
      + 'button.emby-button{color:#111;background:#ddd}button.emby-button.button-submit{background:#0077a3;color:#fff}';
    document.head.appendChild(ts);
  }

  // &clean=1: looks like the dashboard, without anything that belongs to the harness.
  if (params.get('clean') === '1') {
    document.documentElement.classList.add('hx-clean');
    document.title = document.getElementById('hx-title').textContent = 'Upload Shaper';
  } else {
    var nav = document.getElementById('hx-scn');
    nav.append('Scenario: ');
    SCENARIOS.forEach(function (s) {
      var a = document.createElement('a');
      a.href = '?scenario=' + s + (theme ? '&theme=' + theme : '') + (auto ? '&auto=1' : ''); a.textContent = s === scenario ? '[' + s + ']' : s;
      nav.appendChild(a);
    });
  }

  var round = function (n) { return Math.round(n * 100) / 100; };
  var seq = 0;
  // What a transcode reserves: the app's maximum, else the source, at most the limit.
  var reservation = function (t) { return Math.min(t.ClientMaxMbps ?? t.SourceMbps ?? t.LimitMbps, t.LimitMbps); };
  // Stream after the status contract; "age" = seconds since the start, ReservedMbps defaults to reservation().
  // PositionSeconds is the position at "positionAt"; statusStream() counts it on.
  function stream(o) {
    var t = {
      Key: o.UserName + '|' + o.DeviceName, ItemId: 'item' + (++seq), ClientName: 'Jellyfin Web',
      SeriesName: null, SeasonNumber: null, EpisodeNumber: null, ImageItemId: null, ImageTag: null,
      SourceMbps: null, ClientMaxMbps: null, State: 'Active', ReleasingInSeconds: null, PausedForSeconds: null, Playback: null,
      PositionSeconds: null, RuntimeSeconds: null, positionAt: Date.now()
    };
    Object.keys(o).forEach(function (k) { t[k] = o[k]; });
    t.SinceUtc = new Date(Date.now() - t.age * 1000).toISOString();
    if (t.ReservedMbps === undefined) { t.ReservedMbps = reservation(t); }
    if (t.ReleasingInSeconds !== null && t.State === 'Active') { t.State = 'Releasing'; }
    if (t.State === 'Inactive') { t.ReservedMbps = 0; }
    return t;
  }
  var LONG = 'Interstellar – Chapter 12: Miller’s Planet, a very long title with many additions that has to wrap on a small phone screen';
  var EMAIL = 'firstname.lastname@example-family.example.org';
  var TV = 'Samsung Smart TV model QE55Q80 living room';
  var DIRECT = { Method: 'DirectPlay', VideoDirect: null, TargetMbps: null };
  var DOWN = function (mbps) { return { Method: 'Transcode', VideoDirect: false, TargetMbps: mbps }; };
  // Media of streams and downloads; ImageItemId is the file name of the poster in covers/.
  var media = function (poster, name, series, season, episode) {
    return { ItemName: name, SeriesName: series || null, SeasonNumber: season || null, EpisodeNumber: episode || null, ImageItemId: poster, ImageTag: 't1' };
  };
  var DUNE = media('dune-part-two', 'Dune: Part Two');
  var HOLLOW = media('severance', 'Woe’s Hollow', 'Severance', 2, 4);
  var ARRIVAL = media('arrival', 'Arrival');
  var INTERSTELLAR = media('interstellar', LONG);
  var OPPENHEIMER = media('oppenheimer', 'Oppenheimer');
  var INCEPTION = media('inception', 'Inception');
  var OZYMANDIAS = media('breaking-bad', 'Ozymandias', 'Breaking Bad', 5, 14);
  var ANDOR = media('andor', 'Who Are You?', 'Andor', 2, 8);
  var ARCANE = media('arcane', 'The Base Violence Necessary for Change', 'Arcane', 1, 3);
  var LAST_OF_US = media('the-last-of-us', 'Long, Long Time', 'The Last of Us', 1, 3);
  var EXPANSE = media('the-expanse', 'Immolation, an exceptionally long episode title that has to wrap on a small phone screen', 'The Expanse', 3, 6);
  var dune = function (o) {
    return stream(Object.assign({ UserName: 'alex', DeviceName: 'Pixel 8', ClientName: 'Jellyfin Android',
      SourceMbps: 8.35, LimitMbps: 10, age: 1260, Reason: 'FitsSource', AvailableAtStartMbps: 27, Playback: DIRECT }, DUNE, o));
  };
  var severance = function (o) {
    return stream(Object.assign({ UserName: 'anna', DeviceName: 'Living room TV', ClientName: 'Jellyfin Android TV',
      SourceMbps: 12, LimitMbps: 6, age: 340, Reason: 'LimitedByAvailable', AvailableAtStartMbps: 7.3, Playback: DOWN(6) }, HOLLOW, o));
  };
  var arrival = function (o) {
    return stream(Object.assign({ UserName: 'tom', DeviceName: 'Firefox', SourceMbps: 1.95, LimitMbps: 4,
      age: 3900, Reason: 'FitsSource', AvailableAtStartMbps: 9, Playback: { Method: 'Transcode', VideoDirect: true, TargetMbps: null } }, ARRIVAL, o));
  };
  var andor = function (o) {
    return stream(Object.assign({ UserName: 'lena', DeviceName: 'Chromecast', ClientName: 'Jellyfin Android TV', SourceMbps: 14.2,
      LimitMbps: 10, age: 900, Reason: 'CappedAtHighest', AvailableAtStartMbps: 18, Playback: DOWN(10) }, ANDOR, o));
  };
  var longOne = function (o) {
    return stream(Object.assign({ UserName: EMAIL, DeviceName: TV, ClientName: 'Jellyfin Tizen', SourceMbps: 14.2,
      LimitMbps: 10, age: 900, Reason: 'CappedAtHighest', AvailableAtStartMbps: 18, Playback: DOWN(10) }, INTERSTELLAR, o));
  };

  // Open download after the status contract; "age" = seconds since the start, "unlimited" = user on the list.
  var API_KEY = '00000000000000000000000000000000';
  function download(o) {
    var d = Object.assign({
      Key: String(++seq), ItemId: 'item' + seq, SeriesName: null, SeasonNumber: null, EpisodeNumber: null, ImageItemId: null, ImageTag: null,
      ItemName: null, UserName: 'alex', DeviceName: 'Firefox', ClientName: 'Jellyfin Web', RateMbps: 5, ProgressPercent: 42, age: 180, unlimited: false
    }, o);
    if (d.UserId === undefined) { d.UserId = 'user-' + d.UserName; }
    d.SinceUtc = new Date(Date.now() - d.age * 1000).toISOString();
    return d;
  }
  var dl = function (media, o) { return download(Object.assign({}, media, o)); };
  var downloads = function (rates) {
    var who = [[DUNE, { UserName: 'alex', DeviceName: 'Pixel 8', ClientName: 'Jellyfin Android' }],
      [HOLLOW, { UserName: 'anna', DeviceName: 'iPad', ClientName: 'Jellyfin iOS', ProgressPercent: 12.4, age: 45 }],
      [ARRIVAL, { UserName: 'tom', ProgressPercent: 87.5, age: 900 }]];
    return rates.map(function (rate, i) { return dl(who[i][0], Object.assign({ RateMbps: rate }, who[i][1])); });
  };

  // Answer of GET UploadShaper/Users (sorted by name, ids without dashes).
  var userId = function (n) { return ('0000000000000000000000000000000' + n.toString(16)).slice(-32); };
  var toUsers = function (names) { return names.map(function (name, i) { return { Name: name, Id: userId(i + 1) }; }); };
  var users = toUsers(['alex', 'anna', 'lena', 'tom']);

  var config = {
    UnlimitedDownloadUserIds: [],
    Enabled: true, UploadCapacityMbps: 30, SafetyReserveMbps: 3, LimitsMbps: [10, 6, 4], MeasurementUrl: 'http://router.test/upload.json',
    AveragingWindowSeconds: 60, GraceSeconds: 30, ReleasePausedAfterMinutes: 10, SomethingElse: 'is preserved'
  };
  // Mock server state; the status (including all bar segments) is calculated from it on every request.
  var model = {
    saver: false,
    Enabled: true, Active: true, RuntimeError: null, ConfigErrors: [], Warnings: [],
    state: 'Valid', measured: 19.3, age: 8,
    // Open direct downloads, oldest first; budget null = already at the target.
    downloads: { items: [], budget: null, failing: false },
    Streams: [longOne({ SourceMbps: 7.2, LimitMbps: 10, Reason: 'FitsSource', Playback: DIRECT }), severance(), arrival({ ReleasingInSeconds: 22 })]
  };
  var measurement = function (state, age) { model.state = state; model.age = age; };
  // alex's download in the screenshots, and the two downloads most showcase scenarios share.
  var macBook = function (rate) {
    return dl(OPPENHEIMER, { DeviceName: 'MacBook', ClientName: 'Jellyfin Media Player', RateMbps: rate, ProgressPercent: 64, age: 1500 });
  };
  var showcasePair = function (alexRate, annaRate) {
    return [macBook(alexRate),
      dl(ARCANE,{ UserName: 'anna', DeviceName: 'iPad', ClientName: 'Jellyfin iOS', RateMbps: annaRate, ProgressPercent: 23, age: 420 })];
  };

  // showcase*: the README screenshots. All of them share the connection, the download settings (lena downloads without
  // a limit) and the devices. Streams are listed oldest first like on the server, and "available at start" matches that
  // order. All streams are older than the averaging window, so "Other upload" is exactly the measured upload minus
  // streams and downloads.
  if (scenario.indexOf('showcase') === 0) {
    config.UploadCapacityMbps = 50; config.SafetyReserveMbps = 5; config.DownloadMaxMbps = 9;
    config.UnlimitedDownloadUserIds = [userId(3)];
  }
  // anna's stream in the screenshots.
  var appleTv = function (o) { return severance(Object.assign({ DeviceName: 'Apple TV', ClientName: 'Swiftfin' }, o)); };
  // A stream that started while the bandwidth saver was on.
  var SAVING = { LimitMbps: 2.5, Reason: 'BandwidthSaver', Playback: DOWN(2.5) };

  if (scenario === 'idle') {
    model.Streams = []; model.measured = 0;
  } else if (scenario === 'one') {
    model.Streams = [dune()]; model.measured = 8.1;
  } else if (scenario === 'download-one') {
    model.Streams = []; model.measured = 19.6; model.downloads.items = downloads([19.2]);
  } else if (scenario === 'download-several') {
    // Just after streams ended: the budget is still rising.
    // The first one is faster than its share.
    model.Streams = []; model.measured = 14.2; model.downloads.items = downloads([8, 3.3, 2.5]); model.downloads.budget = 14;
  } else if (scenario === 'download-streams') {
    model.Streams = [dune({ SourceMbps: 12, Reason: 'CappedAtHighest' }), severance({ LimitMbps: 10, Reason: 'CappedAtHighest', Playback: DOWN(10) })];
    model.measured = 26.8; model.downloads.items = downloads([3.4, 3.4]);
  } else if (scenario === 'download-min') {
    model.Streams = [longOne(), dune({ SourceMbps: 12, Reason: 'CappedAtHighest' }), severance({ LimitMbps: 6 })];
    model.measured = 30; model.downloads.items = downloads([2, 2]);
  } else if (scenario === 'download-none') {
    model.Streams = [dune()]; model.measured = 13.35;
  } else if (scenario === 'download-error') {
    // The throttle failed: downloads run unlimited although there is a budget.
    model.Streams = [dune()]; model.measured = 26; model.downloads.items = downloads([11, 6.5]); model.downloads.failing = true;
  } else if (scenario === 'download-partial') {
    // Only the first one could not be limited.
    model.Streams = [dune()]; model.measured = 26; model.downloads.items = downloads([11, 6.5]); model.downloads.failing = true;
    model.downloads.items[0].failed = true;
  } else if (scenario === 'download-off') {
    config.LimitDownloads = false;
    model.Streams = [dune()]; model.measured = 26; model.downloads.items = downloads([11, 6.5]);
  } else if (scenario === 'download-user') {
    model.Streams = []; model.measured = 17.5;
    model.downloads.items = [dl(HOLLOW, { UserName: 'anna', DeviceName: 'iPad', ClientName: 'Jellyfin iOS', RateMbps: 6, age: 600 }),
      dl(ARRIVAL, { UserName: 'anna', DeviceName: 'iPad', ClientName: 'Jellyfin iOS', RateMbps: 4, ProgressPercent: 8 }),
      dl(DUNE, { RateMbps: 7, DeviceName: 'Pixel 8', ClientName: 'Jellyfin Android' })];
  } else if (scenario === 'download-unlimited') {
    model.Streams = [dune()]; model.measured = 27;
    model.downloads.items = [dl(INTERSTELLAR, { UserName: EMAIL, DeviceName: TV, ClientName: 'Jellyfin Tizen', RateMbps: 12.6, unlimited: true }),
      dl(EXPANSE, { UserName: 'anna', RateMbps: 6.2 })];
  } else if (scenario === 'download-no-cover') {
    model.Streams = []; model.measured = 18;
    model.downloads.items = [dl(DUNE, { ImageItemId: null, ImageTag: null }),
      dl(HOLLOW, { ImageItemId: 'missing-on-purpose', ImageTag: 'x', UserName: '' , UserId: 'gone' }),
      download({ UserName: '', UserId: API_KEY, DeviceName: '', ClientName: '', ProgressPercent: null })];
  } else if (scenario === 'download-progress') {
    model.Streams = []; model.measured = 19;
    model.downloads.items = [dl(DUNE, { ProgressPercent: null }), dl(HOLLOW, { UserName: 'anna', ProgressPercent: 0, age: 2, RateMbps: 0 }),
      dl(ARRIVAL, { UserName: 'tom', ProgressPercent: 63, age: 8 }), dl(DUNE, { UserName: 'lena', ProgressPercent: 100, age: 4000 })];
  } else if (scenario === 'users-filled') {
    // anna, tom (as written by hand, with dashes) and a deleted user.
    config.UnlimitedDownloadUserIds = [userId(2), '00000000-0000-0000-0000-000000000004', 'dead0000dead0000dead0000dead0000'];
  } else if (scenario === 'users-many') {
    users = toUsers(Array.from({ length: 40 }, function (x, i) {
      var nr = (i < 9 ? '0' : '') + (i + 1);
      return i % 2 ? nr + '.firstname.middlename.lastname-with-a-very-long-suffix@example-family.example.org'
        : nr + ' ' + ['alex', 'anna', 'lena', 'tom'][i / 2 % 4] + ' (shared account for the living room tablet and the kitchen display)';
    }));
    config.UnlimitedDownloadUserIds = users.filter(function (u, i) { return i % 3 === 0 && i < 36; }).map(function (u) { return u.Id; });
  } else if (scenario === 'users-error') {
    config.UnlimitedDownloadUserIds = [userId(2), 'dead0000dead0000dead0000dead0000'];
  } else if (scenario === 'calc-error') {
    // The calculation fails: no upload, no streams, downloads run unlimited.
    model.RuntimeError = 'Could not calculate the upload use: the clock is broken.';
    model.failed = true; model.downloads.items = downloads([11, 6.5]); model.downloads.failing = true;
  } else if (scenario === 'full') {
    model.measured = 30;
    model.Streams = [longOne(), dune({ SourceMbps: 12, Reason: 'CappedAtHighest', AvailableAtStartMbps: 17, Playback: DOWN(10) }),
      severance({ age: 200, LimitMbps: 4, Reason: 'MinimumApplied', AvailableAtStartMbps: 2, Playback: DOWN(4) })];
  } else if (scenario === 'over') {
    model.measured = 33;
    model.Streams = [longOne(), dune({ SourceMbps: 12, Reason: 'CappedAtHighest', AvailableAtStartMbps: 17, Playback: DOWN(10) }), severance(),
      arrival({ SourceMbps: 6.5, Reason: 'MinimumApplied', AvailableAtStartMbps: 1, Playback: DOWN(4) }),
      arrival(Object.assign({ UserName: 'lena', DeviceName: 'Chromecast', SourceMbps: 5, Reason: 'MinimumApplied', AvailableAtStartMbps: 0, Playback: DOWN(4) }, OPPENHEIMER))];
  } else if (scenario === 'measurement-stale') {
    measurement('Stale', 130);
  } else if (scenario === 'measurement-down') {
    measurement('Unreachable', 95);
  } else if (scenario === 'measurement-invalid') {
    measurement('InvalidResponse', null);
  } else if (scenario === 'measurement-off') {
    measurement('NotConfigured', null); config.MeasurementUrl = '';
  } else if (scenario === 'no-cover') {
    model.Streams = [dune({ ImageItemId: null, ImageTag: null }), severance({ ImageItemId: 'missing-on-purpose', ImageTag: 'x' }), arrival()];
  } else if (scenario === 'unknown-bitrate') {
    model.measured = 16;
    model.Streams = [dune({ SourceMbps: null, Reason: 'BitrateUnknown', Playback: null }),
      arrival({ SourceMbps: null, LimitMbps: 6, Reason: 'BitrateUnknown', Playback: DOWN(6) })];
  } else if (scenario === 'states') {
    model.Streams = [
      dune({ State: 'Pending', age: 6, Playback: null }),
      severance({ ReleasingInSeconds: 25 }),
      arrival(Object.assign({ UserName: 'lena', DeviceName: 'Chromecast', ClientName: 'Jellyfin Android TV', Playback: { Method: 'DirectStream', VideoDirect: null, TargetMbps: null } }, OPPENHEIMER)),
      arrival(Object.assign({ UserName: 'alex', DeviceName: 'Safari', SourceMbps: 11, LimitMbps: 6, age: 90, Reason: 'LimitedByAvailable', Playback: DOWN(5) }, INCEPTION)),
      arrival(Object.assign({ UserName: 'anna', DeviceName: 'iPad', ClientName: 'Jellyfin iOS', SourceMbps: 4, age: 7300,
        Reason: 'MinimumApplied', AvailableAtStartMbps: 2, Playback: null }, OZYMANDIAS))
    ];
  } else if (scenario === 'warnings') {
    model.Warnings = [{ Kind: 'Global', Name: null, LimitMbps: 4.5 }, { Kind: 'User', Name: 'anna', LimitMbps: 3 }];
  } else if (scenario === 'stored-download') {
    config.DownloadMaxMbps = 20;
  } else if (scenario === 'invalid') {
    model.Active = false; model.Streams = [];
    model.ConfigErrors = ['Safety reserve must be 0 Mbps or more and lower than the upload capacity.', 'Grace period must not be negative.'];
  } else if (scenario === 'inactive') {
    model.Active = false; model.Streams = [];
    model.RuntimeError = 'The PlaybackInfo filter could not be registered: this Jellyfin version has a different controller.';
  } else if (scenario === 'disabled') {
    config.Enabled = false; model.Enabled = false; model.Active = false; model.Streams = [];
  } else if (scenario === 'saver-on') {
    // Two streams from before the switch, one started afterwards, two users share the download pool.
    model.saver = true; model.measured = 17.5; model.downloads.items = downloads([1.5, 1.5]);
    model.Streams = [dune(), severance(), arrival({ SourceMbps: 6.5, LimitMbps: 2.5, age: 40, Reason: 'BandwidthSaver', Playback: DOWN(2.5) })];
  } else if (scenario === 'saver-off') {
    model.Streams = [dune(), severance({ LimitMbps: 2.5, Reason: 'BandwidthSaver', Playback: DOWN(2.5) })];
  } else if (scenario === 'saver-settings') {
    // A stored value above the capacity: the configuration is invalid and saving opens the closed section at the field.
    model.saver = true; model.Active = false; model.Streams = [];
    config.BandwidthSaverStreamMbps = 40;
    model.ConfigErrors = ['Limit per new stream must not exceed the upload capacity.'];
  } else if (scenario.indexOf('stop-') === 0) {
    model.unreadable = scenario === 'stop-unreadable';
    model.Streams = [dune(), severance({ DeviceName: 'Living Room TV' }), arrival()];
    if (scenario === 'stop-unsupported') { model.Streams.forEach(function (t) { t.NoStop = t.UserName === 'anna'; }); }
  } else if (scenario === 'cards-actions') {
    // Long texts and every state of the card buttons: each reason, waiting, grace period, inactive, bandwidth saver.
    model.saver = true; model.measured = 29;
    var who = function (make, name, o) { return make(Object.assign({ UserName: name }, o)); };
    model.Streams = [
      longOne(),
      severance(Object.assign({ Block: 'ClientTooOld' }, EXPANSE)),
      arrival({ PausedForSeconds: 180 }),
      who(andor, 'maria', { Block: 'NoRemoteControl' }),
      who(arrival, 'jonas', Object.assign({ DeviceName: 'Kitchen display', Block: 'NotSupportedMedia' }, OPPENHEIMER)),
      who(dune, 'sofia', { DeviceName: 'Bedroom projector', Block: 'PositionUnknown' }),
      who(arrival, 'mia', Object.assign({ DeviceName: 'Surface', Block: 'Busy' }, INCEPTION)),
      who(dune, 'nina', { DeviceName: TV, State: 'Pending', age: 6, Playback: null }),
      who(severance, 'paul', { ReleasingInSeconds: 25 }),
      longOne({ DeviceName: 'Office PC', State: 'Inactive', PausedForSeconds: 1500, age: 2400 })
    ];
  } else if (scenario === 'restart-full') {
    model.saver = true;
    model.Streams = [dune(), severance({ DeviceName: 'Living Room TV' }), arrival()];
  } else if (scenario === 'restart-partial') {
    // Saver on: restarted streams show the new limit; anna's app ignores the command, tom is paused.
    model.saver = true; model.measured = 25;
    model.Streams = [dune(), severance({ DeviceName: 'Living Room TV' }), andor(), arrival({ PausedForSeconds: 180 })];
  } else if (scenario === 'restart-none') {
    model.saver = true; model.measured = 25;
    model.Streams = [dune(), severance({ DeviceName: 'Living Room TV' }), andor()];
  } else if (scenario === 'restart-blocked') {
    model.Streams = [severance({ Block: 'ClientTooOld' }), arrival({ PausedForSeconds: 180 })];
  } else if (scenario === 'paused-active') {
    model.Streams = [dune({ PausedForSeconds: 180 }), severance()]; model.measured = 7;
  } else if (scenario === 'paused-inactive') {
    model.Streams = [dune({ State: 'Inactive', PausedForSeconds: 1500, age: 2760 })]; model.measured = 0;
  } else if (scenario === 'paused-mixed') {
    model.Streams = [severance(), arrival({ PausedForSeconds: 180 }), longOne({ State: 'Inactive', PausedForSeconds: 1500, age: 2400 })];
    model.measured = 17.5; model.downloads.items = downloads([9]);
  } else if (scenario === 'client-limit') {
    // Apps that ask for less than the source: a plain one, the longest numbers, an unknown source, direct play (still
    // reserves the source) and one waiting for playback.
    config.UploadCapacityMbps = 200; config.LimitsMbps = [100, 10, 6, 4]; model.measured = 110;
    var asked = function (o) {
      return Object.assign({ SourceMbps: 8.24, ClientMaxMbps: 4, LimitMbps: 4, Reason: 'FitsClientLimit', Playback: DOWN(4) }, o);
    };
    model.Streams = [dune(asked()),
      longOne(asked({ SourceMbps: 123.45, ClientMaxMbps: 87.65, LimitMbps: 100, Playback: DOWN(87.65) })),
      arrival(asked({ SourceMbps: null })),
      severance(asked({ ReservedMbps: 8.24, Playback: DIRECT })),
      andor(asked({ State: 'Pending', age: 6, Playback: null }))];
  } else if (scenario === 'playback') {
    // Playback position on the cards: playing, paused, runtime unknown, longest texts, and two that show none.
    model.Streams = [
      dune({ PositionSeconds: 754, RuntimeSeconds: 2710 }),
      arrival({ PositionSeconds: 754, RuntimeSeconds: 6310, PausedForSeconds: 180 }),
      severance({ PositionSeconds: 754 }),
      longOne({ State: 'Inactive', PausedForSeconds: 1500, age: 2400, PositionSeconds: 35999, RuntimeSeconds: 36000 }),
      andor({ ReleasingInSeconds: 25, PositionSeconds: 100, RuntimeSeconds: 3000 }),
      dune({ UserName: 'nina', DeviceName: 'Tablet', RuntimeSeconds: 2710 })
    ];
  } else if (scenario === 'adopted') {
    // Four streams that were already running (no limit, so ReservedMbps is given; Jellyfin leaves LimitMbps out) and a normal one.
    var running = { LimitMbps: undefined, Reason: 'AlreadyRunning', AvailableAtStartMbps: 0, age: 90 };
    model.Streams = [dune(Object.assign({ ReservedMbps: 8.35 }, running)),
      severance(Object.assign({ ReservedMbps: 6 }, running)),
      longOne(Object.assign({ SourceMbps: null, ReservedMbps: 10, PausedForSeconds: 180, Playback: DIRECT }, running)),
      arrival(),
      arrival(Object.assign({ UserName: 'lena', DeviceName: 'Chromecast', ReservedMbps: 6, ReleasingInSeconds: 22 }, OPPENHEIMER, running))];
    model.measured = 26.8;
  } else if (scenario === 'showcase' || scenario === 'showcase-settings') {
    // Streams 26.3 (8.35 + 10 + 1.95 + 6), downloads at their maximum of 9 (4.5 each), other 5.2, free 4.5.
    model.Streams = [dune({ age: 3900, AvailableAtStartMbps: 34 }), andor({ age: 1260 }),
      arrival({ age: 900, AvailableAtStartMbps: 11.65 }), appleTv({ AvailableAtStartMbps: 9.7 })];
    model.measured = 40.5; model.downloads.items = showcasePair(4.5, 4.5);
  } else if (scenario === 'showcase-phone') {
    // For the phone image: the bandwidth saver is on and only the oldest stream shows, a film far above its limit.
    // Its one-line summary and reason leave room for the whole card on a phone screen. Streams 9.45, downloads 3,
    // other 4.2.
    model.saver = true; model.measured = 16.65; model.downloads.items = showcasePair(1.5, 1.5);
    model.Streams = [appleTv(Object.assign({ age: 3480, SourceMbps: 14.6 }, INCEPTION, SAVING)), dune(SAVING), arrival(Object.assign({ age: 900 }, SAVING)),
      andor(Object.assign({ age: 340 }, SAVING))];
  } else if (scenario === 'showcase-downloads') {
    // Streams 18.35, limited downloads at their maximum of 9 (3 each), other upload 12 (6 of it lena's unlimited download).
    model.Streams = [dune({ age: 3900, AvailableAtStartMbps: 39 }),
      appleTv({ LimitMbps: 10, Reason: 'CappedAtHighest', AvailableAtStartMbps: 26.65, Playback: DOWN(10) })];
    model.measured = 39.35;
    model.downloads.items = [macBook(3),
      dl(LAST_OF_US, { UserName: 'anna', DeviceName: 'iPad', ClientName: 'Jellyfin iOS', RateMbps: 3, ProgressPercent: 37, age: 1200 }),
      dl(OZYMANDIAS, { UserName: 'tom', DeviceName: 'Pixel Tablet', ClientName: 'Jellyfin Android', RateMbps: 3, ProgressPercent: 81, age: 960 }),
      dl(INCEPTION, { UserName: 'lena', UserId: userId(3), DeviceName: 'Surface', RateMbps: 6, ProgressPercent: 1, age: 120, unlimited: true })];
  } else if (scenario === 'showcase-saver') {
    // Both streams started with the saver on. Streams 5, downloads 3 (the whole pool), other 4.2.
    model.saver = true; model.measured = 12.2;
    model.Streams = [dune(Object.assign({ age: 420 }, SAVING)), andor(Object.assign({ age: 150 }, SAVING))];
    model.downloads.items = showcasePair(1.5, 1.5);
  } else if (scenario === 'showcase-paused') {
    // Limited, minimum, paused (still reserved) and inactive. A large other upload 60 to 50 minutes ago is why the first
    // two got so little. Streams 18.35, downloads at their maximum of 9 (4.5 each), other 4.2.
    model.Streams = [appleTv({ age: 3660, AvailableAtStartMbps: 7.3 }),
      andor({ age: 3000, LimitMbps: 4, Reason: 'MinimumApplied', AvailableAtStartMbps: 1.3, Playback: DOWN(4) }),
      dune({ age: 1800, PausedForSeconds: 180, AvailableAtStartMbps: 30.8 }),
      arrival({ age: 1680, State: 'Inactive', PausedForSeconds: 1500, AvailableAtStartMbps: 22.45 })];
    model.measured = 31.55; model.downloads.items = showcasePair(4.5, 4.5);
  }
  window.__model = model;

  // Answer of the switch and part of the status.
  function saverDto() {
    var cap = config.UploadCapacityMbps;
    return {
      Enabled: model.saver,
      StreamLimitMbps: config.BandwidthSaverStreamMbps != null ? config.BandwidthSaverStreamMbps : Math.min(2.5, cap),
      DownloadPoolMbps: config.BandwidthSaverDownloadMbps != null ? config.BandwidthSaverDownloadMbps : Math.min(3, cap)
    };
  }
  // Remote sessions that play, paused ones included; streams waiting for playback or in their grace period play nothing.
  function isPlaying(t) { return t.State === 'Active' || t.State === 'Inactive'; }
  function playing() { return model.Streams.filter(isPlaying); }
  // Why a playing stream cannot be restarted; "Block" of a stream stands for what the server reads from its session.
  function restartBlocked(t) {
    return !model.Active ? 'PluginInactive' : t.Block || (t.PausedForSeconds !== null ? 'Paused' : undefined);
  }
  function remoteStream(t, extra) {
    return Object.assign({ UserName: t.UserName, DeviceName: t.DeviceName, SeriesName: t.SeriesName, SeasonNumber: t.SeasonNumber,
      EpisodeNumber: t.EpisodeNumber, ItemName: t.ItemName, Key: t.Key, ItemId: t.ItemId }, extra);
  }
  function statusStream(t) {
    var s = Object.assign({ Playing: isPlaying(t) }, t);
    if (s.Playing) { s.RestartBlocked = restartBlocked(t); }
    if (t.PositionSeconds !== null || t.RuntimeSeconds !== null) {
      s.Paused = t.PausedForSeconds !== null;
      if (t.PositionSeconds !== null && !s.Paused) {
        s.PositionSeconds = Math.min(t.PositionSeconds + Math.floor((Date.now() - t.positionAt) / 1000), t.RuntimeSeconds ?? Infinity);
      }
    }
    delete s.positionAt;
    delete s.Block;
    delete s.NoStop;
    return s;
  }
  // 'stop-partial' keeps anna playing, 'stop-none' everybody, 'stop-unsupported' anna, whose player has no media control but a
  // second session.
  // window.__switching = user name: that app is switching over to a restarted playback, so it plays nothing and is not confirmed.
  function stopStreams(targets) {
    var kept = targets.filter(function (t) {
      return t.UserName === window.__switching || t.NoStop || scenario === 'stop-none' || (scenario === 'stop-partial' && t.UserName === 'anna');
    });
    model.Streams = model.Streams.filter(function (t) { return targets.indexOf(t) < 0 || kept.indexOf(t) >= 0; });
    var notConfirmed = kept.map(function (t) {
      if (t.UserName !== window.__switching) { return remoteStream(t, t.NoStop ? { Reason: 'NoRemoteControl' } : {}); }
      t.State = 'Pending';
      return remoteStream(t, { Reason: 'Restarting' });
    });
    return { Total: targets.length, Stopped: targets.length - kept.length, NotConfirmed: notConfirmed };
  }
  // 'restart-partial' leaves anna playing, 'restart-none' everybody; window.__notConfirmed = reason does so for any scenario.
  // A restarted stream is new: it moves to the end of the server's list, with the limit of the bandwidth saver while that is on.
  function restartStreams(targets) {
    var told = [], skipped = [], notConfirmed = [];
    targets.forEach(function (t) {
      var block = restartBlocked(t);
      if (block) { skipped.push(remoteStream(t, { Reason: block })); return; }
      told.push(t);
      var reason = window.__notConfirmed
        || (scenario === 'restart-none' || (scenario === 'restart-partial' && t.UserName === 'anna') ? 'KeepsPlaying' : '');
      if (reason) { notConfirmed.push(remoteStream(t, { Reason: reason })); return; }
      t.SinceUtc = new Date().toISOString();
      if (model.saver) {
        Object.assign(t, SAVING);
        t.ReservedMbps = reservation(t);
      }
      model.Streams.splice(model.Streams.indexOf(t), 1);
      model.Streams.push(t);
    });
    return { Total: told.length, Restarted: told.length - notConfirmed.length, NotConfirmed: notConfirmed, Skipped: skipped };
  }
  // The four actions; a single one answers 400, 404 and 409 like the server. window.__actionFail = 500 or 'none' (no answer)
  // lets them fail. With window.__actionHold the answer waits until window.__release() is called.
  var held = [];
  window.__release = function () { held.splice(0).forEach(function (send) { send(); }); };
  function reply(value, ms) {
    if (!window.__actionHold) { return delay(value, false, ms); }
    return new Promise(function (res) { held.push(function () { res(JSON.parse(JSON.stringify(value))); }); });
  }
  function action(name, request) {
    if (window.__actionFail) { return delay(window.__actionFail === 500 ? { status: 500 } : {}, true); }
    var restart = name.indexOf('Restart') === 0;
    var ms = window.__actionDelay || (restart ? 2000 : 1500);
    var answer = restart ? restartStreams : stopStreams;
    if (/Streams$/.test(name)) { return reply(answer(playing()), ms); }
    var body = JSON.parse(request.data || 'null');
    if (!body || !body.Key || !body.ItemId || request.contentType !== 'application/json') { return refuse(400); }
    var targets = playing().filter(function (t) { return t.Key === body.Key && t.ItemId === body.ItemId; });
    if (!targets.length) { return refuse(404); }
    if (restart && restartBlocked(targets[0])) { return refuse(409, { Reason: restartBlocked(targets[0]) }); }
    return reply(answer(targets), ms);
  }

  // Same formulas as on the server (UploadUsage and the status mapping); ended streams are not modelled.
  function buildStatus() {
    var cap = config.UploadCapacityMbps, reserve = config.SafetyReserveMbps, windowS = config.AveragingWindowSeconds;
    var measured = model.state === 'Valid' ? model.measured : null;
    var saver = saverDto();
    var limited = model.Active && (model.saver || config.LimitDownloads !== false);
    var dls = model.downloads;
    var sum = function (list) { return list.reduce(function (n, x) { return n + x.RateMbps; }, 0); };
    var open = dls.items.map(function (x) {
      var d = Object.assign({}, x, { Unlimited: !limited || x.unlimited, unlimitedByFailure: !!x.failed });
      delete d.unlimited; delete d.age; delete d.failed;
      return d;
    });
    var shared = open.filter(function (d) { return !d.Unlimited; });
    var rate = sum(shared), exempt = Math.min(cap, sum(open) - rate);
    var max = model.saver ? saver.DownloadPoolMbps : config.DownloadMaxMbps != null ? config.DownloadMaxMbps : Math.min(20, cap);
    var min = model.saver ? saver.DownloadPoolMbps : config.DownloadMinMbps != null ? config.DownloadMinMbps : Math.min(4, max);
    var reserved = 0, contained = 0;
    model.Streams.forEach(function (t) {
      reserved += t.ReservedMbps;
      if (t.State !== 'Pending') { contained += t.ReservedMbps * Math.min(1, (Date.now() - Date.parse(t.SinceUtc)) / (windowS * 1000)); }
    });
    var other = measured === null ? exempt : Math.max(0, exempt, measured - rate - contained);
    var rest = cap - reserve - reserved - other;
    var target = Math.min(max, Math.max(min, rest));
    var budget = shared.length && dls.budget !== null ? Math.min(dls.budget, target) : target;
    var downloads = dls.failing ? rate : Math.min(rate, budget);

    // Failing without a single failed download: the calculation failed, nothing is limited.
    var calculated = limited && !model.failed && (!dls.failing || open.some(function (d) { return d.unlimitedByFailure; }));
    // Nominal share: per user with limited downloads, then per download. None if not limited.
    var perUser = {};
    shared.forEach(function (d) { perUser[d.UserId] = (perUser[d.UserId] || 0) + 1; });
    var users = {};
    open.forEach(function (d) {
      if (!d.Unlimited && calculated && !d.unlimitedByFailure) { d.BudgetMbps = round(budget / Object.keys(perUser).length / perUser[d.UserId]); }
      var u = users[d.UserId] || (users[d.UserId] = { UserId: d.UserId, UserName: d.UserName, ActiveCount: 0, RateMbps: 0, Unlimited: d.Unlimited });
      u.ActiveCount++;
      u.RateMbps = round(u.RateMbps + d.RateMbps);
      if (d.BudgetMbps !== undefined) { u.BudgetMbps = round((u.BudgetMbps || 0) + d.BudgetMbps); }
    });
    open.forEach(function (d) {
      if (d.BudgetMbps === undefined) { delete users[d.UserId].BudgetMbps; }
      delete d.unlimitedByFailure;
    });

    return {
      Enabled: model.Enabled, Active: model.Active, RuntimeError: model.RuntimeError, ConfigErrors: model.ConfigErrors,
      Upload: model.Active && !model.failed ? {
        CapacityMbps: cap, SafetyReserveMbps: reserve, StreamsMbps: round(reserved), OtherMbps: round(other), DownloadsMbps: round(downloads),
        UsedMbps: round(reserved + other + downloads),
        AvailableMbps: round(Math.max(0, rest - (limited && shared.length ? min : 0))),
        Measurement: { State: model.state, AverageMbps: measured, LatestMbps: measured, AgeSeconds: model.age, WindowSeconds: windowS }
      } : null,
      HighestLimitMbps: Math.max.apply(null, config.LimitsMbps), Streams: model.failed ? [] : model.Streams.map(statusStream), Warnings: model.Warnings,
      ReleasePausedAfterMinutes: config.ReleasePausedAfterMinutes,
      BandwidthSaver: saver, RemoteStreams: model.unreadable ? undefined : playing().map(function (t) { return remoteStream(t, { RestartBlocked: restartBlocked(t) }); }),
      // Jellyfin leaves null values out.
      Downloads: model.Active ? {
        ActiveCount: open.length, RateMbps: round(rate), BudgetMbps: calculated ? round(budget) : undefined, TargetMbps: calculated ? round(target) : undefined,
        MinMbps: limited ? min : undefined, MaxMbps: limited ? max : undefined, Failing: limited && !!dls.failing,
        Items: open, Users: Object.keys(users).map(function (k) { return users[k]; })
      } : undefined
    };
  }

  // &auto=1: values change on every request (measured upload, countdown), order and count stay.
  var tick = 0;
  function autoStep() {
    tick++;
    if (model.measured !== null) { model.measured = round(Math.max(0, model.measured + (tick % 2 ? 0.7 : -0.7))); }
    model.Streams.forEach(function (t) {
      if (t.ReleasingInSeconds !== null) { t.ReleasingInSeconds = Math.max(0, t.ReleasingInSeconds - 10); }
      if (t.PausedForSeconds !== null) { t.PausedForSeconds += 10; }
    });
    model.downloads.items.forEach(function (d) {
      d.RateMbps = round(Math.max(0, d.RateMbps + (tick % 2 ? 0.3 : -0.3)));
      if (d.ProgressPercent !== null) { d.ProgressPercent = Math.min(100, d.ProgressPercent + 1); }
    });
  }
  // Visibility like Jellyfin: __hide() = viewhide, __show() = viewshow (to check that polling stops and restarts).
  window.__hide = function () { document.getElementById('UploadShaperConfigPage').dispatchEvent(new Event('viewhide')); };
  window.__show = function () { document.getElementById('UploadShaperConfigPage').dispatchEvent(new Event('viewshow')); };

  var delay = function (v, fail, ms) {
    return new Promise(function (res, rej) { setTimeout(function () { fail ? rej(v) : res(JSON.parse(JSON.stringify(v))); }, ms || 150); });
  };
  // Like ApiClient.ajax, which rejects with the Response.
  var refuse = function (status, body) {
    return new Promise(function (res, rej) {
      setTimeout(function () { rej({ status: status, json: function () { return Promise.resolve(body); } }); }, 150);
    });
  };
  window.__saves = [];
  window.__statusCalls = 0;
  window.__requests = [];
  window.ApiClient = {
    getUrl: function (p, query) { return '/' + p + (query ? '?' + new URLSearchParams(query) : ''); },
    // The switch and the stop and restart actions.
    ajax: function (request) {
      var call = request.type + ' ' + request.url;
      window.__requests.push(request.data ? call + ' ' + request.data : call);
      if (call.indexOf('PUT /UploadShaper/BandwidthSaver?enabled=') === 0) {
        if (scenario === 'saver-fail') { return delay({ status: 500 }, true, 600); }
        model.saver = /enabled=true$/.test(call);
        // 'saver-lost': the server switches, the answer never arrives.
        if (scenario === 'saver-lost') { return delay({}, true, 600); }
        return delay(saverDto(), false, 600);
      }
      var name = /^POST \/UploadShaper\/((?:Stop|Restart)Streams?)$/.exec(call);
      if (name) { return action(name[1], request); }
      return refuse(404);
    },
    getPluginConfiguration: function () { return delay(config); },
    updatePluginConfiguration: function (id, cfg) {
      if (window.__failSave) { return delay(window.__failSave, true); }
      window.__saves.push({ id: id, config: JSON.parse(JSON.stringify(cfg)) });
      config = JSON.parse(JSON.stringify(cfg));
      return delay({ ok: true });
    },
    // Covers: posters in covers/; unknown ids give a 404 (broken image, on purpose).
    getScaledImageUrl: function (id) { return 'covers/' + id + '.jpg'; },
    getJSON: function (url) {
      if (url === '/UploadShaper/Users') {
        // window.__usersMode: 'ok' lets "Try again" succeed, 'hang' never answers.
        if (window.__usersMode === 'hang') { return new Promise(function () {}); }
        return scenario === 'users-error' && window.__usersMode !== 'ok' ? delay({ status: 500 }, true) : delay(users);
      }
      window.__statusCalls++;
      if (auto && window.__statusCalls > 1) { autoStep(); }
      if (scenario === 'loading') { return new Promise(function () {}); }
      return scenario === 'error' ? delay({ status: 500 }, true) : delay(buildStatus());
    }
  };
  var toastTimer;
  window.Dashboard = {
    showLoadingMsg: function () { document.getElementById('hx-loading').hidden = false; },
    hideLoadingMsg: function () { document.getElementById('hx-loading').hidden = true; },
    processPluginConfigurationUpdateResult: function () {
      Dashboard.hideLoadingMsg();
      var t = document.getElementById('hx-toast'); t.textContent = 'Settings saved.'; t.hidden = false;
      clearTimeout(toastTimer); toastTimer = setTimeout(function () { t.hidden = true; }, 2500);
    }
  };

  fetch(PAGE_URL).then(function (r) {
    if (!r.ok) { throw new Error('HTTP ' + r.status); }
    return r.text();
  }).then(function (html) {
    var doc = new DOMParser().parseFromString(html, 'text/html');
    var host = document.getElementById('hx-host');
    var scripts = Array.prototype.slice.call(doc.body.querySelectorAll('script'));
    scripts.forEach(function (s) { s.parentNode.removeChild(s); });
    host.innerHTML = doc.body.innerHTML;
    // Like Jellyfin: run the scripts after inserting, then fire pageshow.
    var page = host.querySelector('[data-role=page]');
    scripts.forEach(function (s) {
      var n = document.createElement('script'); n.textContent = s.textContent;
      page.appendChild(n);
    });
    page.dispatchEvent(new Event('viewshow'));
    page.dispatchEvent(new Event('pageshow'));   // both events as in different Jellyfin versions; one start is enough
  }).catch(function (e) {
    document.getElementById('hx-host').textContent = 'Could not load configPage.html: ' + e.message;
  });
})();
