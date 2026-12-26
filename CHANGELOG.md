# Changelog

## 1.1.0

- Restart for all active remote streams or a single one: the app is told to
  play the same item again at the current position and gets a newly calculated
  stream limit. Restart is not yet verified on a real server.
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
