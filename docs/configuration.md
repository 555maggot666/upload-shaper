# Configuration

See also: [How it works](how-it-works.md), [Upload measurement](upload-measurement.md), [API](api.md).

## Configuration page

Dashboard → Plugins → **Upload Shaper**. From top to bottom the page shows:

- the **Bandwidth saver** switch and the **Restart active streams** and **Stop active streams** buttons; every stream card has
  its own **Restart** and **Stop** buttons. All of them act without "Save", see [Bandwidth saver](how-it-works.md#bandwidth-saver),
  [Restart streams](how-it-works.md#restart-streams) and [Stop active streams](how-it-works.md#stop-active-streams).
- configuration errors and warnings about [Jellyfin limits](how-it-works.md#jellyfin-limits).
- **Active streams**: one bar showing how the upload is used (streams, downloads, other upload, free, safety reserve), the
  download budget and its reason, the state of the [measurement](upload-measurement.md#measurement-states) and one card per
  stream with cover, title, user and device, source bitrate against the stream limit (and what is reserved, if that is more than the limit), the reason, the play method and the start
  time. A paused stream also says for how long. An [already running stream](how-it-works.md#already-running-streams) without a
  known limit has no bar; its card shows the source bitrate, what is reserved and "Already running. Limit not set by the
  plugin." An inactive stream is shown muted with a dashed border; it is not part of the bar or of the number of active streams.
- **Active downloads**: one card per remote download with cover, title, user, device and client, the current speed next to its
  budget (or `Unlimited`), a bar of speed against budget, the progress if known and when it started. With several downloads of
  one user, each card also shows the total of that user. The progress is the position requested with `Range` plus the bytes
  sent; it is left out if the size is unknown (for example with compression).
- **Settings**, described below.

While the page is visible it reloads the status every 10 s; "Refresh" reloads at once. Input is checked before saving and
errors are shown at the field.

![Settings section of the configuration page with example values](images/settings.png)

## Settings

Values in Mbps may have decimals (1 Mbps = 1,000,000 bit/s). Each entry gives the label on the page, the XML name, the allowed
values and the default. The screenshot above shows example values, not the defaults.

- **Enable plugin** (`Enabled`): `true` or `false`, default `true`. When disabled, streams and downloads are not limited.
- **Upload capacity (Mbps)** (`UploadCapacityMbps`): above 0, up to 100000, not below the lowest stream limit. Default `30`.
  The total upload bandwidth of your connection.
- **Safety reserve (Mbps)** (`SafetyReserveMbps`): 0 or more, lower than the capacity. Default `3`. Kept free for other
  traffic.
- **Stream limits (Mbps, comma-separated)** (`LimitsMbps`, one `<Mbps>` element each): at least one value, each above 0 and up
  to 100000. Default `10, 6, 4`. They are sorted from high to low and duplicates are dropped.
- **Limit direct downloads** (`LimitDownloads`): `true` or `false`, default `true`. Remote
  [direct downloads](how-it-works.md#direct-downloads) share one bandwidth budget.
- **Minimum for all downloads (Mbps)** (`DownloadMinMbps`): above 0, not above the maximum. Default `4`, or the maximum if that
  is lower. Downloads keep this bandwidth even when streams need more.
- **Maximum for all downloads (Mbps)** (`DownloadMaxMbps`): above 0, not above the capacity. Default `20`, or the capacity if
  that is lower.
- **Users with unlimited downloads** (`UnlimitedDownloadUserIds`, one `<UserId>` element each): Jellyfin user IDs, default
  empty. See [Users with unlimited downloads](how-it-works.md#users-with-unlimited-downloads). Unreadable IDs are ignored and
  logged as a warning; unknown IDs are ignored.
- **Bandwidth saver** (`BandwidthSaver`): `true` or `false`, default `false`. Only the switch changes it.
- **Limit per new stream (Mbps)** (`BandwidthSaverStreamMbps`, under **Bandwidth saver settings**): above 0, not above the
  capacity. Default `2.5`, or the capacity if that is lower.
- **Download pool (Mbps)** (`BandwidthSaverDownloadMbps`, under **Bandwidth saver settings**): above 0, not above the
  capacity. Default `3`, or the capacity if that is lower. All limited downloads together while the saver is on.
- **Measurement URL (optional)** (`MeasurementUrl`): empty, or an `http` or `https` address. Default empty. See
  [Upload measurement](upload-measurement.md#json-format).
- **Averaging window (seconds)** (`AveragingWindowSeconds`): whole number from 10 to 3600, default `60`. The measured upload is
  averaged over this period.
- **Grace period (seconds)** (`GraceSeconds`): whole number from 0 to 86400, default `30`. How long a limit stays reserved after
  playback ends. If the client disconnects without stopping playback, it stays for at least 30 s.
- **Release paused streams after (minutes)** (`ReleasePausedAfterMinutes`): whole number from 0 to 1440, default `10`; 0 =
  never. See [Paused streams](how-it-works.md#paused-streams).

### Small upload

The download minimum and maximum and the two bandwidth saver values follow the capacity while you type, as long as you have
not set them. They are saved as unset, so they keep following it. A value you typed or saved yourself is never changed: if it
does not fit, the error is shown at the field.

The other pre-filled values may need lowering:

| Your capacity | Lower before saving |
|---|---|
| below 4 | the lowest stream limit (4) |
| 3 or less | also **Safety reserve** (3), which must be lower than the capacity |

All values in Mbps.

### Invalid values

An invalid configuration switches the limiting of streams and downloads off, and the measurement source is not polled. The
errors are shown on the configuration page and in the [status response](api.md#status).

The download minimum and maximum are only checked while `LimitDownloads` is on. The two bandwidth saver values are always
checked, also while the saver is off.

## Configuration file

The file is `plugins/configurations/Jellyfin.Plugin.UploadShaper.xml` in Jellyfin's data directory. The data directory depends
on the installation, see [Official Docker image](install-manual.md#official-docker-image),
[linuxserver image](install-manual.md#linuxserver-image) and [Linux package](install-manual.md#linux-package).

Complete example with the default values:

```xml
<?xml version="1.0" encoding="utf-8"?>
<PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <Enabled>true</Enabled>
  <UploadCapacityMbps>30</UploadCapacityMbps>
  <SafetyReserveMbps>3</SafetyReserveMbps>
  <LimitsMbps>
    <Mbps>10</Mbps>
    <Mbps>6</Mbps>
    <Mbps>4</Mbps>
  </LimitsMbps>
  <MeasurementUrl />
  <AveragingWindowSeconds>60</AveragingWindowSeconds>
  <GraceSeconds>30</GraceSeconds>
  <ReleasePausedAfterMinutes>10</ReleasePausedAfterMinutes>
  <LimitDownloads>true</LimitDownloads>
  <DownloadMinMbps>4</DownloadMinMbps>
  <DownloadMaxMbps>20</DownloadMaxMbps>
  <UnlimitedDownloadUserIds />
  <BandwidthSaver>false</BandwidthSaver>
  <BandwidthSaverStreamMbps>2.5</BandwidthSaverStreamMbps>
  <BandwidthSaverDownloadMbps>3</BandwidthSaverDownloadMbps>
</PluginConfiguration>
```

- Missing elements fall back to the defaults, unknown elements are ignored.
- If the download or bandwidth saver values are missing, they follow the upload capacity as listed above. Saving on the
  configuration page writes the values shown in the form, so they are fixed from then on.
- A file that is not valid XML, or has a value of the wrong type, cannot be loaded at all. Keep a copy before you edit it.
- Restart Jellyfin after editing the file by hand, then check the configuration page.
- `BandwidthSaver` in a normal save (configuration page or `POST /Plugins/{id}/Configuration`) is **ignored**. Use the switch
  or the [bandwidth saver endpoint](api.md#bandwidth-saver).
- The measurement URL is stored as plain text, including any token in it.
