# README screenshots, catalogue image and social preview

`capture.mjs` renders all images in `docs/images/` from the [UI harness](../ui-harness/README.md) and `banner.html`:

| File | Content |
|---|---|
| `hero.png` | Overview with active streams and downloads |
| `downloads.png` | Direct downloads sharing one budget |
| `bandwidth-saver.png` | Bandwidth saver switched on |
| `stream-states.png` | Limited, paused and inactive streams |
| `settings.png` | Settings form |
| `phone.png` | Phone width (390 px): overview and the first stream with its buttons, limited by the bandwidth saver |
| `catalog.png` | Plugin catalogue image (1920x1080) |
| `social-preview.png` | Repository social preview (1280x640) |

`docs/images/logo.svg` is the source of the logo and is not generated.

Once (Node.js 22.2 or newer), from the repository root:

```
npm ci --prefix tools/screenshots
node tools/screenshots/node_modules/playwright-core/cli.js install chromium
```

Then, after every UI change:

```
npm run images --prefix tools/screenshots
```

`install` also removes browser builds that Playwright considers unused from its shared cache; set `PLAYWRIGHT_SKIP_BROWSER_GC=1`
if other tools on the machine use them.

Set `CHROMIUM_PATH` to use another Chromium executable. On Linux, `install --with-deps chromium` also installs missing system libraries.

The script starts its own server on `127.0.0.1` and uses mock data, a fixed clock (2026-01-15 20:15 UTC), the dark theme and
a scale factor of 2 (banners: fixed output sizes). The PNGs are recompressed without loss (`png.mjs`). It writes nothing if a check fails: console or page errors, broken images, horizontal overflow, a card or
heading cut off at an edge, a card without its poster, a font that did not load, an unknown scenario, the word "Harness" on screen, or a file above 700 KB.

The text is set in Noto Sans from the pinned `@fontsource/noto-sans` package (Latin, weights 400, 600 and 700), which the
script loads into the harness page and the banner; other characters fall back to system fonts. Browser and operating system
can still change single pixels, so regenerate all images on the same machine.

## Page checks

```
npm run check --prefix tools/screenshots
```

`check-page.mjs` uses the same setup and server, writes no images and checks the settings page in the harness at 390x844 and
1440x900: the restart and stop buttons of the cards and of all streams, their dialogs and results, the playback position on the
cards (format, counting, corrections, restart, its one timer), focus, touch target sizes, overlapping or overflowing text and
console errors.

The posters in the screenshots belong to their rights holders, see the [UI harness README](../ui-harness/README.md).
