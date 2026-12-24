# Upload measurement

The measurement is optional. Without a measurement URL, the plugin calculates the available upload from the active streams
and downloads only. With a URL, traffic outside Jellyfin is taken into account too, see
[how a stream limit is chosen](how-it-works.md#how-a-stream-limit-is-chosen).

Enter the address as **Measurement URL** on the [configuration page](configuration.md#configuration-page).
It must use `http` or `https`. The Jellyfin server (inside its container, if it runs in one) must be able to reach it.

## JSON format

The plugin expects a JSON object like this:

```json
{ "upload_mbits": 19.7, "last_update": 1798000000 }
```

- `upload_mbits`: current total upload in Mbps (1 Mbps = 1,000,000 bit/s), from 0 to 1000000. It includes the Jellyfin
  streams and downloads.
- `last_update`: time of the measurement as a Unix timestamp in seconds. It must not be negative and at most 60 seconds in
  the future.

Both values must be JSON numbers, not strings. Other fields are ignored.

The plugin treats each value as the average upload of the 10 seconds before `last_update`, so a source should measure over
about that time.

## Behavior

- **Requests:** `GET` every 10 seconds while the plugin is enabled and its configuration is valid. The timeout is 5 seconds,
  and a response may be at most 64 KB.
- **Authentication:** credentials in the form `https://user:pass@example.org/...` are **not** sent by .NET's `HttpClient`.
  A token in the query string (`https://example.org/upload?token=...`) is sent.
- **Privacy:** the plugin does not log the URL or the response body. The URL is stored as plain text in the plugin
  configuration file.
- **Averaging:** the values within the [averaging window](configuration.md#settings) are averaged. A repeated `last_update`
  counts only once. A `last_update` older than the previous one discards the earlier values.
- **Outages:** HTTP errors, timeouts and oversized responses are tolerated as long as the last value is at most 60 seconds
  old. After that, the measurement is ignored until new values arrive.
- **Old values:** a source that keeps repeating an old `last_update` is ignored once that value is older than 60 seconds.
- **Unusable data:** broken JSON, a missing or non-numeric field, or a value or timestamp outside the ranges above makes the
  plugin ignore the measurement at once, until a usable response arrives.
- **Clocks:** keep the clocks of the source and the Jellyfin server in sync. A source that is more than 60 seconds ahead or
  behind cannot be used.

While the measurement is ignored, the plugin calculates as if none were configured. Failures appear in the Jellyfin log as
`Upload Shaper: Upload measurement failed` with a short reason.

## Measurement states

The configuration page shows the state, and the [status API](api.md#status) returns it by name.

| State | Meaning |
|---|---|
| `NotConfigured` | No URL, or the plugin is disabled or its configuration is invalid. |
| `Waiting` | No value received yet, and no request has failed. |
| `Valid` | The average is used. |
| `Stale` | The last value is older than 60 seconds. |
| `Unreachable` | The last request failed and there is no usable value. |
| `InvalidResponse` | The source returned unusable data. |

## Example script

[`examples/measure_upload.py`](examples/measure_upload.py) is a small source for Linux that needs only Python 3. Every
10 seconds it reads the transmit counter of one network interface and serves the average since the previous reading.

**It must measure the WAN interface**, the one that leads to the internet. That usually means running it on the router,
where the interface is often `ppp0` with PPPoE. On an ordinary host behind the router it also counts traffic to the LAN
and misses the upload of all other devices.

**It has no authentication.** Make it reachable from your LAN only, never from the internet. By default it listens on
`127.0.0.1`, which works only if Jellyfin runs on the same machine and not in a container with its own network. Otherwise
pass the LAN address of the measuring machine:

```
python3 measure_upload.py --interface ppp0 --bind router.example.org --port 8099
```

The measurement URL is then `http://router.example.org:8099/`. To check it:

```
curl http://router.example.org:8099/
```

The script answers `503` until the first value exists, about 10 seconds after the start. If the counter cannot be read or
goes backwards, for example after a reconnect, it reports that on stderr and keeps the old value with its old
`last_update`. The script does not start itself at boot; use the service manager of your system for that.
