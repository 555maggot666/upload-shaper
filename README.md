<p align="center">
  <img src="docs/images/logo.svg" width="96" alt="Upload Shaper logo">
</p>

# Upload Shaper

A Jellyfin plugin that fits remote streams and downloads into your home
upload bandwidth.

[![CI](https://github.com/555maggot666/upload-shaper/actions/workflows/ci.yml/badge.svg)](https://github.com/555maggot666/upload-shaper/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/555maggot666/upload-shaper)](https://github.com/555maggot666/upload-shaper/releases)
[![License](https://img.shields.io/github/license/555maggot666/upload-shaper)](LICENSE)
[![Jellyfin 12.2+](https://img.shields.io/badge/Jellyfin-12.2%2B-00a4dc)](https://jellyfin.org)

![Upload Shaper status page with the upload bar, four streams with their limits and two downloads](docs/images/hero.png)

## The problem

A home connection often has little upload. Jellyfin only knows a fixed
limit for remote playback:

- Set it too high, and several viewers together overrun the upload.
  Everyone buffers.
- Set it too low, and a single viewer gets poor quality although most of
  the upload is unused.

## What it does

- Gives each **new** remote stream one of your stream limits: the largest that
  fits into the free upload, up to the first step that covers what the stream
  needs: the source bitrate, or the app's own maximum if that is lower. If none
  fits, it gets the lowest. A stream is never refused.
- Lets remote direct downloads share what the streams leave over. Selected
  users can download without a limit.
- Optionally reads a measured upload value, so that other traffic on your
  connection counts too.
- Has a bandwidth saver that switches to fixed low limits.
- Can restart active remote streams, all at once or one by one: playback
  continues at the same position with a new stream limit. Not every app can do
  that, see [restart streams](docs/how-it-works.md#restart-streams).
- Can stop active remote streams, all at once or one by one.
- Releases the bandwidth of streams that stay paused.
- Shows streams, downloads and the use of your upload on its settings page.

## Screenshots

Downloads share the budget, one user is unlimited:

![Status page with two streams and four downloads; three downloads get 3 Mbps each, one is unlimited](docs/images/downloads.png)

On a phone, with the bandwidth saver on:

<img src="docs/images/phone.png" width="300" alt="Status page on a phone: upload bar and a stream limited to 2.5 Mbps by the bandwidth saver, with Restart and Stop buttons">

## Example

Capacity 30, safety reserve 3, stream limits 10, 6 and 4 (all in Mbps).
Five streams start one after another. None ends, and there is no other
upload.

| Source bitrate | Free before | Limit | Why |
|---|---|---|---|
| 12 | 27 | 10 | Highest limit |
| 8 | 17 | 10 | Fits, reserves 8 |
| 5 | 9 | 6 | Fits, reserves 5 |
| 12 | 4 | 4 | Limited by free upload |
| 3 | 0 | 4 | Minimum, nothing fits |

The app's maximum counts too: an 8.24 Mbps source gets the limit 4 and reserves
4 Mbps if the app asks for at most 4, and the limit 6 with 5 Mbps reserved if it
asks for at most 5. Direct play still reserves the source.

See [how a stream limit is chosen](docs/how-it-works.md#how-a-stream-limit-is-chosen).

## Install

Requires Jellyfin 12.2 or newer.

1. Open Dashboard → Plugins → **Manage Repositories** and add this URL
   under **Repositories**:

   ```
   https://raw.githubusercontent.com/555maggot666/upload-shaper/main/manifest.json
   ```

2. Install **Upload Shaper** from the plugin catalog.
3. Restart Jellyfin.

To install the ZIP by hand, see [manual installation](docs/install-manual.md).

## First setup

Open Dashboard → Plugins → **Upload Shaper**. The plugin starts with a
capacity of 30 Mbps, so set your own values first.

1. **Upload capacity (Mbps):** the upload of your connection. Keep or
   adjust the **Safety reserve (Mbps)**.
2. **Stream limits (Mbps, comma-separated):** the steps a new stream can
   get. The default is `10, 6, 4`; the lowest one must not exceed your
   capacity. With 3 Mbps or less, also lower the reserve, see
   [small upload](docs/configuration.md#small-upload). Select **Save**.
3. In Jellyfin, under Dashboard → Playback → Streaming, set **Internet
   streaming bitrate limit (Mbps)** to 0 (no limit) or at least your
   highest stream limit. A limit above 0 set for a user replaces this one for
   that user, so keep user limits at 0 or at least that high too.
4. Behind a reverse proxy, add it under Dashboard → Networking → **Known
   proxies** and restart Jellyfin. Otherwise every client counts as local,
   and nothing is limited.

All settings are described in [configuration](docs/configuration.md).

## Limitations

- The limit of a running stream cannot be changed in place. A new one needs a
  restart of the playback, which interrupts it for a few seconds and does not
  work with every app.
- Direct Play is not throttled. A limit only takes effect when Jellyfin
  transcodes because of it. Direct play reserves the source bitrate, which can
  be more than the shown limit.
- Live TV is not supported: do not expect a limit for it.
- Of the downloads, only Jellyfin's download endpoint
  (`/Items/{id}/Download`) is throttled.
- Only Jellyfin 12.2 and newer is supported.

Verified on one real server (Jellyfin 12.2): LAN downloads are not throttled;
two remote downloads share the budget equally; switching the bandwidth saver on
or off acts on running downloads at once and on new streams; "Stop active
streams"; a paused stream releases its bandwidth after the timeout and reserves
it again on resume. Not yet observed on a real server, only covered by automated
tests: taking over streams that were already running; users with unlimited
downloads; the effect of the app's maximum on limit and reservation.

Restart and stop as tested with Jellyfin 12.2:

| App | Restart | Stop |
|---|---|---|
| Jellyfin Web (Chrome, Firefox) | works | works |
| Android TV 0.20.3 | works | works |
| Jellyfin Media Player 1.12.0 | works | works |
| Wholphin 1.1.2 | ignored by the app, reported | works |
| Jellyfin for Android, native player | through its second session | not supported by the app |
| Apple devices, Safari | not tested | not tested |

With Jellyfin Web, the position after a restart, a hand-picked audio track and
the bandwidth saver are verified too. **Other apps and versions are not
verified.**

## FAQ

### Why does my stream have no limit?

The client may be on the local network (or behind a proxy that is not
listed in **Known proxies**), the stream may have been running already when
the plugin first saw it, it may play via Direct Play, or it is Live TV. The
plugin also does nothing while it is disabled or its configuration is
invalid; the settings page shows configuration errors.

### Do I need an upload measurement?

No. Without one, the plugin calculates with its own streams and downloads
only. A [measurement URL](docs/upload-measurement.md) also covers other
traffic on your connection.

### Are clients on the local network affected?

No. They are neither limited nor counted.

### Does it change Jellyfin settings?

No. Jellyfin's own limits stay as you set them and still apply.

## Documentation

- [How it works](docs/how-it-works.md)
- [Configuration](docs/configuration.md)
- [Upload measurement](docs/upload-measurement.md)
- [API](docs/api.md)
- [Manual installation](docs/install-manual.md)
- [Development](docs/development.md)
- [Changelog](CHANGELOG.md)

## Contributing

Bug reports and small pull requests are welcome, see
[CONTRIBUTING.md](CONTRIBUTING.md).

## AI disclosure

Code, tests and documentation were written primarily with an LLM (Claude
Code) under the direction of the maintainer. The plugin runs on the
maintainer's own server.

## License

[GNU General Public License v3.0](LICENSE).

The posters shown in the screenshots and stored in
`tools/ui-harness/covers/` belong to their rights holders. They are not
covered by the GPL.
