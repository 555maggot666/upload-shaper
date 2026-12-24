// Renders the README screenshots, the catalogue image and the social preview into docs/images/.
// Source: the UI harness (mock data only). Run with "npm run images"; see README.md.
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';
import { recompress } from './png.mjs';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const OUT = path.join(ROOT, 'docs/images');
const HARNESS = 'tools/ui-harness/harness';
const NOW = '2026-01-15T20:15:00Z';
const MAX_BYTES = 700_000;
const MARGIN = 16;   // space above and below a cropped section
const WEIGHTS = [400, 600, 700];

const STATUS = 'section[aria-labelledby="us-status-title"]';
const SETTINGS = '#UploadShaperConfigForm';
const CARDS = '#us-status li.us-stream';

// from: section scrolled below the header (default: top of the page); to: element the image ends with (without it, the
// image is one screen of the given height).
// footer: sticky bar at the bottom of the screen; the image gets its height on top, so that it covers nothing.
// ready: element that shows the data has arrived.
const SHOTS = [
  { file: 'hero.png', scenario: 'showcase', width: 1280, from: STATUS, to: STATUS },
  { file: 'downloads.png', scenario: 'showcase-downloads', width: 1280, from: STATUS, to: STATUS },
  { file: 'bandwidth-saver.png', scenario: 'showcase-saver', width: 1280, to: STATUS },
  { file: 'stream-states.png', scenario: 'showcase-paused', width: 1280, from: STATUS, to: STATUS },
  // Below 900 px there is no side navigation; the image ends with the list of unlimited users.
  { file: 'settings.png', scenario: 'showcase-settings', width: 760, from: SETTINGS, to: '#us-dl-users-list', footer: '.us-actions', ready: '#us-dl-users-list li' },
  // One phone screen: the status box and the first card.
  { file: 'phone.png', scenario: 'showcase-phone', width: 390, height: 844, from: STATUS },
];
const BANNERS = [
  { file: 'catalog.png', width: 1280, height: 720, scale: 1.5 },   // 1920x1080
  { file: 'social-preview.png', width: 1280, height: 640, scale: 1 },
];

// The pages ask for "Noto Sans"; the pinned font makes the images independent of the installed fonts.
async function fontCss() {
  const faces = await Promise.all(WEIGHTS.map(async (weight) => {
    const file = new URL(`node_modules/@fontsource/noto-sans/files/noto-sans-latin-${weight}-normal.woff2`, import.meta.url);
    const data = await readFile(file).catch((cause) => {
      throw new Error(`Font not loaded: ${fileURLToPath(file)} is missing, run "npm ci --prefix tools/screenshots"`, { cause });
    });
    return `@font-face { font-family: "Noto Sans"; font-weight: ${weight}; src: url(data:font/woff2;base64,${data.toString('base64')}) format("woff2"); }`;
  }));
  return faces.join('\n');
}
const FONT_CSS = await fontCss();

const TYPES = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.svg': 'image/svg+xml', '.jpg': 'image/jpeg' };

// Read-only static server for the repository, limited to the file types above.
async function serve(req, res) {
  try {
    const file = path.join(ROOT, decodeURIComponent(new URL(req.url, 'http://localhost').pathname));
    const type = TYPES[path.extname(file)];
    if (!type || !file.startsWith(ROOT)) { throw new Error('not served'); }
    const body = await readFile(file);
    res.writeHead(200, { 'Content-Type': type });
    res.end(body);
  } catch {
    res.writeHead(404);
    res.end();
  }
}

// Returns what is wrong with the visible part of the page (empty = fine).
function inspect() {
  const header = document.querySelector('.hx-header');
  const top = header ? header.getBoundingClientRect().bottom : 0;
  const visible = (r) => r.height > 0 && r.bottom > top && r.top < innerHeight;
  const excerpt = (element) => element.textContent.trim().replace(/\s+/g, ' ').slice(0, 60);
  const problems = [];
  if (document.documentElement.scrollWidth > innerWidth) { problems.push('horizontal overflow'); }
  for (const img of document.images) {
    if (visible(img.getBoundingClientRect()) && !img.naturalWidth) { problems.push('broken image ' + img.getAttribute('src')); }
  }
  // A failed poster is hidden behind a letter, so it is not a visible broken image.
  for (const cover of document.querySelectorAll('.us-cover')) {
    if (visible(cover.getBoundingClientRect()) && !cover.querySelector('img')?.naturalWidth) {
      problems.push('missing poster: ' + excerpt(cover.parentElement));
    }
  }
  for (const card of document.querySelectorAll('li.us-stream, h2')) {
    const r = card.getBoundingClientRect();
    if (visible(r) && (r.top < top - 0.5 || r.bottom > innerHeight + 0.5)) {
      problems.push('cut off: ' + excerpt(card));
    }
  }
  if (/harness/i.test(document.title + ' ' + document.body.innerText)) { problems.push('the text "Harness" is visible'); }
  return problems;
}

const imagesLoaded = () => Array.from(document.images).every((img) => {
  const r = img.getBoundingClientRect();
  return img.complete || r.bottom <= 0 || r.top >= innerHeight;
});

async function render(browser, origin, shot) {
  const context = await browser.newContext({
    viewport: { width: shot.width, height: shot.height ?? 900 }, deviceScaleFactor: shot.scale ?? 2,
    colorScheme: 'dark', reducedMotion: 'reduce', locale: 'en-US', timezoneId: 'UTC',
  });
  try {
    const page = await context.newPage();
    const errors = [];
    page.on('console', (m) => { if (m.type() === 'error') { errors.push(m.text() + ' ' + (m.location().url ?? '')); } });
    page.on('pageerror', (e) => errors.push(e.message));
    await page.clock.setFixedTime(new Date(NOW));

    if (shot.scenario) {
      await page.goto(`${origin}/${HARNESS}.html?scenario=${shot.scenario}&clean=1`);
      // The harness falls back to another scenario for unknown names.
      const scenario = await page.evaluate(() => document.documentElement.dataset.scenario);
      if (scenario !== shot.scenario) { throw new Error(`scenario "${shot.scenario}" is missing in the UI harness`); }
      await page.locator('#us-status[aria-busy="false"]').waitFor();
      await page.locator(shot.ready ?? CARDS).first().waitFor();
      await page.locator('#hx-loading').waitFor({ state: 'hidden' });
    } else {
      await page.goto(`${origin}/tools/screenshots/banner.html`);
    }
    await page.addStyleTag({ content: FONT_CSS });
    await page.evaluate(async (weights) => {
      for (const weight of weights) {
        const faces = await document.fonts.load(`${weight} 16px "Noto Sans"`).catch(() => []);
        if (!faces.length) { throw new Error(`Font not loaded: Noto Sans ${weight}`); }
      }
      await document.fonts.ready;
    }, WEIGHTS);

    if (shot.scenario) {
      const { scrollY, height } = await page.evaluate(({ from, to, footer, margin }) => {
        const rect = (selector) => document.querySelector(selector).getBoundingClientRect();
        const header = rect('.hx-header').bottom;
        const scrollY = from ? Math.round(rect(from).top + window.scrollY - header) - margin : 0;
        const below = margin + (footer ? rect(footer).height : 0);
        return { scrollY, height: to ? Math.ceil(rect(to).bottom + window.scrollY - scrollY + below) : innerHeight };
      }, { from: shot.from, to: shot.to, footer: shot.footer, margin: MARGIN });
      await page.setViewportSize({ width: shot.width, height });
      const reached = await page.evaluate((y) => { window.scrollTo({ top: y, behavior: 'instant' }); return window.scrollY; }, scrollY);
      if (Math.abs(reached - scrollY) > 1) { throw new Error(`page too short to scroll to ${scrollY}px (got ${reached}px)`); }
    }
    await page.waitForFunction(imagesLoaded);

    const problems = [...await page.evaluate(inspect), ...errors];
    if (problems.length) { throw new Error(problems.join('; ')); }
    const png = recompress(await page.screenshot({ animations: 'disabled' }));
    if (png.length > MAX_BYTES) { throw new Error(`${png.length} bytes, limit is ${MAX_BYTES}`); }
    return png;
  } finally {
    await context.close();
  }
}

const server = createServer(serve);
await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
const origin = `http://127.0.0.1:${server.address().port}`;
let browser;
try {
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  // Write only after all images passed, so a failure never leaves a half-updated set.
  const results = [];
  for (const shot of [...SHOTS, ...BANNERS]) {
    try {
      results.push([shot.file, await render(browser, origin, shot)]);
    } catch (error) {
      throw new Error(`${shot.file}: ${error.message}`, { cause: error });
    }
  }
  await mkdir(OUT, { recursive: true });
  for (const [file, png] of results) {
    await writeFile(path.join(OUT, file), png);
    console.log(`${file}  ${png.readUInt32BE(16)}x${png.readUInt32BE(20)}  ${Math.round(png.length / 1000)} KB`);
  }
} finally {
  await browser?.close();
  server.close();
}
