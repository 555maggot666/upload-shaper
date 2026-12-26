# How it works

Upload Shaper gives every **new** remote stream a stream limit and lets remote direct downloads share one bandwidth budget.
It never refuses a stream and never changes a running one on its own. All rates are in Mbps (1 Mbps = 1,000,000 bit/s).

See also: [Configuration](configuration.md), [Upload measurement](upload-measurement.md), [API](api.md).

## Verified behavior

Verified on one real server (Jellyfin 12.2): LAN downloads are not throttled; two remote downloads share the budget equally;
switching the bandwidth saver on or off acts on running downloads at once and on new streams; "Stop active streams"; a paused
stream releases its bandwidth after the timeout and reserves it again on resume. Not yet observed on a real server, only
covered by automated tests: taking over streams that were already running; users with unlimited downloads; the effect of the
[client maximum](#how-a-stream-limit-is-chosen) on the limit and the reservation.

[Restart](#restart-streams) and [stop](#stop-active-streams) as tested with Jellyfin 12.2:

- Jellyfin Web (Chrome, Firefox), Android TV 0.20.3, Jellyfin Media Player 1.12.0: restart and stop work.
- Wholphin 1.1.2: stop works, restart is ignored and reported.
- Jellyfin for Android, native player: restart through its [second session](#apps-with-a-second-session), stop not supported by
  the app.
- Apple devices and Safari: not tested.

With Jellyfin Web, the position after a restart, a hand-picked audio track and the bandwidth saver are verified too. Other apps
and versions are **not verified**; what is said about the behaviour of apps beyond this list comes from reading their source code.

## How a stream limit is chosen

The plugin hooks into Jellyfin's `PlaybackInfo` request (`POST Items/{itemId}/PlaybackInfo`) of a remote client and sets
`maxStreamingBitrate` to the lower of the client maximum and the stream limit. The **client maximum** is what the app asks
for: the query argument, else the value in the body, else `DeviceProfile.MaxStreamingBitrate` of the body. A value of 0 or
less counts as none. Jellyfin's [own limits](#jellyfin-limits) still apply.

The calculation uses these values:

- **Upload capacity** and **safety reserve**: two [settings](configuration.md#settings).
- **Reserved**: the sum of the bandwidth reserved for all streams, including those in their grace period. A transcoded stream
  reserves min(limit, demand), see below: a 3 Mbps film with a 10 Mbps limit reserves 3 Mbps. An unknown demand reserves the
  whole limit. [Direct play](#direct-play) reserves the source. An inactive [paused stream](#paused-streams) reserves nothing.
  An [already running stream](#already-running-streams) without a known limit reserves what it sends.
- **Measured**: the average upload reported by the [measurement source](upload-measurement.md).
- **Contained**: the part of the measured average that comes from streams. Each stream that has started playing counts with its
  reserved bandwidth for the share of the measured time span in which it played, also if it has ended or been replaced since.
  A changed reservation counts with its old value up to the change. An inactive stream counts up to the start of its pause,
  and again from the moment it resumes.
- **Download rate**: the limited download traffic within the measured time span.
- **Unlimited rate**: the current speed (average of the last 5 seconds) of all unlimited remote downloads, at most the capacity.
- **Unlimited average**: the traffic of the unlimited remote downloads within the measured time span.
- **Download minimum**: the configured minimum while at least one limited remote download is open, else 0.

```
Remaining = Measured - Download rate - Contained
Current   = max(0, Remaining - Unlimited average) + Unlimited rate,
            at most the capacity
Other     = max(Remaining, Current)
            (without a valid measurement: Unlimited rate)
Rest      = Upload capacity - Safety reserve - Reserved - Other
Available = max(0, Rest - Download minimum)          (for new streams)
Download budget = Rest, but at least the minimum and at most the maximum
```

A download is **unlimited** if its user is on the list of [users with unlimited downloads](#users-with-unlimited-downloads), or
if downloads are not limited at all. Unlimited downloads count as other upload, with and without a measurement. Their current
speed counts before the measurement shows it; their average is taken out first, so that they are not counted twice. This part
never raises Other above the capacity. A finished unlimited download stays counted until it has left the measured time span.

For a new stream:

1. The **demand** is the client maximum if that is below the source bitrate, else the source bitrate. With an unknown source, a
   client maximum counts if it is at most the highest limit (or the bandwidth saver's limit, if that is higher). A stream that
   keeps its limit also counts one up to that limit.
2. The **step** is the smallest configured limit that is at least the demand. If there is none, or the demand is unknown, it is
   the highest limit.
3. The stream gets the **largest limit up to the step** for which min(limit, demand) fits into Available.
4. If none fits, it gets the **lowest** limit anyway. Reserved plus Other can then exceed capacity minus reserve.

```
Demand   = client maximum if below the source bitrate, else source bitrate
Step     = smallest limit >= Demand, else the highest limit
Limit    = largest limit <= Step with min(limit, Demand) <= Available, else the lowest
Reserved = min(Limit, Demand)                              (transcoded)
         = min(limit without client maximum, source)       (direct play)
```

### Direct play

A stream that is played directly (Direct Play or Direct Stream) sends its source, whatever the app asked for. It reserves
min(L, source bitrate), where L is the limit it would have had without the client maximum, calculated once with the limit,
from the free upload and the settings at that time. L is higher than the stream limit only if the client maximum lowered the
limit, so the reservation can then **exceed the shown limit**:
an 8.24 Mbps source with a client maximum of 4 has the limit 4 and reserves 4 while it is transcoded, but 8.24 while it is
played directly.

The play method comes from the app's reports. Until one arrives, and for an app that reports none, the stream is reserved as
transcoded. A change between direct play and transcoding changes the reservation with the report.

While the [bandwidth saver](#bandwidth-saver) is on, these steps are replaced by one fixed limit.

The configuration page and the [status API](api.md#status) name the reason for each stream:

| Reason (API) | Meaning |
|---|---|
| `FitsSource` | The limit covers the source bitrate. |
| `FitsClientLimit` | The limit covers the client maximum, which is below the source. |
| `LimitedByAvailable` | The limit is below the step because the step did not fit. |
| `CappedAtHighest` | The demand is above the highest configured limit. |
| `MinimumApplied` | Nothing fitted, the lowest limit was applied. |
| `BitrateUnknown` | The source bitrate is unknown and no client maximum counts; the highest limit that fits was applied. |
| `BandwidthSaver` | The bandwidth saver was on; its fixed limit was applied. |
| `AlreadyRunning` | The stream was [already running](#already-running-streams). The plugin did not set a limit. |

The reason is decided with the limit. When a limit is reused and the client maximum has changed, the reason follows it, except
for `MinimumApplied` and `BandwidthSaver`.

Two rules apply throughout:

- **Remote only.** Jellyfin's network configuration (local networks) decides whether a client is remote. LAN clients get no
  limit and are not counted, neither for streams nor for downloads. A playing session whose address cannot be read or checked
  counts as local and logs a warning.
- **Fail-open.** If the plugin is disabled, the configuration is invalid or an error occurs, requests pass unchanged and
  downloads are not throttled. The configuration page shows configuration errors and runtime errors.

The allocation only reads memory. It never waits for the measurement source.

## Examples

All examples use the defaults: capacity 30, safety reserve 3, stream limits 10, 6 and 4 (all in Mbps).

Streams start one after another, all within the averaging window, none ends, and the measurement reads 0:

| Source | Free before | Limit | Reason, reserved |
|---|---|---|---|
| 12 | 27 | 10 | `CappedAtHighest`, 10 |
| 8 | 17 | 10 | `FitsSource`, 8 |
| 5 | 9 | 6 | `FitsSource`, 5 |
| 12 | 4 | 4 | `LimitedByAvailable`, 4 |
| 3 | 0 | 4 | `MinimumApplied`, 3 |

No stream is running, but something else uploads 19.7 Mbps, so 7.3 Mbps are free. Each row on its own:

| Source | Limit | Reason |
|---|---|---|
| 3 | 4 | `FitsSource` |
| 5 | 6 | `FitsSource` |
| 7 | 10 | `FitsSource` (only 7 Mbps are needed) |
| 12 | 6 | `LimitedByAvailable` |
| unknown | 6 | `BitrateUnknown` |

A listed user downloads at 20 Mbps and nothing else runs (no measurement): 7 Mbps are free, so a 12 Mbps source gets 6
(`LimitedByAvailable`).

With a client maximum. Each row on its own, with the free upload shown:

| Source | Client maximum | Free before | Limit | Reserved | Sent to Jellyfin | Reason |
|---|---|---|---|---|---|---|
| 8.24 | 4 | 27 | 4 | 4 | 4 | `FitsClientLimit` |
| 8.24 | 5 | 27 | 6 | 5 | 5 | `FitsClientLimit` |
| 8.24 | 9 | 27 | 10 | 8.24 | 9 | `FitsSource` |
| 8.24 | none | 27 | 10 | 8.24 | 10 | `FitsSource` |
| 12 | 8 | 27 | 10 | 8 | 8 | `FitsClientLimit` |
| 12 | 11 | 27 | 10 | 10 | 10 | `CappedAtHighest` |
| unknown | 5 | 27 | 6 | 5 | 5 | `FitsClientLimit` |
| 12 | 8 | 4 | 4 | 4 | 4 | `LimitedByAvailable` |
| 8.24 | 2 | 0 | 4 | 2 | 2 | `MinimumApplied` |

Two apps that each ask for at most 4 Mbps of an 8.24 Mbps source leave 27 - 4 - 4 = 19 Mbps free, and a third stream with a
12 Mbps source gets 10.

A 10 Mbps episode ends and the same session starts the next one: the measured average still contains the old one, but it is
subtracted as part of Contained, so the new episode can get 10 Mbps again.

Download budget with no other upload and the defaults (minimum 4, maximum 20):

| Situation | Download budget |
|---|---|
| No stream | 20 (the maximum) |
| Two streams reserving 10 Mbps each | 7 (30 - 3 - 20) |
| One of them ends, after the grace period | rises to 17 |
| Streams reserving 26 Mbps | 4 (the minimum) |
| No stream, a listed user downloads at 12 Mbps | 15 (30 - 3 - 12) for the other users |

## Stream lifecycle

![Stream cards with two active, one paused and one inactive stream, and two downloads](images/stream-states.png)

- **Identity = session + item.** A session is a user on a device. If the same session requests the same item again (seeking,
  switching the audio or subtitle track, restarting playback), the existing limit is **reused**, also during the grace period.
  An inactive [paused stream](#paused-streams) and a stream with an unknown limit get a new limit instead, and so does a stream
  that is being [restarted](#restart-streams) or whose app [raises its maximum](#changed-client-maximum) to a higher step.
- **Another item.** If the session requests a different item, the old reservation is freed at once and a new limit is
  calculated.
- **Waiting for playback.** A new or reused limit waits 120 s (or the grace period, if longer) for playback to start, then it
  expires.
- **Grace period** (default 30 s). After playback is stopped, the reservation stays for this long. If the client only
  disappears (the session ends, or plays nothing or another item without a stop report), it stays for at least 30 s, even with
  a shorter grace period. A real stop report during that wait replaces it: the grace period then counts from the stop. A stop
  report for another item, or for an earlier playback of the same item, is ignored.
- **Gap after a restart.** Jellyfin clears a session on every stop report, also on a late one of a playback that was already
  replaced, and shows nothing until the app reports again. The plugin remembers from the playback events what each session plays:
  such a late stop neither releases the reservation nor hides the stream from the status, stop and restart. Without a new
  report this lasts until 30 s after the start of the playback; then the session counts as playing nothing until it reports
  again. A late stop is recognized by its play session ID; if an ID is missing, a stop within 5 s after a confirmed restart of
  the same item counts as late. Any other stop of the current playback ends it at once.
- **Reconciliation every 15 s.** A background service compares the reservations with what each session is playing. Playing or
  paused reservations whose session plays nothing or another item start the grace period. A playback event during the grace
  period makes the reservation active again (an inactive one only if it plays). After a stop report, the reconciliation only
  does so if the client has reported again since.

### Changed client maximum

When a limit is reused, the reservation follows the client maximum of the new request. An equal or lower maximum keeps the
limit.

If the new request needs a **higher step** than the last one did (a higher maximum or none), it is a **new allocation**. Both
steps are taken from the current settings and the same source, so free upload or changed settings alone never cause this. The
stream's old reservation does not count against it, but the new limit **can be lower than before** if less is free now. This
also applies after the maximum was lowered: a stream with the limit 10 whose app goes down to 4 keeps the limit 10 and
reserves 4; going back up is a new allocation, as the freed bandwidth may have been given away.

An app whose automatic quality sends a measured, varying maximum can therefore get a new allocation on a seek.

## Already running streams

A remote session can play without a reservation: after a server restart, after a reservation was removed although the client
plays on, when the plugin is enabled during playback, or with a client that never requests `PlaybackInfo`. Such a stream is
taken over with its next start or progress report, at the latest by the next reconciliation.

- **Limit:** the previous one if the plugin still knows it (remembered for 1 hour, in memory only), else unknown. The plugin
  cannot set a limit on a running stream; it gets one with the next request, for example after a [restart](#restart-streams).
- **Reserved:** with a known limit, the reported transcode bitrate up to that limit, else as
  [for a new stream](#how-a-stream-limit-is-chosen), with the last client maximum. With an unknown limit, the transcode
  bitrate, else the source bitrate, else the highest limit; it then follows the transcode bitrate.
- It is not counted a second time as other upload. A paused one follows the [paused stream](#paused-streams) rules.
- A new `PlaybackInfo` request reuses a known limit, unless it [raises the client maximum](#changed-client-maximum) to a
  higher step. With an unknown limit it calculates a new one.
- **Never taken over:** LAN clients, anything while the plugin is not active, and a stream that was just stopped. After a stop
  report, the same item is only taken over once the client still reports it 30 s or more later, or at once if the report names
  a new playback session. After a [stop from the page](#stop-active-streams) the session is not taken over, with any item,
  until the client reports 30 s or more after the request. A new `PlaybackInfo` request lifts these blocks. The limits the
  session had before that stop are not used again.
- Each stream that is taken over logs one line.

## Paused streams

A remote stream that stays paused without interruption for 10 minutes becomes **inactive**: it no longer reserves bandwidth, so
new streams and the direct downloads can use it. The session is **not** stopped. The setting **Release paused streams after
(minutes)** changes the time; 0 = never.

- **Resuming** restores the old limit (if any) and the reserved bandwidth at once, also when that exceeds the upload capacity.
  Other streams keep their limits, downloads give way.
- Playing again before the time is up changes nothing, and the next pause starts from zero.
- Seeking or changing the audio or subtitle track keeps the limit while the stream is not inactive yet (unless the
  [client maximum](#changed-client-maximum) now needs a higher step). For an inactive stream, a new request calculates a new
  limit.
- If a stream is already paused at its first playback report, the pause time reported by Jellyfin counts, at most back to when
  its limit was granted. For a stream that is [taken over](#already-running-streams) while paused, Jellyfin's pause time counts
  in full, so it can be inactive at once; only time before the last stop of the session is left out.
- If the client of an inactive stream stops or disappears, the grace period runs as usual and the stream reserves nothing
  during it. Playing again within that time counts it again.
- A changed setting also applies to running pauses. Streams that are already inactive stay so until they resume.
- Each stream logs one line when it becomes inactive and one when it resumes.

## Direct downloads

![Three limited downloads and one unlimited download next to two streams](images/downloads.png)

Remote clients that download a file share one bandwidth budget. It is on by default and can be switched off. Downloads from the
local network are always unlimited: they are neither throttled nor counted.

- **Sharing:** the budget is split evenly between users, and the share of a user evenly between their downloads. What one
  download does not use goes to the others at once. Requests without a user (API key) share one group.
- **Live:** the budget follows the streams while a download runs. A lower budget applies at once; a higher one is phased in, at
  a rate that takes 10 seconds from the minimum to the maximum. After a change of the settings (including the bandwidth saver)
  the budget starts directly at its new value. Switching the limit on or off also applies to running downloads.
- **Unchanged files:** only the speed is limited. Status codes, headers, range requests and resuming work as before.
- **Fail-open:** if the budget cannot be calculated, downloads continue unlimited.

Things to know:

- Only Jellyfin's download endpoint (`GET /Items/{id}/Download`) is limited. Everything else is **not** throttled, for example
  `/Videos/{id}/stream?static=true` and apps that fetch media that way.
- The budget shown for a download is its equal share. What other downloads leave free comes on top, so a download can be faster
  than its budget.
- A client that fetches one file over several parallel range requests (download managers) appears as several downloads. The
  progress of each is its position in the file: the start of its range plus the bytes sent.
- Behind a reverse proxy, add it under Dashboard → Networking → **Known proxies**. Without it Jellyfin sees the address of the
  proxy, so every client counts as local and neither streams nor downloads are limited.
- An open limited download counts for the minimum also while it is paused.
- A reverse proxy that buffers responses takes data faster than the client receives it. Until its buffer is full, the speed of
  an unlimited download is too high and the progress runs ahead. Without a measurement, the other upload is then too high as
  well (at most the capacity). After Jellyfin has handed over the whole file, the remaining upload of the proxy is only seen by
  a measurement.
- With a measurement, an unlimited download stays in the other upload for up to one averaging window after it ends.
- The budget counts file data. Protocol overhead comes on top and shows up as other upload; the safety reserve covers it.

## Users with unlimited downloads

This setting lists users whose downloads are **never** throttled, also from remote. They are outside the shared budget and get
no share of it. Their traffic counts as other upload, so new streams and the other downloads get less.

- Choose the users on the configuration page. The default is nobody.
- The user IDs are stored, so renaming a user keeps the entry. IDs of deleted users are ignored and removed on the next save on
  the configuration page. If the page cannot load the user list, saving keeps the stored IDs.
- A change applies to running downloads in both directions, without reconnecting.
- Requests without a user (API key) cannot be exempted.

## Bandwidth saver

![Configuration page with the bandwidth saver switched on](images/bandwidth-saver.png)

The switch at the top of the configuration page. While it is on:

- Every **new** remote stream gets a fixed limit of **2.5 Mbps**, however much upload is free. A source or client maximum
  below that reserves only that (direct play: the source, at most the limit). An unknown demand reserves the whole limit.
- All limited remote downloads together get **3 Mbps**, split as usual (two users get 1.5 each). This applies to running
  downloads at once, and also when "Limit direct downloads" is off.
- LAN clients and users with unlimited downloads stay unlimited, and no stream is refused.

It works at once, without "Save", survives a restart and changes no other setting. A normal save keeps the switch as it is, so
a page that was loaded earlier cannot turn it back. Switching it off restores the normal calculation at once.

Running streams keep their limit until they are started again, and the page says how many there are. It also says how many
[already running streams](#already-running-streams) without a limit are not limited by the plugin. Seeking or changing the
audio or subtitle track keeps the limit too, and so does starting the same item again on the device within the grace period,
which the plugin cannot tell apart from a seek. An app that [raises its maximum](#changed-client-maximum) to a higher step gets
a new allocation and with it the saver limit. [Restart](#restart-streams) applies the new limit at once. The same holds the
other way round after switching the saver off.

Both values can be changed under **Bandwidth saver settings**. They must not exceed the upload capacity. The saver has no
effect while the plugin is disabled or its configuration is invalid. Each change is logged with the name of the administrator.

## Restart streams

A restart gives a running stream a newly calculated limit, for example after switching the [bandwidth saver](#bandwidth-saver).
The plugin tells the app to play the same item again from the current position, with the same media source and audio and
subtitle track. The app then sends a new `PlaybackInfo` request, and that one is calculated like a new stream instead of reusing
the old limit. Playback is interrupted for a few seconds.

**Restart active streams** at the top of the configuration page restarts all remote streams that can be restarted; the dialog
lists them and, separately, those that are left out. Every stream card has a **Restart** button for that stream alone. Both ask
for confirmation.

A stream is left out, and gets no command, if the first of these applies:

| Reason (API) | Meaning |
|---|---|
| `PluginInactive` | The plugin is disabled or its configuration is invalid. |
| `NoRemoteControl` | The app cannot be controlled remotely and has no matching [second session](#apps-with-a-second-session) (or reports no device ID). |
| `NotSupportedMedia` | Not a video, or Live TV. |
| `Paused` | Paused: playing again would start playback on a device that may be unattended. |
| `ClientTooOld` | The Jellyfin app for Android TV before 0.20.2, which can close the player or crash. A version that cannot be read is allowed. |
| `PositionUnknown` | The playback position is unknown; a stream is never restarted from the beginning by accident. |
| `Busy` | A restart of this session is still waiting for the app. |

A card without a playing session (waiting for playback, grace period) has both buttons unavailable.

The position sent is the one the app reported, plus the time since then while it plays, and at most one second before the end.
An app that is still loading may report no position or one near zero. If the playback was asked to start 5 s or further in, such
reports are ignored until the app has reported a position of at least 5 s, for at most 15 s after the start; until then the
position is the start position plus the time since the app's first progress report that was not paused. Later, a position near
zero counts as a seek.

The stream cards show this same position, and the page counts on between two status requests.

### Apps with a second session

Some apps play in a session that cannot be controlled remotely and have a second one that can. Such a player is restarted
through the second session if exactly one other session matches: same user, same app name, a device ID that is the beginning of
the player's device ID with the user ID as the rest, remote control, and nothing playing. The restart is confirmed by the
player's reports. A stop is sent to both sessions, and the player decides whether it worked. A player with remote control never
uses a second session.

A restart counts as **confirmed** only if, after the command, the session requested `PlaybackInfo` for the item again and then
reported its playback. That a stream is still playing proves nothing, because an app that ignores the command looks exactly like
that. The plugin waits at most 15 s and answers earlier once everything is confirmed. It does not retry.

- **No new request:** the reservation, limit, pause state and accounting stay as they were. A later seek reuses the limit, and a
  request that only arrives after the 15 s is an ordinary one.
- **New request, but no playback reported in time:** the new limit stays reserved and
  [waits for playback](#stream-lifecycle) like any other. The stream is reported as not confirmed.
- **Old playback:** its late reports, including its stop, do not touch the new reservation.
- **Stop during a restart:** a stop wins. A second restart of the same session is refused while the first one waits. An app
  that has ended the old playback and not yet reported the new one is sent the stop as well, but is not reported as stopped.
  The command to stop can reach the app before the restarted playback exists; that playback can then still start.
- **Several streams:** streams that have not asked yet still count with their old reservation when the first one asks, so it can
  get a lower limit than it would after all of them have restarted.
- **Local playback** is never restarted. Downloads are not affected.

## Stop active streams

The button at the top of the configuration page asks for confirmation, lists the remote sessions that play something and sends
each of them Jellyfin's stop command. The page then reports how many really stopped, and names those that did not confirm.
A stop is confirmed by the app's stop report, by the session being gone, or by 12 s without playback and without a report of the
app. The answer comes as soon as every stream is confirmed, at the latest after about 5 seconds, or about 20 in the
[gap after a restart](#stream-lifecycle), where a report that arrives after the command starts the 12 s anew. A stopped stream that
is started again gets a new limit (2.5 Mbps with the bandwidth saver on by default).
Paused sessions are included, also those of inactive [paused streams](#paused-streams). The button is disabled while there is
no remote stream, or while the sessions cannot be read (the page says so).

Every stream card also has a **Stop** button for that stream alone, with the same confirmation and check.

- A client without remote control (a player with a [second session](#apps-with-a-second-session) gets the command there too), or
  one that ignores the command, keeps playing and is reported as not confirmed. The plugin
  does not retry and does not cut the connection. The stream stays reserved, or is [taken over](#already-running-streams) again
  after about 30 s. For a player with a second session the page says that the app does not support stopping remotely, but
  only after a stop was not confirmed.
- A crashed or disconnected client can still count as playing in Jellyfin for several minutes. It is reported as not confirmed.
- Only remote sessions are stopped, local playback never. Behind a reverse proxy without **Known proxies** every client counts
  as local: nothing is limited or stopped.
- Downloads are not stopped, and nothing prevents a client from starting again.

## Jellyfin limits

The plugin **does not change any Jellyfin settings**. Jellyfin also applies its own bitrate limit to clients that are not on the
local network:

- the server-wide limit: Dashboard → Playback → Streaming → "Internet streaming bitrate limit (Mbps)"
- the limit of the individual user: if it is above 0, it **replaces** the server-wide limit for that user

Jellyfin then uses the lower of this effective limit and the bitrate requested by the client. With a server-wide limit of
4.5 Mbps and no user limit, no stream exceeds 4.5 Mbps, whatever the stream limit is. The configuration page warns if a user
limit, or the server-wide limit while at least one user has no limit of their own, is below the highest stream limit. A value of
0 raises no warning; for a user it means that the server-wide limit applies.

## Known limitations

- The measurement is assumed to report roughly the average of the last 10 seconds. A stream that sends less than it reserved
  makes other upload look smaller while it runs and for up to one averaging window after it ends.
- The limit of a running stream cannot be changed in place. It can only be [restarted](#restart-streams), which interrupts the
  playback, or [stopped](#stop-active-streams).
- Restart and stop work only with some apps, see [verified behavior](#verified-behavior).
- An app that sends no start position with its `PlaybackInfo` request and reports zero while it loads is taken at its word: a
  restart right after a normal start further in can then begin at the start.
- A seek to the beginning within the first 15 s, before the app has reported a position of at least 5 s, is ignored by a restart.
- A paused app that sends no reports in the [gap after a restart](#stream-lifecycle) looks silent and is reported as stopped
  after 12 s.
- A stop sent while a restart is switching over may reach the app before the new player exists, so the new playback can still
  start.
- After a restart the Jellyfin app for Android TV may fall back to the default audio and subtitle track: it only takes over the
  item and the position.
- The position after a restart can be off by a few seconds.
- Apps that ignore the play command (`PlayNow`) keep playing, although they report that they can be controlled remotely. They
  are reported as not confirmed.
- A play queue of films may be lost by a restart.
- Restarting a stream of a SyncPlay group is untested.
- A seek or track change by the viewer while a restart is waiting cannot be told apart from the restart.
- An app that sends no play session IDs is only confirmed by its report that playback started.
- A reverse proxy that cuts requests after less than about 20 s also cuts the answer to a restart; the page then reports no
  answer.
- Clients with their own, lower limit stay below it.
- Direct Play is not throttled: the limit only takes effect through `maxStreamingBitrate` if Jellyfin transcodes because of
  it. The stream is still reserved with its [source](#direct-play), which can be more than the shown limit.
- An app that reports no play method counts as transcoding, so its direct play is reserved with the client maximum.
- A transcode that only copies the video is treated as a transcode. The assumption is that Jellyfin only copies video that
  fits the requested bitrate.
- A direct play that is reported after the limit was granted raises the reservation and can push the total over the capacity;
  downloads give way.
- An app that sends a varying client maximum can get a [new allocation](#changed-client-maximum) on a seek, also a lower one.
- Reservations use the **average** bitrate of the source; peaks can be higher.
- Reservations are held in memory and are lost on a server restart. Remote streams that keep playing are
  [taken over](#already-running-streams) again, but their limit is then unknown.
- A client that sends no reports while paused is eventually ended by Jellyfin. After the grace period its reservation is
  removed; if it then resumes without a new request, it is [taken over](#already-running-streams) once it reports again. This
  has not been tested with a real client that reports nothing while paused.
- A resuming [paused stream](#paused-streams) can exceed the upload capacity, as its bandwidth may have been given away.
- Live TV is not supported: do not expect a limit. `OpenLiveStream` requests are not hooked. Such a stream is reserved once it
  plays and is [taken over](#already-running-streams).
- One limit per session: if a session requests another item while the current one still plays (for example prefetching the
  next episode), the old reservation is freed at once. If the new one does not start, it expires and the item that still plays
  is taken over again. Two parallel playbacks of one user on one device are reserved once. The effect in practice is untested.
- The device profile stored on the server is not read; only what the request contains counts as the client maximum.
- Streams that never request `PlaybackInfo` via POST get no limit. They are only reserved once they play.
- A client that reports the playback of **offline** files looks like a remote stream and is reserved too; the data of the
  server does not tell them apart.
