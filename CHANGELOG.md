# Changelog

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
