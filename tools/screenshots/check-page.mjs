// Checks the settings page in the UI harness at phone and desktop size: the restart and stop actions, and by measurement
// that nothing overflows, touch targets are at least 44 px, no texts intersect and the console stays clean.
// Run with "npm run check"; see README.md.
import assert from 'node:assert/strict';
import { chromium } from 'playwright-core';
import { startServer } from './server.mjs';

const SIZES = [{ width: 390, height: 844 }, { width: 1440, height: 900 }];
const RESTARTED = 'Restarted with a new stream limit.';
const ENDED = 'This stream has ended or plays something else now.';
const PAUSED = 'Paused streams cannot be restarted.';

// What is wrong with the layout of the open dialog, else of the whole page (empty = fine).
function layout() {
  const root = document.querySelector('dialog[open]') ?? document.getElementById('UploadShaperConfigPage');
  const problems = [];
  if (document.documentElement.scrollWidth > innerWidth) { problems.push('horizontal overflow'); }
  const name = (el) => (el.textContent.trim() || el.id || el.tagName).replace(/\s+/g, ' ').slice(0, 50);
  // The part of a box that its scrolling or clipping ancestors show.
  const clip = (r, el) => {
    let { left, top, right, bottom } = r;
    for (let p = el.parentElement; p && root.contains(p); p = p.parentElement) {
      if (getComputedStyle(p).overflowY !== 'visible') {
        const c = p.getBoundingClientRect();
        [left, top, right, bottom] = [Math.max(left, c.left), Math.max(top, c.top), Math.min(right, c.right), Math.min(bottom, c.bottom)];
      }
    }
    return { left, top, right, bottom };
  };
  const shown = (el) => el.checkVisibility() && !el.closest('.us-sr');
  const boxes = [];
  for (const el of root.querySelectorAll('button, select, summary, input')) {
    if (!shown(el)) { continue; }
    const target = el.type === 'checkbox' ? el.closest('label') : el;
    const r = target.getBoundingClientRect();
    if (r.height < 43.5 || r.width < 43.5) { problems.push(`target ${Math.round(r.width)}x${Math.round(r.height)}: ${name(target)}`); }
    // The save bar is sticky and covers the settings on purpose.
    if (el.type !== 'checkbox' && !el.closest('.us-actions')) { boxes.push({ el, ...clip(r, el) }); }
  }
  const texts = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  for (let node = texts.nextNode(); node; node = texts.nextNode()) {
    const el = node.parentElement;
    if (!node.data.trim() || !shown(el) || el.closest('button, select, summary, script, style, .us-actions')) { continue; }
    const range = document.createRange();
    range.selectNodeContents(node);
    for (const r of range.getClientRects()) { boxes.push({ el, ...clip(r, el) }); }
  }
  for (const b of boxes) {
    if (b.right > innerWidth + 0.5 && b.right > b.left) { problems.push('outside the screen: ' + name(b.el)); }
  }
  for (let i = 0; i < boxes.length; i++) {
    for (let j = i + 1; j < boxes.length; j++) {
      const a = boxes[i], b = boxes[j];
      if (a.el !== b.el && Math.min(a.right, b.right) - Math.max(a.left, b.left) > 1 && Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top) > 1) {
        problems.push(`intersect: "${name(a.el)}" and "${name(b.el)}"`);
      }
    }
  }
  return problems;
}

async function fits(page, what) {
  assert.deepEqual(await page.evaluate(layout), [], `layout: ${what}`);
}

const idle = (page) => page.locator('#us-status[aria-busy="false"]').waitFor();
const hold = (page, on = true) => page.evaluate((v) => { window.__actionHold = v; }, on);
const release = (page) => page.evaluate(() => window.__release());
// The users of the stream cards, top to bottom.
const users = (page) => page.locator('#us-streams > li .us-card-actions button:first-child')
  .evaluateAll((all) => all.map((b) => b.getAttribute('aria-label').split(', ').at(-2)));
// A refresh that leaves the focus where it is.
async function refresh(page) {
  await page.evaluate(() => document.getElementById('us-refresh').click());
  await idle(page);
}

// The card of the stream of a user and its parts.
function card(page, user) {
  const li = page.locator(`#us-streams li.us-stream:has(button[aria-label*=", ${user}, "])`).first();
  return {
    li,
    restart: li.locator('.us-card-actions button').nth(0),
    stop: li.locator('.us-card-actions button').nth(1),
    result: li.locator('.us-card-result'),
    block: li.locator('.us-card-block'),
  };
}

const has = async (locator, text) => locator.filter({ hasText: text }).waitFor();
const focused = (locator) => locator.evaluate((el) => el === document.activeElement);
const dialogOpen = (page) => page.locator('#us-action-dialog').evaluate((d) => d.open);
const requests = (page, name) => page.evaluate((n) => window.__requests.filter((r) => r.startsWith(`POST /UploadShaper/${n}`)), name);
const confirm = (page) => page.click('#us-action-confirm');

// Each check gets a fresh page; "expected" = how many failures the page is meant to log.
const CHECKS = {
  async 'layout of the states'(open) {
    for (const [scenario, theme] of [['cards-actions'], ['cards-actions', 'light'], ['states'], ['paused-mixed'], ['stop-unreadable'], ['restart-blocked'], ['adopted'],
      ['client-limit'], ['client-limit', 'light']]) {
      const page = await open(scenario, theme);
      await fits(page, `${scenario} ${theme ?? ''}`);
    }
  },

  async 'the app asked for less than the source'(open) {
    const page = await open('client-limit');
    const reason = (user) => card(page, user).li.locator('.us-reason-text').textContent();
    assert.equal(await reason('alex'), 'The app asked for at most 4\u00a0Mbps (source 8.24\u00a0Mbps).');
    assert.equal(await reason('tom'), 'The app asked for at most 4\u00a0Mbps.', 'unknown source');
    assert.ok(await card(page, 'alex').li.locator('.us-reason-text').isVisible());
    assert.ok(await card(page, 'alex').li.locator('.us-reason-label').isHidden(), 'the value is not from the start');
    assert.match(await card(page, 'anna').li.textContent(), /Stream limit 4\u00a0Mbps.*Reserved 8\.24\u00a0Mbps/, 'direct play above the limit');
    for (const user of ['alex', 'tom', 'lena']) { assert.doesNotMatch(await card(page, user).li.textContent(), /Reserved/, user); }
  },

  async 'restart of one card while the list changes'(open) {
    const page = await open('restart-full');
    await hold(page);
    const order = await users(page);
    const alex = card(page, 'alex');
    assert.equal(await alex.restart.getAttribute('aria-label'), 'Restart, Dune: Part Two, alex, Pixel 8');
    await alex.restart.click();
    assert.equal(await page.locator('#us-action-title').textContent(), 'Restart this stream?');
    assert.match(await page.locator('#us-action-list').textContent(), /alex \(Pixel 8\).*Dune: Part Two/);
    await fits(page, 'restart dialog for one stream');
    await confirm(page);
    await has(alex.restart, 'Restarting…');
    assert.ok(await focused(alex.restart), 'focus back on the button');
    await alex.restart.evaluate((b) => b.click());
    assert.equal(await dialogOpen(page), false, 'a running restart cannot be started again');

    // The server lists the restarted stream last now; the card keeps its place.
    await refresh(page);
    assert.equal(await page.evaluate(() => window.__model.Streams.at(-1).UserName), 'alex');
    assert.deepEqual(await users(page), order);
    const before = await alex.restart.boundingBox();
    assert.equal(await page.locator('#us-streams button', { hasText: 'Restarting…' }).count(), 1);
    assert.ok(await focused(alex.restart), 'focus after the refresh');
    assert.equal(await card(page, 'tom').restart.getAttribute('aria-disabled'), 'false');
    // While the app is switching over nothing plays, and the stop stays possible.
    await page.evaluate(() => { window.__model.Streams.at(-1).State = 'Pending'; window.__model.measured += 1; });
    await refresh(page);
    assert.equal(await alex.stop.getAttribute('aria-disabled'), 'false');
    await page.evaluate(() => { window.__model.Streams.at(-1).State = 'Active'; });
    await release(page);

    await has(alex.result, RESTARTED);
    await idle(page);
    await has(alex.li, 'Bandwidth saver: limited to 2.5');
    assert.ok(await focused(alex.restart), 'focus after the restart');
    const box = await alex.restart.boundingBox();
    assert.ok(box.y > 0 && box.y < page.viewportSize().height, `the card stays on the screen (before ${before.y}, now ${box.y})`);
    const sent = await requests(page, 'RestartStream ');
    assert.equal(sent.length, 1);
    const stream = await page.evaluate(() => window.__model.Streams.find((t) => t.UserName === 'alex'));
    assert.deepEqual(JSON.parse(sent[0].slice(sent[0].indexOf('{'))), { Key: stream.Key, ItemId: stream.ItemId });
    await fits(page, 'card with result');
  },

  async 'restart that is not confirmed'(open) {
    const page = await open('restart-partial');
    const anna = card(page, 'anna');
    await anna.restart.click();
    await confirm(page);
    await has(anna.result, 'The app did not restart the stream. It keeps playing with its current limit.');
    await idle(page);
    await fits(page, 'not confirmed');
    for (const [reason, text] of [['NotReported', 'has not reported playback yet'], ['Unknown', 'did not confirm the restart'],
      ['Stopped', 'A stop was requested before the restart was confirmed. Check the device.'],
      ['SendFailed', 'The restart command could not be sent. Check the server log.']]) {
      await page.evaluate((r) => { window.__notConfirmed = r; }, reason);
      await anna.restart.click();
      await confirm(page);
      await has(anna.result, text);
      await idle(page);
      assert.doesNotMatch(await anna.li.textContent(), /keeps playing/);
    }
    // "It keeps playing" goes once nothing plays on the device.
    await page.evaluate(() => { window.__notConfirmed = 'KeepsPlaying'; });
    await anna.restart.click();
    await confirm(page);
    await has(anna.result, 'keeps playing');
    await idle(page);
    await page.evaluate(() => { window.__model.Streams.find((t) => t.UserName === 'anna').State = 'Pending'; });
    await refresh(page);
    assert.equal(await anna.result.textContent(), '');
  },

  async 'restart refused (409) and stream gone (404)'(open) {
    const page = await open('restart-full');
    const alex = card(page, 'alex');
    await alex.restart.click();
    await idle(page);
    await page.evaluate(() => { window.__model.Streams.find((t) => t.UserName === 'alex').PausedForSeconds = 5; });
    await confirm(page);
    await has(alex.result, PAUSED);
    await idle(page);
    assert.equal((await alex.li.innerText()).split(PAUSED).length, 2, 'the reason shows once');
    assert.ok(await focused(alex.restart));

    const tom = card(page, 'tom');
    await tom.restart.click();
    await idle(page);
    await page.evaluate(() => { window.__model.Streams.find((t) => t.UserName === 'tom').ItemId = 'next'; });
    await confirm(page);
    await has(tom.result, ENDED);
    await idle(page);
    await refresh(page);
    assert.equal(await tom.result.textContent(), ENDED, 'the message outlives the refresh');

    // The dialog notices it too.
    const anna = card(page, 'anna');
    await anna.restart.click();
    await idle(page);
    await page.evaluate(() => { window.__model.Streams = window.__model.Streams.filter((t) => t.UserName !== 'anna'); });
    await refresh(page);
    assert.ok(await page.locator('#us-action-confirm').isDisabled());
    assert.equal(await page.locator('#us-action-empty').textContent(), ENDED);
    assert.equal(await page.locator('#us-action-empty').getAttribute('role'), 'status');
    assert.ok(await page.locator('#us-action-text').isHidden(), 'nothing is interrupted');
    await fits(page, 'dialog of an ended stream');
    await page.click('#us-action-cancel');
    // The opener is gone with its card: the next card takes the focus.
    await page.waitForFunction(() => document.activeElement?.getAttribute('aria-label')?.includes(', tom, '));
  },

  async 'every disabled reason is visible and sends nothing'(open) {
    const page = await open('cards-actions');
    const reasons = new Set();
    for (const li of await page.locator('#us-streams > li').all()) {
      const restart = li.locator('.us-card-actions button').nth(0);
      if (await restart.getAttribute('aria-disabled') !== 'true') { continue; }
      const block = li.locator('.us-card-block');
      assert.ok(await block.isVisible());
      assert.equal(await restart.getAttribute('aria-describedby'), await block.getAttribute('id'));
      reasons.add(await block.textContent());
      await restart.evaluate((b) => b.click());
      assert.equal(await dialogOpen(page), false);
    }
    assert.deepEqual([...reasons].sort(), [
      'A restart is already running.', 'No playback on the device right now.', 'Only videos can be restarted, not music or live TV.',
      PAUSED, 'The playback position is unknown.', 'This app cannot be controlled remotely.', 'Update the Jellyfin app to 0.20.2 or newer.',
    ]);
    const waiting = card(page, 'nina');
    assert.equal(await waiting.stop.getAttribute('aria-disabled'), 'true');
    await waiting.stop.evaluate((b) => b.click());
    assert.equal(await dialogOpen(page), false);
    assert.equal(await card(page, 'maria').stop.getAttribute('aria-disabled'), 'false', 'stop needs no remote control to be tried');
    assert.deepEqual(await requests(page, ''), []);
  },

  async 'stop during a restart wins'(open) {
    const page = await open('stop-partial');
    const anna = card(page, 'anna');
    await hold(page);
    await anna.restart.click();
    await confirm(page);
    await has(anna.restart, 'Restarting…');
    await hold(page, false);
    await page.evaluate(() => { window.__actionDelay = 500; });
    await anna.stop.click();
    assert.equal(await page.locator('#us-action-title').textContent(), 'Stop this stream?');
    assert.equal(await page.locator('#us-action-text').textContent(), 'Playback ends on the device.');
    assert.ok(await page.locator('#us-action-confirm.us-danger:not(.button-submit)').isVisible(), 'stop is confirmed in danger style');
    await fits(page, 'stop dialog for one stream');
    await confirm(page);
    await has(anna.stop, 'Stopping…');
    await has(anna.result, 'The app did not confirm the stop.');
    await release(page);   // the late answer of the restart
    await idle(page);
    assert.match(await anna.result.textContent(), /did not confirm the stop/);
    assert.equal((await requests(page, 'StopStream ')).length, 1);
  },

  async 'stop of an app without media control'(open) {
    const page = await open('stop-unsupported');
    const anna = card(page, 'anna');
    assert.doesNotMatch(await anna.li.textContent(), /stopping remotely/, 'not before a stop was tried');
    await anna.stop.click();
    await confirm(page);
    await has(anna.result, 'The app does not support stopping remotely. Check the device.');
    await idle(page);
    await fits(page, 'stop not supported');
    await page.click('#us-stop');
    await confirm(page);
    await has(page.locator('#us-action-result'), '2 of 3 streams stopped. Not confirmed: anna (Living Room TV, the app does not support stopping remotely).');
    await idle(page);
  },

  async 'stopped card disappears and the focus goes to its neighbour'(open) {
    const page = await open('stop-full');
    const [first, second, third] = await users(page);
    // The next card, else the previous one, else the empty-state text.
    for (const [user, next, left] of [[first, second, 2], [third, second, 1], [second, null, 0]]) {
      await card(page, user).stop.click();
      await confirm(page);
      await page.waitForFunction((n) => document.querySelectorAll('#us-streams > li').length === n, left);
      const target = next ? card(page, next).restart : page.locator('#us-state');
      assert.ok(await focused(target), `focus on ${next ?? 'the empty state'} after ${user}`);
      await page.waitForFunction(() => {
        const box = document.activeElement.getBoundingClientRect();
        return box.top >= 0 && box.bottom <= window.innerHeight;
      });
      await idle(page);
    }
    assert.equal(await page.locator('#us-state').textContent(), 'No active remote streams.');
  },

  async 'cards keep their order and the opener gets the focus'(open) {
    const page = await open('restart-full');
    const order = await users(page);
    const alex = card(page, 'alex');
    // Opened without focusing the button, as a tap does on iOS.
    await alex.restart.evaluate((b) => b.click());
    await page.click('#us-action-cancel');
    await page.waitForFunction(() => document.activeElement?.getAttribute('aria-label')?.startsWith('Restart, Dune'));
    await hold(page);
    await alex.restart.click();
    await confirm(page);
    await has(alex.restart, 'Restarting…');
    await page.evaluate(() => document.activeElement.blur());
    // Gone for a moment, then listed anew.
    const stream = await page.evaluate(() => window.__model.Streams.pop());
    await refresh(page);
    assert.equal((await users(page)).length, 2);
    await page.evaluate((t) => { window.__model.Streams.push(t); }, stream);
    await release(page);
    await has(alex.result, RESTARTED);
    await idle(page);
    await refresh(page);
    assert.deepEqual(await users(page), order);
  },

  async 'failed action'(open) {
    const page = await open('restart-full');
    const alex = card(page, 'alex');
    for (const [fail, message] of [[500, 'Could not restart the stream (HTTP 500).'], ['none', 'No answer from the server. Check whether the stream restarted.']]) {
      await page.evaluate((f) => { window.__actionFail = f; }, fail);
      await alex.restart.click();
      await confirm(page);
      await has(alex.result, message);
      await idle(page);
      assert.equal(await alex.restart.getAttribute('aria-disabled'), 'false');
      assert.equal(await alex.stop.getAttribute('aria-disabled'), 'false');
      assert.equal(await alex.restart.textContent(), 'Restart');
      assert.doesNotMatch(await alex.li.textContent(), /keeps playing/);
      await fits(page, `failed restart of one stream (${fail})`);
    }
    for (const [fail, message] of [[500, 'Could not restart the streams (HTTP 500).'], ['none', 'No answer from the server. Check whether the streams restarted.']]) {
      await page.evaluate((f) => { window.__actionFail = f; }, fail);
      await page.click('#us-restart');
      await confirm(page);
      await has(page.locator('#us-action-result'), message);
      await idle(page);
      assert.ok(await page.locator('#us-restart').isEnabled());
      assert.equal(await page.locator('#us-restart').getAttribute('aria-disabled'), 'false');
      assert.equal(await page.locator('#us-restart').textContent(), 'Restart active streams');
      assert.doesNotMatch(await page.locator('#us-overview, #us-streams, #us-action-result').allTextContents().then((t) => t.join()), /keeps playing/);
      await fits(page, `failed restart of all streams (${fail})`);
    }
  },

  async 'stop of a stream that is switching over'(open) {
    const page = await open('stop-full');
    const alex = card(page, 'alex');
    await page.evaluate(() => { window.__switching = 'alex'; });
    await alex.stop.click();
    await confirm(page);
    await has(alex.result, 'The stream was switching over. Check the device.');
    await idle(page);

    await page.evaluate(() => { window.__switching = 'tom'; window.__model.Streams.find((t) => t.UserName === 'alex').State = 'Active'; });
    await refresh(page);
    await page.click('#us-stop');
    await confirm(page);
    const result = page.locator('#us-action-result');
    await has(result, 'Not confirmed: tom (');
    await idle(page);
    await refresh(page);
    assert.match(await result.textContent(), /2 of 3 streams stopped\. Not confirmed: tom \(.*switching over\)\./);
  },

  async 'restart all'(open) {
    const page = await open('restart-partial');
    await page.click('#us-restart');
    assert.equal(await page.locator('#us-action-list li').count(), 3);
    assert.equal(await page.locator('#us-action-skipped-list li').count(), 1);
    assert.match(await page.locator('#us-action-skipped-list').textContent(), /tom \(Firefox\).*Paused streams cannot be restarted\./);
    await fits(page, 'restart all dialog');
    await page.click('#us-action-cancel');
    assert.ok(await focused(page.locator('#us-restart')));
    await page.click('#us-restart');
    await confirm(page);
    await has(page.locator('#us-restart'), 'Restarting…');
    await has(page.locator('#us-action-result'), '2 of 3 streams restarted. Not confirmed: anna (Living Room TV). Skipped: tom (Firefox, paused).');
    await has(card(page, 'anna').result, 'It keeps playing with its current limit.');
    assert.equal(await card(page, 'alex').result.textContent(), '');
    await idle(page);
    await fits(page, 'restart all result');
  },

  async 'restart all keeps a newer card result'(open) {
    const page = await open('restart-partial');
    const anna = card(page, 'anna');
    await hold(page);
    await page.click('#us-restart');
    await confirm(page);
    await hold(page, false);
    await page.evaluate(() => { window.__switching = 'anna'; });
    await anna.stop.click();
    await confirm(page);
    await has(anna.result, 'The stream was switching over.');
    await release(page);   // the late answer of the restart
    await has(page.locator('#us-action-result'), 'Not confirmed: anna');
    assert.match(await anna.result.textContent(), /switching over/);
  },

  async 'a stream that becomes blocked is announced in its dialog'(open) {
    const page = await open('restart-full');
    await card(page, 'anna').restart.click();
    await idle(page);
    const reason = page.locator('#us-action-reason');
    assert.equal(await reason.textContent(), '');
    await page.evaluate(() => { window.__model.Streams.find((t) => t.UserName === 'anna').Block = 'Paused'; });
    await refresh(page);
    assert.equal(await reason.textContent(), 'Cannot be restarted. ' + PAUSED);
    assert.equal(await reason.getAttribute('role'), 'status');
  },

  async 'stop all during restart all'(open) {
    const page = await open('stop-full');
    await hold(page);
    await page.click('#us-restart');
    await confirm(page);
    await hold(page, false);
    await page.evaluate(() => { window.__actionDelay = 500; });
    await page.click('#us-stop');
    assert.equal(await page.locator('#us-action-title').textContent(), 'Stop active streams?');
    assert.equal(await page.locator('#us-action-list li').count(), 3);
    await fits(page, 'stop all dialog');
    await confirm(page);
    const result = page.locator('#us-action-result');
    await has(result, '3 of 3 streams stopped.');
    await release(page);   // the late answer of the restart
    await idle(page);
    assert.equal(await result.textContent(), '3 of 3 streams stopped.');
  },

  async 'no restart possible'(open) {
    const page = await open('restart-blocked');
    assert.ok(await page.locator('#us-restart').isDisabled());
    assert.ok(await page.locator('#us-stop').isEnabled());
    await has(page.locator('#us-restart-note'), 'None of the active streams can be restarted right now.');
    const [button, note] = [await page.locator('#us-restart').boundingBox(), await page.locator('#us-restart-note').boundingBox()];
    const stop = await page.locator('#us-stop').boundingBox();
    assert.ok(note.y >= button.y + button.height && (page.viewportSize().width > 800 || note.y + note.height <= stop.y), 'note under Restart');
    await page.evaluate(() => { window.__model.Active = false; });
    await refresh(page);
    await has(page.locator('#us-restart-note'), 'No stream can be restarted. Restarting needs an active plugin.');
    await fits(page, 'inactive plugin');
  },

  expected: { 'restart refused (409) and stream gone (404)': 2, 'failed action': 4 },
};

async function run(browser, origin, size, check, name) {
  const contexts = [], errors = [];
  const open = async (scenario, theme) => {
    const context = await browser.newContext({ viewport: size, colorScheme: 'dark', reducedMotion: 'reduce', locale: 'en-US' });
    contexts.push(context);
    const page = await context.newPage();
    page.setDefaultTimeout(8000);
    page.on('console', (m) => { if (m.type() === 'error' || m.type() === 'warning') { errors.push(m.text()); } });
    page.on('pageerror', (e) => errors.push('page error: ' + e.message));
    await page.goto(`${origin}/tools/ui-harness/harness.html?scenario=${scenario}&clean=1${theme ? '&theme=' + theme : ''}`);
    assert.equal(await page.evaluate(() => document.documentElement.dataset.scenario), scenario, 'unknown scenario');
    await idle(page);
    await page.locator('#us-streams > li').first().waitFor();
    return page;
  };
  try {
    await check(open);
    const logged = errors.filter((e) => /^Upload Shaper: .* failed/.test(e));
    assert.deepEqual(errors.filter((e) => !logged.includes(e)), [], 'console');
    assert.equal(logged.length, CHECKS.expected[name] ?? 0, 'logged failures: ' + logged.join('; '));
  } finally {
    await Promise.all(contexts.map((c) => c.close()));
  }
}

const server = await startServer();
let browser, failed = 0;
try {
  browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined });
  for (const size of SIZES) {
    for (const [name, check] of Object.entries(CHECKS)) {
      if (name === 'expected') { continue; }
      try {
        await run(browser, server.origin, size, check, name);
        console.log(`ok    ${size.width}x${size.height}  ${name}`);
      } catch (error) {
        failed++;
        console.log(`FAIL  ${size.width}x${size.height}  ${name}\n${error.message}`);
      }
    }
  }
} finally {
  await browser?.close();
  server.close();
}
console.log(failed ? `${failed} checks failed` : 'all checks passed');
process.exitCode = failed ? 1 : 0;
