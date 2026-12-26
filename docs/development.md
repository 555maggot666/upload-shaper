# Development

## Build and test

You need the .NET 10 SDK and Python 3. From the repository root:

```
dotnet build -c Release -warnaserror
dotnet test -c Release --no-build
python3 scripts/test_update_manifest.py
```

The Release build writes `artifacts/upload-shaper_<version>/` (DLL and `meta.json`) and the same content as
`artifacts/upload-shaper_<version>.zip`. Plugin name, version and target ABI come from `build.yaml`.

Layout of the repository:

- `src/Jellyfin.Plugin.UploadShaper/`: the plugin. `Core/` holds the calculations without Jellyfin dependencies, next to it
  are the API, the configuration page, filters, middleware and services.
- `tests/`: unit and integration tests (xUnit).
- `tools/`: the UI harness and the screenshot tool.
- `scripts/`: manifest update and link check.
- `docs/`: documentation and images.

## UI harness

The harness shows the real configuration page with mock data in a browser, without a Jellyfin server:

```
python3 -m http.server 8123 --bind 127.0.0.1
```

Then open `http://127.0.0.1:8123/tools/ui-harness/harness.html?scenario=several`. All scenarios and options are listed in
the [UI harness README](../tools/ui-harness/README.md).

## Screenshots

The images in `docs/images/` are generated from the harness (Node.js 22.2 or newer):

```
npm ci --prefix tools/screenshots
node tools/screenshots/node_modules/playwright-core/cli.js install chromium
npm run images --prefix tools/screenshots
```

`npm run check --prefix tools/screenshots` drives the harness at 390x844 and 1440x900 and checks the restart and stop buttons,
their dialogs, the playback position on the stream cards and the layout.

Regenerate the images after every UI change. Details and options are in the
[screenshot tool README](../tools/screenshots/README.md).

## Links

CI checks the relative links, images and anchors in all Markdown files. External URLs are not checked.

```
python3 scripts/check-links.py
python3 scripts/test_check_links.py
```

## Release

1. Set the new `version` (four parts, for example `1.2.0.0`) and the `changelog` in `build.yaml`, and add the version to
   [CHANGELOG.md](../CHANGELOG.md).
2. Merge this into `main`.
3. Tag that commit `vX.Y.Z` (the first three parts of the version; the fourth must be 0) and push the tag.

The release workflow (`.github/workflows/release.yml`, github.com only) builds and tests the tag, publishes a release with
the ZIP and adds the version to `manifest.json` on `main`, which is the plugin catalog. If a run fails, use
**Re-run failed jobs**. A published ZIP is never replaced.
