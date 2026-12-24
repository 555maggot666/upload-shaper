# Manual installation

For Jellyfin 12.2 or newer. The usual way is the plugin catalog, see [Install](../README.md#install). Use this page if you
want to copy the files yourself.

**Paths and commands are taken from the packaging files and are not verified.** Adjust container names and paths to
your setup. For other packages or Windows, look up the data directory of your server on the Jellyfin Dashboard; plugins go
into the `plugins` folder below it.

## Get the ZIP

Download `upload-shaper_1.0.0.zip` from the [releases page](https://github.com/555maggot666/upload-shaper/releases), or
[build it yourself](development.md#build-and-test) (`artifacts/upload-shaper_1.0.0.zip`).

Unpack it on the host that runs Jellyfin:

```
python3 -m zipfile -e upload-shaper_1.0.0.zip upload-shaper_1.0.0
```

(`unzip -d upload-shaper_1.0.0 upload-shaper_1.0.0.zip` does the same.) The folder now contains
`Jellyfin.Plugin.UploadShaper.dll` and `meta.json`. Then follow the section for your installation.

## Official Docker image

The data directory is `/config`. The commands assume a container named `jellyfin`:

```
docker exec jellyfin mkdir -p /config/plugins
docker cp upload-shaper_1.0.0/. jellyfin:/config/plugins/upload-shaper_1.0.0
docker restart jellyfin
```

If the container runs as another user (`--user` or `user:`), give that user the folder before the restart:

```
docker exec -u 0 jellyfin chown -R UID:GID /config/plugins/upload-shaper_1.0.0
```

Configuration file: `/config/plugins/configurations/Jellyfin.Plugin.UploadShaper.xml`

## linuxserver image

The data directory is `/config/data`, and Jellyfin runs as the user `abc` (IDs from `PUID` and `PGID`):

```
docker exec jellyfin mkdir -p /config/data/plugins
docker cp upload-shaper_1.0.0/. jellyfin:/config/data/plugins/upload-shaper_1.0.0
docker exec jellyfin chown -R abc:abc /config/data/plugins/upload-shaper_1.0.0
docker restart jellyfin
```

Configuration file: `/config/data/plugins/configurations/Jellyfin.Plugin.UploadShaper.xml`

## Linux package

For the Debian and Ubuntu packages the data directory is `/var/lib/jellyfin`, and Jellyfin runs as the user `jellyfin`:

```
sudo mkdir -p /var/lib/jellyfin/plugins
sudo cp -r upload-shaper_1.0.0 /var/lib/jellyfin/plugins/
sudo chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/upload-shaper_1.0.0
sudo systemctl restart jellyfin
```

Configuration file: `/var/lib/jellyfin/plugins/configurations/Jellyfin.Plugin.UploadShaper.xml`

## Verify

- Dashboard → Plugins lists **Upload Shaper** as "Active". For "Restart required" restart Jellyfin; for "Not Supported"
  check the Jellyfin version (the plugin is built for 12.2).
- The configuration page of the plugin opens.
- If it is missing, search the Jellyfin log for "UploadShaper" or "Upload Shaper"; load errors appear there.

Then continue with the [first setup](../README.md#first-setup). The [status API](api.md#status) shows the state without the
Dashboard. If you edit the configuration file by hand, restart Jellyfin afterwards.

## Update

Replace the old folder, so that two versions do not sit side by side:

1. Get and unpack the new ZIP.
2. Delete the old `upload-shaper_<old version>` folder in the `plugins` folder of your installation.
3. Copy the new folder as described above, with the new version in the names, and restart Jellyfin.

The configuration file is kept. Reservations are held in memory only: after the restart, remote streams that keep playing
are [taken over again](how-it-works.md#already-running-streams), but their old limit is no longer known. A restart also
interrupts running downloads, so update outside peak hours.

**Switching to the catalog:** delete the manually installed folder first. The catalog installs into its own folder
(`plugins/Upload Shaper`).

## Uninstall

1. Delete the `upload-shaper_1.0.0` folder in the `plugins` folder of your installation, for example:

   ```
   docker exec jellyfin rm -rf /config/data/plugins/upload-shaper_1.0.0
   ```

2. Restart Jellyfin.
3. Optionally delete the configuration file listed above.
