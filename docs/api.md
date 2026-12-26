# API

The configuration page uses these endpoints. Responses are JSON with PascalCase names; fields whose value is null are left out.
All rates are in Mbps.

| Request | Purpose |
|---|---|
| `GET /UploadShaper/Status` | [Status](#status) |
| `GET /UploadShaper/Users` | [Users](#users) |
| `PUT /UploadShaper/BandwidthSaver` | [Bandwidth saver](#bandwidth-saver) |
| `POST /UploadShaper/StopStreams` | [Stop streams](#stop-streams) |
| `POST /UploadShaper/RestartStreams` | [Restart streams](#restart-streams) |
| `POST /UploadShaper/StopStream` | [One stream](#one-stream) |
| `POST /UploadShaper/RestartStream` | [One stream](#one-stream) |

## Authentication

All endpoints are for administrators only. Use an administrator's access token or an API key (Dashboard → API Keys; Jellyfin
treats API keys as administrators):

```bash
curl -H "Authorization: MediaBrowser Token=\"$JELLYFIN_API_KEY\"" \
  http://localhost:8096/UploadShaper/Status
```

## Status

`GET /UploadShaper/Status`

Example, with one episode stream and one download:

```json
{
  "Enabled": true,
  "Active": true,
  "ConfigErrors": [],
  "Upload": {
    "CapacityMbps": 30, "SafetyReserveMbps": 3, "StreamsMbps": 10, "OtherMbps": 2, "DownloadsMbps": 6.8,
    "UsedMbps": 18.8, "AvailableMbps": 11,
    "Measurement": { "State": "Valid", "AverageMbps": 12, "LatestMbps": 12.4, "AgeSeconds": 8, "WindowSeconds": 60 }
  },
  "HighestLimitMbps": 10,
  "Streams": [
    {
      "Key": "...", "ItemId": "...", "SeriesName": "...", "SeasonNumber": 1, "EpisodeNumber": 3,
      "ImageItemId": "...", "ImageTag": "...", "SourceMbps": 14.2, "Reason": "CappedAtHighest",
      "AvailableAtStartMbps": 27, "Playback": { "Method": "Transcode", "VideoDirect": false, "TargetMbps": 9.5 },
      "UserName": "...", "DeviceName": "...", "ClientName": "...", "ItemName": "...",
      "LimitMbps": 10, "ReservedMbps": 10, "State": "Active", "SinceUtc": "...", "Playing": true,
      "PositionSeconds": 754, "RuntimeSeconds": 2710, "Paused": false
    }
  ],
  "Warnings": [ { "Kind": "Global", "LimitMbps": 4.5 } ],
  "Downloads": {
    "ActiveCount": 1, "RateMbps": 6.8, "BudgetMbps": 15, "TargetMbps": 15, "MinMbps": 4, "MaxMbps": 20,
    "Failing": false,
    "Items": [
      {
        "Key": "7", "ItemId": "...", "ImageItemId": "...", "ImageTag": "...", "ItemName": "...",
        "UserId": "...", "UserName": "...", "DeviceName": "...", "ClientName": "...",
        "RateMbps": 6.8, "BudgetMbps": 15, "Unlimited": false, "ProgressPercent": 42.5, "SinceUtc": "..."
      }
    ],
    "Users": [
      { "UserId": "...", "UserName": "...", "ActiveCount": 1, "RateMbps": 6.8, "BudgetMbps": 15, "Unlimited": false }
    ]
  },
  "BandwidthSaver": { "Enabled": false, "StreamLimitMbps": 2.5, "DownloadPoolMbps": 3 },
  "RemoteStreams": [
    {
      "UserName": "...", "DeviceName": "...", "SeriesName": "...", "SeasonNumber": 1, "EpisodeNumber": 3,
      "ItemName": "...", "Key": "...", "ItemId": "..."
    }
  ],
  "ReleasePausedAfterMinutes": 10
}
```

### Top level

- `Enabled`: the "Enable plugin" switch (`false` while no configuration has been applied).
- `Active`: whether the plugin actually limits: initialized, enabled and configuration valid.
- `RuntimeError`: the last runtime error; left out if there is none.
- `ConfigErrors`: list of configuration errors, empty if valid.
- `Upload`: use of the upload; left out while no valid configuration has been applied, or if it cannot be calculated.
- `HighestLimitMbps`: the highest configured stream limit, 0 = unknown.
- `Streams`: the reservations, see below.
- `Warnings`: Jellyfin limits below the highest stream limit. `Kind` is `Global` or `User`, `Name` is the user name (left out
  for `Global`), `LimitMbps` is that limit. A user limit above 0 replaces the global one, so `Global` is left out if every
  user has their own limit.
- `Downloads`: remote direct downloads; left out while the plugin is not active.
- `BandwidthSaver`: `Enabled` is the switch, `StreamLimitMbps` and `DownloadPoolMbps` are the values in effect while it is on
  (0 = not a number in the configuration). Left out while no configuration has been applied.
- `RemoteStreams`: the remote sessions that play something, that is what [Stop streams](#stop-streams) would stop, apart
  from sessions that are just switching over to a restarted playback. It comes
  from Jellyfin's sessions and their playback events, not from `Streams`. It does not mirror the sessions exactly: a session
  that Jellyfin shows as playing nothing in the [gap after a restart](how-it-works.md#stream-lifecycle) is still listed. Left out if the sessions cannot be read. Each entry has `UserName`,
  `DeviceName`, `SeriesName`, `SeasonNumber`, `EpisodeNumber`, `ItemName`, `Key` (as for [streams](#streams), left out if the
  session has no device ID), `ItemId` and `RestartBlocked` (a [reason](how-it-works.md#restart-streams), left out if the stream
  can be restarted).
- `ReleasePausedAfterMinutes`: the value in effect (an invalid configuration does not change it), 0 = never, also while no valid
  configuration has been applied.

### Upload

- `CapacityMbps`, `SafetyReserveMbps`: the settings.
- `StreamsMbps`: reserved by streams.
- `OtherMbps`: upload that neither a stream nor a limited download accounts for, including unlimited downloads.
- `DownloadsMbps`: rate of the limited downloads, at most their budget unless `Downloads.Failing`.
- `UsedMbps`: `StreamsMbps` + `OtherMbps` + `DownloadsMbps`.
- `AvailableMbps`: what the next allocation uses. With open limited downloads it is lower than what the bar on the page shows
  as free, because the download minimum is kept free.
- `Measurement`: `State` is one of the [measurement states](upload-measurement.md#measurement-states), `AverageMbps` is set only
  if it is `Valid`, `LatestMbps` is the last received value, `AgeSeconds` its age, `WindowSeconds` the averaging window.

### Streams

- `Key`: unique per stream, `"{UserId}|{DeviceId}"`.
- `ItemId`: item ID without dashes.
- `ItemName`: the title; for episodes the episode title, with `SeriesName`, `SeasonNumber` and `EpisodeNumber`.
- `ImageItemId`, `ImageTag`: cover image (for episodes the series poster); both left out if there is none.
- `UserName`, `DeviceName`, `ClientName`: who plays.
- `SourceMbps`: bitrate of the source, left out if unknown.
- `ClientMaxMbps`: the maximum the app asked for in its latest request. Left out unless it is below the source bitrate (with
  an unknown source: at most the highest or bandwidth saver limit, or the limit the stream keeps), see
  [client maximum](how-it-works.md#how-a-stream-limit-is-chosen).
- `LimitMbps`: the stream limit; left out for an
  [already running stream](how-it-works.md#already-running-streams) whose limit is unknown.
- `ReservedMbps`: reserved bandwidth. It can exceed `LimitMbps` for [direct play](how-it-works.md#direct-play).
- `Reason`: why the limit was chosen, for example `FitsSource` or `FitsClientLimit` (the limit covers the app's maximum), see
  [How a stream limit is chosen](how-it-works.md#how-a-stream-limit-is-chosen).
- `AvailableAtStartMbps`: free upload when the limit was granted, 0 for `AlreadyRunning`.
- `State`: `Pending` (waiting for playback to start), `Active` (playing or briefly paused), `Releasing` (grace period) or
  `Inactive` ([paused too long](how-it-works.md#paused-streams), also during a grace period; `ReservedMbps` is 0).
- `SinceUtc`: when the limit was granted; for `AlreadyRunning`, when the plugin noticed the stream.
- `ReleasingInSeconds`: only for `Releasing`, the seconds until the release.
- `PausedForSeconds`: only for a paused `Active` or `Inactive` stream, the length of the current pause.
- `Playback`: left out unless a matching session with a known play method is running. `Method` is `DirectPlay`, `DirectStream`
  or `Transcode`; `VideoDirect` (video not re-encoded) and `TargetMbps` (target bitrate) are set for transcodes only.
- `PositionSeconds`, `RuntimeSeconds`: playback position and runtime of the item in whole seconds, each left out if unknown or
  if the session plays another item. The position is estimated up to the moment of the answer.
- `Paused`: whether the player is paused; left out unless a matching session is playing the item. `PausedForSeconds` is about the
  reservation's pause.
- `Playing`: a remote session with this `Key` is playing the item, so it can be stopped. `false` also while the sessions cannot
  be read. Like `RemoteStreams`, it stays `true` in the [gap after a restart](how-it-works.md#stream-lifecycle), although
  Jellyfin's session shows nothing.
- `RestartBlocked`: a [reason](how-it-works.md#restart-streams) why the stream cannot be restarted. Left out if it can be, and
  while `Playing` is `false`.

### Downloads

- `ActiveCount`: all open remote downloads, limited or not.
- `RateMbps`: average of the last 5 seconds of the limited downloads.
- `BudgetMbps`: what the limited downloads may use together now. It rises gradually towards `TargetMbps`.
- `TargetMbps`: where the budget is heading.
- `MinMbps`, `MaxMbps`: the bounds. These two, `BudgetMbps` and `TargetMbps` are left out while downloads are not limited.
- `Failing`: the budget cannot be calculated, or an open download could not be limited.
- `Items`: one entry per download, oldest first:
  - `Key` (unique per download), `ItemId` (all zeros = unknown).
  - `ItemName`, `SeriesName`, `SeasonNumber`, `EpisodeNumber`, `ImageItemId`, `ImageTag` as for streams.
  - `UserId` (all zeros = request without a user, such as an API key), `UserName` (empty without a known user), `DeviceName`,
    `ClientName`.
  - `RateMbps`: current speed. `BudgetMbps`: equal share of the budget, left out if `Unlimited`, or if the download is not
    limited after a failure or the budget cannot be calculated.
  - `Unlimited`, `ProgressPercent` (0 to 100, left out if unknown), `SinceUtc`.
- `Users`: sums per user: `UserId`, `UserName`, `ActiveCount`, `RateMbps`, `BudgetMbps` (left out if one of the downloads has
  none) and `Unlimited` (`true` if all are).

## Users

`GET /UploadShaper/Users` returns all Jellyfin users, also hidden and disabled ones, sorted by name. The configuration page
uses it for the list of [users with unlimited downloads](how-it-works.md#users-with-unlimited-downloads). `Id` has no dashes.

```json
[ { "Name": "anna", "Id": "..." } ]
```

## Bandwidth saver

`PUT /UploadShaper/BandwidthSaver?enabled=true|false` switches the [bandwidth saver](how-it-works.md#bandwidth-saver). It is
stored and applied at once; the other settings stay as they are.

```bash
curl -X PUT -H "Authorization: MediaBrowser Token=\"$JELLYFIN_API_KEY\"" \
  "http://localhost:8096/UploadShaper/BandwidthSaver?enabled=true"
```

It returns the same object as `BandwidthSaver` in the [status](#status):

```json
{ "Enabled": true, "StreamLimitMbps": 2.5, "DownloadPoolMbps": 3 }
```

- **400**: `enabled` is missing or not `true` or `false`.
- **503**: the plugin is not loaded yet.
- If the configuration cannot be stored, the request fails and nothing changes.

## Stop streams

`POST /UploadShaper/StopStreams` (no body) [stops the remote streams](how-it-works.md#stop-active-streams). It answers after at
most about 5 seconds, or about 12 to 20 while a session is in the [gap after a restart](how-it-works.md#stream-lifecycle).

```json
{ "Total": 3, "Stopped": 2, "NotConfirmed": [ { "UserName": "...", "DeviceName": "...", "ItemName": "..." } ] }
```

- `Total`: remote streams that were told to stop.
- `Stopped`: how many of them really stopped.
- `NotConfirmed`: the others, with the fields of `RemoteStreams` in the [status](#status) without `RestartBlocked`. A session
  with a pending [restart](#restart-streams) that stops playing is never counted as stopped and carries
  `"Reason": "Restarting"`: the new playback can still start. One that plays nothing because its app is switching over is
  sent the command too. Any other entry whose playing session has no media control but a
  [second session](how-it-works.md#apps-with-a-second-session), which got the command too, carries
  `"Reason": "NoRemoteControl"`: the app does not support stopping remotely.

## Restart streams

`POST /UploadShaper/RestartStreams` (no body) [restarts all remote streams](how-it-works.md#restart-streams) that can be
restarted. It waits up to 15 seconds for the apps.

```json
{
  "Total": 2, "Restarted": 1,
  "NotConfirmed": [ { "UserName": "...", "DeviceName": "...", "ItemName": "...", "Key": "...", "ItemId": "...", "Reason": "KeepsPlaying" } ],
  "Skipped": [ { "UserName": "...", "DeviceName": "...", "ItemName": "...", "Key": "...", "ItemId": "...", "Reason": "Paused" } ]
}
```

- `Total`: remote streams that were told to restart. `Skipped` is not part of it. A stream that ended or changed its item
  before the command could be sent is in neither.
- `Restarted`: how many of them confirmed it.
- `NotConfirmed`: the others, each with a `Reason`:

  | `Reason` | Meaning |
  |---|---|
  | `KeepsPlaying` | The app asked for no new limit and the session still shows the item. Its limit is unchanged. |
  | `NotReported` | A new limit was granted, but the playback was not reported in time. |
  | `Stopped` | The stream was told to stop while the restart was waiting. |
  | `SendFailed` | The command could not be sent (see the server log) and the app asked for no new limit. |
  | `Unknown` | The app asked for no new limit, and the session no longer shows the item or cannot be read. |

- `Skipped`: remote streams that got no command; `Reason` is one of the [restart reasons](how-it-works.md#restart-streams).
  While the plugin is not active, all of them are skipped with `PluginInactive`.

## One stream

`POST /UploadShaper/StopStream` and `POST /UploadShaper/RestartStream` act on a single stream. The body names it with `Key` and
`ItemId`, as in the [status](#status):

```bash
curl -X POST -H "Authorization: MediaBrowser Token=\"$JELLYFIN_API_KEY\"" \
  -H "Content-Type: application/json" \
  -d '{ "Key": "<Key>", "ItemId": "<ItemId>" }' \
  http://localhost:8096/UploadShaper/RestartStream
```

The answer has the same form as that of [Stop streams](#stop-streams) or [Restart streams](#restart-streams), limited to that
stream.

- **400**: the body is missing, or `Key` or `ItemId` cannot be read.
- **404**: no remote session with that key is playing that item (for `StopStream`, nor switching over to it in a waiting
  restart). No command is sent.
- **409** (restart only): the stream cannot be restarted. No command is sent; the body names the reason:
  `{ "Reason": "Paused" }`.
