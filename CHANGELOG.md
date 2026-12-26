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
- Verified in Jellyfin 12.2 with Jellyfin Web: restart, the position after it, a
  hand-picked audio track, the bandwidth saver and stopping a single stream. For
  other apps this is not verified.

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
