# Changelog

## 1.1.1

- Reserve only what the app asks for: its own maximum now decides the stream
  limit and the reservation, so a 4 Mbps app playing an 8.24 Mbps source holds
  4 Mbps instead of 8.24. A stream that is played directly still reserves its
  source, which can be more than the shown limit.
- A repeated request keeps the limit and follows the new maximum. If it needs a
  higher step than the last one, the limit is calculated anew.
- A maximum of 0 or less in the request counts as none; the stream limit is sent
  to Jellyfin instead.
- The stream card says when the app asked for less than the source. API:
  `ClientMaxMbps` and the reason `FitsClientLimit`. See [API](docs/api.md).
- The stream cards show how far playback is, as a bar and as position and
  runtime. The page counts on between two status requests. API:
  `PositionSeconds`, `RuntimeSeconds` and `Paused`.
- Right after a restart, a late stop report of the replaced playback no longer
  hides the stream: status, stop and restart still find it, and it stays
  reserved once.
- A stop is confirmed by the app's stop report, or by 12 seconds without
  playback and without a report. It then takes about 12 to 20 instead of 5
  seconds.
- A restart shortly after a start or another restart keeps the position, also if
  the app reports zero while it loads.
- An app without remote control is restarted through its second session, if it
  has exactly one that matches. A stop goes to both.
- If a stop is not confirmed for an app without remote control that has such a
  second session, the page says that the app does not support stopping
  remotely. API: the reason `NoRemoteControl`.
- Compatibility as tested:
  - Jellyfin Web (Chrome, Firefox), Android TV 0.20.3 and Jellyfin Media Player
    1.12.0: restart and stop work.
  - Wholphin 1.1.2: stop works; restart is ignored and reported.
  - Jellyfin for Android, native player: restart through its second session;
    the app does not support stop.
  - Apple devices and Safari: not tested.
- Verified in Jellyfin 12.2 with Jellyfin Web: the position after a restart, a
  hand-picked audio track and the bandwidth saver.

## 1.1.0

- Restart for all active remote streams or a single one: the app is told to
  play the same item again at the current position and gets a newly calculated
  stream limit. Restart was not verified on a real server at this release, see
  1.1.1.
- Every stream card has a Restart and a Stop button; a reason on the card says
  why a stream cannot be restarted.
- API: `RestartStreams`, `RestartStream` and `StopStream`; the status says which
  streams are playing and can be restarted. See [API](docs/api.md).

## 1.0.0

First public release, for Jellyfin 12.2 and newer.

- Each new remote stream gets a configured stream limit: the largest that fits
  into the free upload, up to the first step that covers the source, or the
  lowest if none fits.
- Remote direct downloads share one bandwidth budget; selected users can
  download without a limit.
- Optional upload measurement from a JSON URL.
- Bandwidth saver with fixed low limits.
- Button to stop the active remote streams.
- Paused streams release their bandwidth until they resume.
- Settings page with the status of streams and downloads, and a status API.
