// Checks the settings page in the UI harness at phone and desktop size: the restart and stop actions, the playback position
// on the cards, and by measurement that nothing overflows, touch targets are at least 44 px, no texts intersect and the console stays clean.
// Run with "npm run check"; see README.md.
import assert from 'node:assert/strict';
import { chromium } from 'playwright-core';
import { startServer } from './server.mjs';

const SIZES = [{ width: 390, height: 844 }, { width: 1440, height: 900 }];
const RESTARTED = 'Restarted with a new stream limit.';
const ENDED = 'This stream has ended or plays something else now.';
const PAUSED = 'Paused streams cannot be restarted.';
// Start of the controlled clock.
const START = Date.parse('2026-01-15T20:15:00Z');

// What is wrong with the layout of the given part, else of the open dialog, else of the whole page (empty = fine).
function layout(part) {
  const root = document.querySelector(part || 'dialog[open]') ?? document.getElementById('UploadShaperConfigPage');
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

// A refresh while the clock is controlled: the mock answers after 150 ms.
async function refreshAt(page) {
  await page.evaluate(() => document.getElementById('us-refresh').click());
  await page.clock.runFor(200);
  await idle(page);
}
// Changes the mock stream of a user; its position counts from now.
const setStream = (page, user, values) => page.evaluate(([u, v]) => {
  Object.assign(window.__model.Streams.find((t) => t.UserName === u), { positionAt: Date.now() }, v);
}, [user, values]);

// The playback position of a card: the whole part, its bar and its text.
function position(page, user) {
  const part = card(page, user).li.locator('.us-position');
  const time = part.locator('.us-position-time');
  return {
    part,
    bar: part.locator('.us-position-track'),
    text: () => time.textContent(),
    name: () => part.getAttribute('aria-label'),
  };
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
      ['client-limit'], ['client-limit', 'light'], ['playback'], ['playback', 'light']]) {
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
    await idle(page);   // else the refresh below is ignored while the request of the dialog still runs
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

  async 'playback position: format'(open) {
    const page = await open('playback', undefined, true);
    const alex = position(page, 'alex');
    // Without a runtime: no bar, and the hour appears once the position reaches it.
    await setStream(page, 'alex', { PositionSeconds: 3599, RuntimeSeconds: null });
    await refreshAt(page);
    assert.equal(await alex.text(), '59:59');
    assert.equal(await alex.name(), 'Playback position 59:59');
    assert.ok(await alex.bar.isHidden());
    await page.clock.runFor(1000);
    assert.equal(await alex.text(), '1:00:00');
    for (const [runtime, text] of [[3599, '12:34 / 59:59'], [3600, '0:12:34 / 1:00:00'], [36000, '0:12:34 / 10:00:00']]) {
      await setStream(page, 'alex', { PositionSeconds: 754, RuntimeSeconds: runtime });
      await refreshAt(page);
      assert.equal(await alex.text(), text);
      assert.ok(await alex.bar.isVisible());
    }
    await setStream(page, 'alex', { PositionSeconds: 2708, RuntimeSeconds: 2710 });
    await refreshAt(page);
    await page.clock.runFor(5000);
    assert.equal(await alex.text(), '45:10 / 45:10', 'never above the runtime');
    assert.equal(await alex.bar.locator('.us-position-fill').evaluate((el) => el.style.width), '100%');
  },

  async 'playback position: counting'(open) {
    const page = await open('playback', undefined, true);
    const [alex, tom, anna] = ['alex', 'tom', 'anna'].map((u) => position(page, u));
    const inactive = card(page, 'firstname.lastname@example-family.example.org').li.locator('.us-position-time');
    await setStream(page, 'alex', { PositionSeconds: 1000 });
    await setStream(page, 'anna', { PositionSeconds: 1000 });
    await refreshAt(page);
    assert.equal(await alex.text(), '16:40 / 45:10');
    await page.evaluate(() => {
      const root = document.getElementById('UploadShaperConfigPage');
      window.__card = root.querySelector('#us-streams > li');
      window.__changes = [];
      new MutationObserver((all) => window.__changes.push(...all.map((m) => {
        const el = m.target.nodeType === 1 ? m.target : m.target.parentElement;
        return el.closest('.us-position') ? '' : el.outerHTML.slice(0, 80);
      }))).observe(root, { subtree: true, childList: true, attributes: true, characterData: true });
    });
    const announced = await page.locator('#us-announce').textContent();
    await page.clock.runFor(3000);
    assert.equal(await alex.text(), '16:43 / 45:10');
    assert.equal(await anna.text(), '16:43');
    assert.equal(await alex.name(), 'Playback position 16:43 of 45:10');
    assert.equal(await tom.text(), '0:12:34 / 1:45:10 \u00b7 Paused');
    assert.equal(await tom.name(), 'Playback position 0:12:34 of 1:45:10, paused');
    assert.ok(await tom.part.isVisible());
    assert.equal(await inactive.textContent(), '9:59:59 / 10:00:00 \u00b7 Paused');
    assert.ok(await position(page, 'lena').part.isHidden(), 'releasing');
    assert.ok(await position(page, 'nina').part.isHidden(), 'position unknown');
    assert.ok(await alex.bar.isVisible());
    assert.ok(await anna.bar.isHidden(), 'no bar without a runtime');

    const changes = await page.evaluate(() => window.__changes);
    assert.ok(changes.length > 0, 'the ticks changed something');
    assert.deepEqual(changes.filter(Boolean), [], 'a tick changes the position only');
    assert.ok(await page.evaluate(() => window.__card === document.querySelector('#us-streams > li')), 'same card');
    assert.equal(await alex.part.getAttribute('role'), 'img');
    assert.equal(await alex.part.evaluate((el) => !!el.closest('[aria-live], [role="status"], [role="alert"], [role="log"]')), false);
    assert.equal(await page.locator('#us-announce').textContent(), announced);
  },

  async 'playback position: corrections'(open) {
    const page = await open('playback', undefined, true);
    const alex = position(page, 'alex');
    const status = async (values) => {
      await setStream(page, 'alex', values);
      await refreshAt(page);
      return alex.text();
    };
    assert.equal(await status({ PositionSeconds: 1000 }), '16:40 / 45:10');
    await page.clock.runFor(4000);
    assert.equal(await status({ PositionSeconds: 1002 }), '16:44 / 45:10', '2 s behind: no jump back');
    await page.clock.runFor(1000);
    assert.equal(await alex.text(), '16:45 / 45:10', 'and counts on');
    assert.equal(await status({ PositionSeconds: 1002 }), '16:42 / 45:10', '3 s behind');
    assert.equal(await status({ PositionSeconds: 1032 }), '17:12 / 45:10', '30 s ahead');
    assert.equal(await status({ PositionSeconds: 1031, ItemId: 'next' }), '17:11 / 45:10', 'another item');
  },

  async 'playback position: stale status'(open) {
    const page = await open('playback', undefined, true);
    const alex = position(page, 'alex');
    await setStream(page, 'alex', { PositionSeconds: 1000 });
    await refreshAt(page);
    await page.evaluate(() => {
      window.__getJSON = window.ApiClient.getJSON;
      window.ApiClient.getJSON = () => Promise.reject({ status: 500 });
    });
    await refreshAt(page);
    await page.clock.runFor(5000);
    assert.equal(await alex.text(), '16:40 / 45:10', 'stands still');
    await page.evaluate(() => { window.ApiClient.getJSON = window.__getJSON; });
    await setStream(page, 'alex', { PositionSeconds: 1100 });
    await refreshAt(page);
    await page.clock.runFor(2000);
    assert.equal(await alex.text(), '18:22 / 45:10');
  },

  async 'playback position: one timer, only while visible'(open) {
    const page = await open('playback', undefined, true);
    const alex = position(page, 'alex');
    await page.evaluate(() => {
      const set = window.setInterval.bind(window), clear = window.clearInterval.bind(window);
      window.__intervals = new Set();
      window.setInterval = (...args) => { const id = set(...args); window.__intervals.add(id); return id; };
      window.clearInterval = (id) => { window.__intervals.delete(id); clear(id); };
    });
    const timers = () => page.evaluate(() => window.__intervals.size);
    for (let i = 0; i < 3; i++) { await refreshAt(page); }
    assert.equal(await timers(), 1);
    const tabHidden = (hidden) => page.evaluate((h) => {
      Object.defineProperty(document, 'hidden', { configurable: true, get: () => h });
      document.dispatchEvent(new Event('visibilitychange'));
    }, hidden);
    for (const [leave, back] of [[() => page.evaluate(() => window.__hide()), () => page.evaluate(() => window.__show())],
      [() => tabHidden(true), () => tabHidden(false)]]) {
      await leave();
      assert.equal(await timers(), 0);
      const shown = await alex.text();
      await page.clock.runFor(5000);
      assert.equal(await alex.text(), shown, 'stands still');
      await back();
      await page.clock.runFor(200);
      await idle(page);
      assert.equal(await timers(), 1);
    }
  },

  async 'playback position during a restart'(open) {
    const page = await open('playback', undefined, true);
    const alex = position(page, 'alex');
    await hold(page);
    const rounds = [
      { button: card(page, 'alex').restart, from: 1000, during: '17:10 / 45:10', resumed: '18:20 / 45:10', later: '18:22 / 45:10' },
      { button: page.locator('#us-restart'), from: 2000, during: '33:50 / 45:10', resumed: '35:00 / 45:10', later: '35:02 / 45:10' },
    ];
    for (const { button, from, during, resumed, later } of rounds) {
      await setStream(page, 'alex', { PositionSeconds: from, RuntimeSeconds: 2710 });
      await refreshAt(page);
      const before = await alex.text();
      await button.click();
      await page.clock.runFor(200);
      await idle(page);
      await confirm(page);
      await page.clock.runFor(3000);
      assert.equal(await alex.text(), before, 'stands still right after confirming');
      // A status during the restart sets the value, but does not start the counting.
      await setStream(page, 'alex', { PositionSeconds: from + 30 });
      await refreshAt(page);
      assert.equal(await alex.text(), during);
      await page.clock.runFor(3000);
      assert.equal(await alex.text(), during, 'stands still after a status during the restart');
      // The old playback has stopped, the new one is not reported yet.
      await setStream(page, 'alex', { State: 'Releasing', ReleasingInSeconds: 25, PositionSeconds: null, RuntimeSeconds: null });
      await refreshAt(page);
      assert.ok(await alex.part.isHidden(), 'releasing');
      await setStream(page, 'alex', { State: 'Pending', ReleasingInSeconds: null });
      await refreshAt(page);
      await page.clock.runFor(3000);
      assert.ok(await alex.part.isVisible());
      assert.equal(await alex.text(), during, 'the last value, standing still');
      assert.ok(await position(page, 'nina').part.isHidden(), 'nothing to keep');
      await setStream(page, 'alex', { State: 'Active', PositionSeconds: from + 100, RuntimeSeconds: 2710 });
      await release(page);
      await page.clock.runFor(200);
      await idle(page);
      assert.equal(await alex.text(), resumed);
      await page.clock.runFor(2000);
      assert.equal(await alex.text(), later, 'counts on');
    }
  },

  async 'playback position of a stream that a restart of all leaves out'(open) {
    const page = await open('playback', undefined, true);
    const [alex, anna] = ['alex', 'anna'].map((u) => position(page, u));
    await setStream(page, 'alex', { PositionSeconds: 1000 });
    await setStream(page, 'anna', { PositionSeconds: 1000, Block: 'ClientTooOld' });
    await refreshAt(page);
    await hold(page);
    await page.click('#us-restart');
    await page.clock.runFor(200);
    await idle(page);
    await confirm(page);
    await page.clock.runFor(3000);
    assert.equal(await alex.text(), '16:40 / 45:10', 'restarted: stands still');
    assert.equal(await anna.text(), '16:43', 'blocked: counts on');
    // The same after a status during the restart.
    await setStream(page, 'alex', { PositionSeconds: 1030 });
    await setStream(page, 'anna', { PositionSeconds: 1100 });
    await refreshAt(page);
    await page.clock.runFor(2000);
    assert.equal(await alex.text(), '17:10 / 45:10');
    assert.equal(await anna.text(), '18:22');
    await release(page);
  },

  async 'playback position between a restart and the next status'(open) {
    for (const restart of [(page) => card(page, 'alex').restart, (page) => page.locator('#us-restart')]) {
      const page = await open('playback', undefined, true);
      const alex = position(page, 'alex');
      await setStream(page, 'alex', { PositionSeconds: 1000 });
      await refreshAt(page);
      await hold(page);
      await restart(page).click();
      await page.clock.runFor(200);
      await idle(page);
      await confirm(page);
      await page.clock.runFor(3000);
      // The status after the restart is not answered.
      await page.evaluate(() => { window.ApiClient.getJSON = () => new Promise(() => {}); });
      await release(page);
      await restart(page).filter({ hasNotText: 'Restarting' }).waitFor();
      await page.clock.runFor(3000);
      assert.equal(await alex.text(), '16:40 / 45:10', 'no jump forward after the restart');
    }
  },

  async 'playback position at 200 % text'(open) {
    const page = await open('playback');
    await page.addStyleTag({ content: 'html { font-size: 200% } body { font-size: 1rem }' });
    // Only the cards: the legend of the overview already overlaps at this size.
    assert.deepEqual(await page.evaluate(layout, '#us-streams'), []);
  },

  expected: { 'restart refused (409) and stream gone (404)': 2, 'failed action': 4, 'playback position: stale status': 1 },
};

async function run(browser, origin, size, check, name) {
  const contexts = [], errors = [];
  // With "clock" the test moves the time itself (page.clock.runFor).
  const open = async (scenario, theme, clock) => {
    const context = await browser.newContext({ viewport: size, colorScheme: 'dark', reducedMotion: 'reduce', locale: 'en-US' });
    contexts.push(context);
    const page = await context.newPage();
    page.setDefaultTimeout(8000);
    page.on('console', (m) => { if (m.type() === 'error' || m.type() === 'warning') { errors.push(m.text()); } });
    page.on('pageerror', (e) => errors.push('page error: ' + e.message));
    if (clock) { await page.clock.install({ time: START }); }
    await page.goto(`${origin}/tools/ui-harness/harness.html?scenario=${scenario}&clean=1${theme ? '&theme=' + theme : ''}`);
    assert.equal(await page.evaluate(() => document.documentElement.dataset.scenario), scenario, 'unknown scenario');
    await idle(page);
    await page.locator('#us-streams > li').first().waitFor();
    if (clock) { await page.clock.pauseAt(START + 5000); }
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
