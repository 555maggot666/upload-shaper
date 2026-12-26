# UI harness for the configuration page

Static test page: loads the real `configPage.html` with `fetch`, imitates a dark Jellyfin dashboard
and mocks `ApiClient`, `Dashboard` and the `pageshow` event. No build, no dependencies.

Start (pick a free port, serve the repository root):

```
python3 -m http.server 8123 --directory <repo-root>
# http://localhost:8123/tools/ui-harness/harness.html?scenario=several&theme=light&auto=1  (theme, auto and clean are optional)
```

With `&clean=1` (e.g. `harness.html?scenario=showcase&clean=1`) the page looks like the dashboard: header with title and
avatar, side navigation with group titles (from 900 px; below that only a menu icon), no scenario list. The header and
navigation are scenery without links.

Scenarios via `?scenario=` (default `several`):

- Upload: `several` (3 streams with other upload, long title, e-mail user name), `idle` (no streams), `one` (one stream),
  `full` (safety reserve used up), `over` (over capacity).
- Direct downloads: `download-one` (one download at the maximum), `download-several` (three downloads, budget still rising),
  `download-streams` (reduced by active streams), `download-min` (only the minimum is left), `download-none` (limit on, no download),
  `download-off` (limit off, downloads count as other upload), `download-error` (the throttle failed, downloads are not limited), `download-partial` (only one download could not be limited),
  `download-user` (two downloads of one user and one of another), `download-unlimited` (unlimited and normal user, long names),
  `download-no-cover` (no cover, broken cover, unknown title, unknown user, API key), `download-progress` (unknown, 0 %, resumed 63 %, 100 %).
- Users with unlimited downloads (setting): `users-empty` (none selected), `users-filled` (two selected plus one deleted id,
  which disappears on save), `users-many` (40 long names, 12 selected), `users-error` (user list fails: saving keeps the ids).
- Measurement: `measurement-stale`, `measurement-down`, `measurement-invalid`, `measurement-off` (no URL configured).
- Cards: `no-cover` (one stream without image, one with a broken image URL), `unknown-bitrate`, `states` (starting, ending, direct stream, transcode, no playback session),
  `client-limit` (apps that ask for less than the source: transcode, the longest numbers, unknown source, direct play that
  still reserves the source, waiting for playback), `playback` (playback position: playing, paused, runtime unknown, the longest
  texts on an inactive stream, and two cards that show none: ending and position unknown; it counts on with the clock and
  follows `PositionSeconds`, `RuntimeSeconds` and `PausedForSeconds` in `__model`, with `positionAt = Date.now()` for a new position).
- Paused streams: `paused-active` (one stream paused for 3 min, still reserved), `paused-inactive` (only one inactive stream, paused
  for 25 min), `paused-mixed` (playing, paused and inactive with a long title, one download).
- Already running streams: `adopted` (no limit and no bar: direct play, transcode, unknown bitrate paused for 3 min with a long
  title, one ending, plus one normal stream).
- README screenshots, all with 50 Mbps capacity, 5 Mbps reserve, at most 9 Mbps for downloads, unlimited downloads for
  lena only and the same devices; streams are listed oldest first: `showcase` (4 streams, 2 downloads),
  `showcase-downloads` (2 streams, 4 downloads, one unlimited), `showcase-saver` (bandwidth saver on, 2 streams,
  2 downloads), `showcase-paused` (limited, minimum limit, paused for 3 min, inactive for 25 min, 2 downloads),
  `showcase-phone` (bandwidth saver on, 4 streams, 2 downloads; the oldest stream is a film far above its limit, for the phone image),
  `showcase-settings` (the data of `showcase`, for the settings form).
- Errors and special cases: `loading` (status request never answers; runs into the page timeout after 15 s), `warnings` (global and user limit),
  `stored-download` (download maximum saved as 20: an error at the field once the capacity is lower),
  `error` (status request fails), `calc-error` (the calculation fails: no upload and streams, downloads stay listed), `invalid` (ConfigErrors), `inactive` (RuntimeError), `disabled` (plugin off).
- Bandwidth saver: `saver-on` (two streams keep their old limit, two users share the download pool), `saver-off` (one stream keeps the
  saver limit), `saver-fail` (switching fails, the switch flips back), `saver-settings` (stored stream limit above the capacity: saver
  without effect; "Save" opens the closed settings section at the field), `saver-lost` (switched, but the answer is lost; the
  message disappears with the next status).
- Stop active streams: `stop-full` (all stop; also for the dialog), `stop-partial` (one is not confirmed), `stop-none` (none is
  confirmed), `stop-unsupported` (anna's app has no media control but a second session: its stop is not confirmed and says that
  stopping remotely is not supported), `stop-unreadable` (sessions unreadable: buttons disabled with explanation). The answer takes 1.5 s. `idle` has no
  remote stream (buttons disabled); for an empty dialog set `__model.Streams = []` while it is open.
- Restart streams and the buttons on the cards: `cards-actions` (long texts and every state of the buttons: each reason why a
  restart is not possible, waiting for playback, grace period, inactive, bandwidth saver), `restart-full` (all restart; a
  restarted stream gets the saver limit and moves to the end of the server's list; its card keeps its place), `restart-partial` (one is not confirmed, one is skipped as
  paused), `restart-none` (none is confirmed), `restart-blocked` (none can be restarted: top button disabled with explanation).
  The answer takes 2 s; `window.__actionDelay` (ms) changes it and that of a stop. `window.__notConfirmed = 'NotReported'`
  (or another reason) leaves restarts unconfirmed, `window.__switching = 'anna'` answers a stop as for an app that is switching over.
  `window.__actionFail = 500` or `'none'` lets the actions fail, `window.__actionHold = true` holds answers back until
  `window.__release()`. A single action gets 404 if `__model` no longer has that playing item and
  409 if it cannot be restarted: change `__model` while the dialog is open.

`&theme=light` (light background) or `&theme=nobg` (no background, no `--theme-body-background`, white canvas) check light themes.
With `&auto=1` values change on every request (measured upload, release countdown drops by 10 s, pause time grows by 10 s) to check the 10 s reload
(scroll and focus stay, the `<img>` stays the same node).
`window.__hide()` / `window.__show()` fire `viewhide` / `viewshow` (polling stops and restarts); `window.__statusCalls` counts the status requests.
Covers are posters in `covers/` (the mocked `getScaledImageUrl` returns `covers/<id>.jpg`, `ImageItemId` is the file name);
unknown ids such as `missing-on-purpose` fail to load on purpose. The posters belong to their respective rights holders.
They are used only as mock content and do not fall under the GPL.
`window.__model` is the mock server state (change it in the console, then press "Refresh"; e.g. `__model.state = 'NotConfigured'` for unlimited
downloads without a measurement). The bar segments, budgets and user totals are calculated from it with the same formulas as on the server.

Saving goes to the mock; `window.__saves` holds the sent configurations, `window.__requests` the calls of the switch and of the stop and restart buttons (with their body).
The `emby-*` elements are only roughly imitated, the real look comes from Jellyfin.
