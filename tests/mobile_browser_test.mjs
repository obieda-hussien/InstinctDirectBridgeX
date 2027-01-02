// The mobile page in a real browser, on the machine that runs the bridge.
import { execSync } from 'node:child_process';
//
// The unit tests prove the shape of the page and the maths of the signature. They cannot prove the things
// that only exist in a browser: that IndexedDB keeps a non-extractable key across a reload, that WebCrypto
// signs the message the bridge expects, and that a click actually gets an approval through to a waiting
// call. This script does exactly that, with Chromium, against a live bridge on loopback.
//
// Usage: node tests/mobile_browser_test.mjs <baseUrl> <mobilePairingCode> <adminToken>
//   baseUrl           e.g. http://127.0.0.1:8787
//   mobilePairingCode the code from POST /admin/mobile/pairing
//   adminToken        the dashboard token, read from the data directory
//
// Exit code 0 only when every check printed ok.

import { chromium } from 'playwright';

const [baseUrl, mobileCode, adminToken] = process.argv.slice(2);
if (!baseUrl || !mobileCode || !adminToken) {
  console.error('usage: node tests/mobile_browser_test.mjs <baseUrl> <mobilePairingCode> <adminToken>');
  process.exit(2);
}

// The bridge serves https with a certificate it signed itself, which is exactly what a phone is asked to
// accept once. This script accepts it the same way: every fetch here goes to that certificate.
process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0';

const admin = { 'X-Bridge-Admin-Token': adminToken, 'Content-Type': 'application/json' };
let failures = 0;

function check(ok, what, detail) {
  if (ok) { console.log('  ok: ' + what); }
  else { console.log('  FAILED: ' + what + (detail ? ' :: ' + detail : '')); failures++; }
}

// The page says why it did not draw in #app, and the line that reports a key sits inside the sealed
// payload - so a page that never drew has no #key-state at all. Waiting for that element and letting the
// timeout stand on its own threw away the only sentence that explains it.
async function keyStateOf(page, timeout) {
  try {
    await page.waitForFunction(() => {
      const element = document.getElementById('key-state');
      return element && /holds a signing key|could not|did not accept/.test(element.textContent || '');
    }, { timeout: timeout || 20000 });
    return { ok: true, text: (await page.textContent('#key-state')) || '' };
  } catch {
    const app = ((await page.textContent('#app').catch(() => '')) || '').replace(/\s+/g, ' ').slice(0, 300);
    const sw = await page.evaluate(() => window.__swError || '').catch(() => '');
    const state = ((await page.textContent('#key-state').catch(() => '')) || '');
    // What the line actually said, and what the page's own console said while it waited: a redraw puts the
    // payload's copy of this line back, so "no #key-state" is usually "the line says something else".
    const said = ((await page.evaluate(() => (window.__said || []).slice(-5).join(' | ')).catch(() => '')) || '');
    return {
      ok: false,
      text: state,
      why: 'no #key-state matching the key it should hold; the line says: ' + (state || '(nothing)')
        + '; #app says: ' + (app || '(empty)') + (sw ? ' sw=' + sw : '') + (said ? ' console=' + said : '')
    };
  }
}

async function adminGet(path) {
  const response = await fetch(baseUrl + path, { headers: admin });
  const text = await response.text();
  let parsed = null;
  try { parsed = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: response.status, body: parsed, text };
}

async function adminPost(path, body) {
  const response = await fetch(baseUrl + path, { method: 'POST', headers: admin, body: JSON.stringify(body ?? {}) });
  const text = await response.text();
  let parsed = null;
  try { parsed = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: response.status, body: parsed, text };
}

// A paired client token, so this script can ask the bridge to do something the gate will hold.
const pairing = await adminPost('/admin/pairing', {});
if (pairing.status !== 200 || !pairing.body?.code) {
  console.error('could not mint a pairing code: ' + pairing.status + ' ' + pairing.text);
  process.exit(2);
}
const pairResponse = await fetch(baseUrl + '/pair', {
  method: 'POST',
  headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ code: pairing.body.code, client_name: 'browser test' })
});
const tokens = await pairResponse.json();
if (!tokens?.access_token) {
  console.error('could not pair the test client: ' + JSON.stringify(tokens));
  process.exit(2);
}
const bearer = { Authorization: 'Bearer ' + tokens.access_token, 'Content-Type': 'application/json' };

// A file the gate will want the owner to approve writing.
const target = process.env.RUNNER_TEMP
  ? process.env.RUNNER_TEMP + '\\mobile-approval-probe.txt'
  : '/tmp/mobile-approval-probe.txt';

async function askWrite() {
  const response = await fetch(baseUrl + '/tools/call', {
    method: 'POST',
    headers: bearer,
    body: JSON.stringify({ tool: 'filesystem.write_text', arguments: { path: target, content: 'signed from a browser\n' } })
  });
  const text = await response.text();
  return { status: response.status, text };
}

const first = await askWrite();
const asked = /owner confirmation required: ([0-9a-f]{8})/.exec(first.text);
check(!!asked, 'the gate holds the write and names a request', first.text.slice(0, 200));
if (!asked) { process.exit(1); }

// The bridge's certificate is one this machine signed itself, and a phone that has tapped through the
// warning carries on with a working page - including its service worker. The flag is passed to the browser
// rather than the context because the worker's own script fetch is not covered by the context option.
const browser = await chromium.launch({ args: ['--ignore-certificate-errors', '--allow-insecure-localhost'] });
// A phone, not a desktop: 360 CSS pixels wide is the screen this page is designed for.
const context = await browser.newContext({ viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, ignoreHTTPSErrors: true });
const page = await context.newPage();
// The page's own console, kept where a failed check can quote it: a script that throws between two draws
// leaves a line that never changes, and the sentence it threw is the only thing that explains why.
await page.addInitScript(() => {
  window.__said = [];
  const keep = (level) => (message) => {
    try { window.__said.push(level + ': ' + (message && message.message ? message.message : String(message))); }
    catch (error) { /* nothing to record */ }
  };
  const original = console.error;
  console.error = function () { keep('error').apply(null, arguments); original.apply(console, arguments); };
  window.addEventListener('error', (event) => { window.__said.push('thrown: ' + (event.message || '')); });
  window.addEventListener('unhandledrejection', (event) => {
    window.__said.push('rejected: ' + ((event.reason && event.reason.message) || String(event.reason)));
  });
});

try {
  // The pairing link the dashboard shows: one code, one use, exchanged for a cookie.
  // The link renders a confirm page and the page's own POST spends the code, so the redirect is a moment
  // later than it used to be - and that is the point: a prefetch of this URL spends nothing.
  await page.goto(baseUrl + '/m/pair/' + encodeURIComponent(mobileCode), { waitUntil: 'domcontentloaded' });
  await page.waitForURL((url) => url.pathname === '/m', { timeout: 15000 }).catch(() => {});
  const pairBody = (await page.textContent('body')) || '';
  check(page.url().endsWith('/m'), 'the code is exchanged and the address bar leaves the token behind',
    page.url() + ' :: ' + pairBody.replace(/\s+/g, ' ').slice(0, 240));

  // The key is generated in the browser and registered with the bridge.
  const firstKeys = await keyStateOf(page, 15000);
  check(firstKeys.ok && /holds a signing key/.test(firstKeys.text),
    'the browser generated a key and the bridge accepted it', firstKeys.why || firstKeys.text);

  // What the tunnel provider sees. The page arrives as a shell and its contents as a sealed envelope:
  // this reads the envelope straight off the wire, the way a provider in the middle would, and asserts
  // there is nothing readable in it.
  const wire = await page.evaluate(async () => {
    const response = await fetch('/m/state.json', { credentials: 'same-origin' });
    return { status: response.status, text: await response.text() };
  });
  check(wire.status === 200 && wire.text.includes('ECDH-ES-256-GCM'),
    'the page contents arrive sealed, not as readable HTML', wire.text.slice(0, 160));
  check(!wire.text.includes('Waiting for you') && !wire.text.includes('filesystem'),
    'the waiting request is not readable on the wire', wire.text.slice(0, 200));

  // It installs on a home screen: the manifest has to be reachable, say where to start, and the page has
  // to fit a 360 pixel screen without a sideways scroll.
  const manifest = await page.evaluate(() => fetch('/m/manifest.webmanifest').then((r) => r.json()));
  check(manifest.start_url === '/m' && manifest.display === 'standalone',
    'the manifest is served and asks to start at /m as a standalone app', JSON.stringify(manifest).slice(0, 200));

  const fits = await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1);
  check(fits, 'the page fits a 360 pixel screen without scrolling sideways');

  // The section bar: the dashboard's tabs, on a phone. It is built from the cards that actually rendered,
  // so every chip has to resolve to an element in this document - a chip that leads nowhere reads as an
  // empty view rather than a missing one - and a click has to move the page, not just change the URL.
  const bar = await page.evaluate(() => {
    const nav = document.querySelector('nav.tabs');
    if (!nav) return { chips: [], missing: ['nav.tabs'] };
    const chips = Array.from(nav.querySelectorAll('a')).map((a) => ({
      href: a.getAttribute('href') || '',
      label: (a.textContent || '').trim(),
      sticky: getComputedStyle(nav).position
    }));
    const missing = chips.filter((chip) => !document.querySelector(chip.href)).map((chip) => chip.href);
    return { chips, missing, sticky: chips[0] ? chips[0].sticky : '' };
  });
  check(bar.chips.length >= 3, 'the page carries a bar of section chips', 'chips=' + bar.chips.length + ' ' + bar.chips.map((c) => c.label).join(' | '));
  check(bar.missing.length === 0, 'every chip points at a card that is on the page', 'missing=' + bar.missing.join(','));
  check(bar.chips.some((chip) => chip.href === '#waiting' && /\d/.test(chip.label)),
    'the waiting chip carries its count', bar.chips.map((c) => c.label).join(' | '));
  const beforeScroll = await page.evaluate(() => window.scrollY);
  await page.click('nav.tabs a[href="#actions"]').catch(() => {});
  await page.waitForTimeout(400);
  const afterScroll = await page.evaluate(() => ({ y: window.scrollY, hash: location.hash }));
  check(afterScroll.hash === '#actions' || afterScroll.y > beforeScroll,
    'a chip moves the page instead of only the address', JSON.stringify({ beforeScroll, afterScroll }));

  // Scrolled down, the bar has to stay under the header rather than slide behind it. Both are sticky at the
  // top of the page, so the bar's offset is the header's height and nothing else - and a bar that hides
  // behind the header is a bar that exists only when the page is already at the top.
  await page.evaluate(() => window.scrollTo(0, 700));
  await page.waitForTimeout(400);
  const stuck = await page.evaluate(() => {
    const nav = document.querySelector('nav.tabs');
    const header = document.querySelector('header.bar');
    if (!nav || !header) return null;
    const bar = nav.getBoundingClientRect();
    const head = header.getBoundingClientRect();
    return { barTop: Math.round(bar.top), headerBottom: Math.round(head.bottom), height: Math.round(bar.height) };
  });
  check(stuck && stuck.barTop >= stuck.headerBottom - 1 && stuck.barTop <= stuck.headerBottom + 12,
    'scrolled down, the bar stays right under the header instead of behind it', JSON.stringify(stuck));

  // A picture of the page as a phone draws it, so the next change to this layout is compared against what
  // it looked like rather than against a memory of it. Written next to the run and uploaded by the job.
  const shot = process.env.MOBILE_SHOT || 'mobile-page.png';
  await page.screenshot({ path: shot.replace(/\.png$/, '-scrolled.png') });
  await page.evaluate(() => {
    window.scrollTo(0, 0);
    const nav = document.querySelector('nav.tabs');
    if (nav) nav.scrollLeft = 0;                    // the chip click above scrolled the bar itself
  });
  await page.waitForTimeout(400);
  await page.screenshot({ path: shot });
  await page.screenshot({ path: shot.replace(/\.png$/, '-full.png'), fullPage: true });
  console.log('ok   the page was photographed :: ' + shot);

  // Registration is asynchronous: give it a moment before calling it missing.
  let workers = 0;
  for (let i = 0; i < 20; i++) {
    workers = await page.evaluate(() => navigator.serviceWorker.getRegistrations().then((r) => r.length));
    if (workers >= 1) break;
    await page.waitForTimeout(500);
  }
  const swError = await page.evaluate(() => window.__swError || '');
  check(workers >= 1, 'a service worker is registered, which is what makes the install prompt appear',
    'registrations=' + workers + (swError ? ' error=' + swError : ''));

  const caches = await page.evaluate(() => (window.caches ? caches.keys().then((k) => k.length) : 0));
  check(caches === 0, 'the worker cached nothing', String(caches));

  // Reload: the key has to survive, which means it really lives in IndexedDB and not in a variable.
  await page.reload({ waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => {
    const element = document.getElementById('key-state');
    return element && /holds a signing key|could not|did not accept/.test(element.textContent || '');
  }, { timeout: 15000 });
  const afterReload = await page.textContent('#key-state');
  check(/holds a signing key/.test(afterReload || ''), 'the key survives a reload', afterReload);

  // The waiting request is on the page with the id and nonce the script signs over.
  const approve = page.locator(`button[data-decision="approve"][data-id="${asked[1]}"]`);
  check(await approve.count() === 1, 'the waiting request is on the page with an Approve button');

  // What the row says: a sentence about what is going to happen to the machine, in the language the
  // owner reads first - not the tool's name and a full path. This is checked in a real browser because
  // the sentence is the part a person actually reads before pressing a button.
  const row = await page.evaluate((id) => {
    const button = document.querySelector(`button[data-decision="approve"][data-id="${id}"]`);
    const cell = button && button.closest('[data-request]');
    return cell ? cell.innerText : '';
  }, asked[1]);
  check(/[\u0600-\u06FF]/.test(row), 'the waiting request is explained in Arabic, not in a tool name', row.slice(0, 160));
  check(!row.includes('filesystem.write_text'), 'the tool name is not what the owner reads', row.slice(0, 160));
  check(!row.includes(target), 'the full path is not on the page', row.slice(0, 200));
  check(row.includes(target.split(/[\\/]/).pop()), 'the file is named, without its directory', row.slice(0, 160));

  await approve.first().click();

  // Success reloads the page and the request is no longer waiting, so the button disappears. Anything
  // else means the answer did not land, and the page says why in the key-state line.
  let answered = true;
  try {
    await page.waitForFunction(
      () => document.querySelectorAll('button[data-decision="approve"]').length === 0,
      { timeout: 15000 });
  } catch { answered = false; }
  const stateText = await page.textContent('body');
  check(answered, 'the bridge accepted the signed answer',
    answered ? '' : stateText.slice(0, 400));

  // What the phone is allowed to read, whatever it shows: no full path and no token-shaped string. The
  // page is sealed in transit since 1.3.0, which protects the wire; this protects the screen.
  const shown = await page.textContent('body');
  check(!/[A-Za-z]:\\/.test(shown || ''), 'no Windows path is shown on the phone', (shown || '').slice(0, 200));
  check(!/\/(home|tmp|users)\/[^\s]+/i.test(shown || ''), 'no unix path is shown on the phone', (shown || '').slice(0, 200));
  check(!/[A-Fa-f0-9]{32,}/.test(shown || ''), 'no token-shaped string is shown on the phone', (shown || '').slice(0, 200));

  // The journal is the authority on whether the request was answered, not the page.
  const waiting = await (await fetch(baseUrl + '/admin/confirmations', { headers: admin })).json();
  const stillWaiting = JSON.stringify(waiting).includes(asked[1]);
  check(!stillWaiting, 'the request is no longer waiting after the answer', JSON.stringify(waiting).slice(0, 300));

  // Deny, and the caller has to be told: a session left waiting on an answer that is never coming is
  // the same defect as a silent failure.
  const secondTarget = target + '.denied.txt';
  const denyAsk = await fetch(baseUrl + '/tools/call', {
    method: 'POST',
    headers: bearer,
    body: JSON.stringify({ tool: 'filesystem.write_text', arguments: { path: secondTarget, content: 'should never be written\n' } })
  });
  const denyText = await denyAsk.text();
  const denyId = /owner confirmation required: ([0-9a-f]{8})/.exec(denyText);
  check(!!denyId, 'a second write is held as its own request', denyText.slice(0, 200));

  if (denyId) {
    await page.reload({ waitUntil: 'domcontentloaded' });
    const denyButton = page.locator(`button[data-decision="deny"][data-id="${denyId[1]}"]`);
    // The page is redrawn from a sealed payload every few seconds, so a new request shows up on a tick
    // rather than instantly. Waiting for the button is the check; counting it immediately was measuring
    // the refresh interval.
    try {
      await denyButton.waitFor({ state: 'visible', timeout: 15000 });
    } catch { /* the check below reports it */ }
    check(await denyButton.count() === 1, 'the second request offers a Deny button');
    await denyButton.first().click();
    try {
      await page.waitForFunction(
        (id) => document.querySelectorAll(`button[data-decision][data-id="${id}"]`).length === 0,
        denyId[1], { timeout: 15000 });
    } catch { /* the check below is the authority */ }

    const afterDeny = await fetch(baseUrl + '/tools/call', {
      method: 'POST',
      headers: bearer,
      body: JSON.stringify({ tool: 'filesystem.write_text', arguments: { path: secondTarget, content: 'should never be written\n' } })
    });
    const afterDenyText = await afterDeny.text();
    check(/the owner declined this call/.test(afterDenyText),
      'the session is told the owner declined, instead of being asked again', afterDenyText.slice(0, 300));
  }

  // And the same call now runs, which is the only proof that the approval was real.
  // And the same call now runs, which is the only proof that the approval was real.
  const second = await askWrite();
  const ran = second.status === 200 && !/owner confirmation required/.test(second.text) && !/authorization\.denied/.test(second.text);
  check(ran, 'the same call runs after the phone approved it', second.text.slice(0, 300));

  if (!ran) {
    // When this check fails, the answer is in the journal: who the guard thought was calling, what it
    // decided and why. Printing the two bodies side by side is what turns "denied" into a reason.
    console.log('  first call body:  ' + first.text.slice(0, 300));
    console.log('  second call body: ' + second.text.slice(0, 300));
    const log = await fetch(baseUrl + '/admin/log?limit=40', { headers: admin });
    const rows = await log.json();
    for (const row of rows) {
      if (/authorization|confirmation/.test(row.action || '')) {
        console.log('  journal: ' + JSON.stringify(row));
      }
    }
  }
  // The composer: an instruction from the phone becomes work on the machine, and the answer comes back.
  // This is the point of the phase, and a unit test cannot prove a form posts, a queue is claimed once and
  // the answer lands on the page the phone is holding.
  try {
    await page.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => (document.getElementById('app')?.textContent || '').length > 40, { timeout: 15000 }).catch(() => {});
    const composer = page.locator('textarea[name="text"]');
    check(await composer.count() === 1, 'the phone offers a box to ask the computer for something');

    // The Telegram link beside Send. Built in one evaluate so a redraw cannot land between typing and reading
    // it - the point of the check is what the link says, not how many milliseconds it survives.
    const emptyLink = await page.evaluate(() => {
      const link = document.getElementById('send-telegram');
      return link ? link.hidden : 'no link at all';
    });
    check(emptyLink === true, 'the Telegram button is not there while the box is empty', String(emptyLink));

    const typed = 'راجع البريد\nوابعتلي ملخص ✅';
    const built = await page.evaluate((text) => {
      const box = document.querySelector('#commands textarea[name="text"]');
      const link = document.getElementById('send-telegram');
      if (!box || !link) { return { missing: true }; }
      box.value = text;
      box.dispatchEvent(new Event('input', { bubbles: true }));
      const href = link.getAttribute('href') || '';
      let url = null;
      try { url = new URL(href); } catch { /* reported below */ }
      return {
        hidden: link.hidden,
        href,
        host: url ? url.host : null,
        path: url ? url.pathname : null,
        text: url ? url.searchParams.get('text') : null,
        params: url ? Array.from(url.searchParams.keys()) : []
      };
    }, typed);
    check(built.hidden === false, 'typing makes the Telegram button appear', JSON.stringify(built).slice(0, 200));
    check(built.host === 't.me' && built.path === '/instinct_telegram_bot',
      'the button is a link to the agent bot and nothing else', (built.href || '').slice(0, 120));
    check(built.text === typed,
      'the link carries exactly what was typed - Arabic, an emoji and the line break',
      JSON.stringify(built.text));
    check(built.params.length === 1 && built.params[0] === 'text',
      'the link carries the message alone: no token, no session, no key', JSON.stringify(built.params));

    // Arabic costs six characters in a URL for every one it types, so a long message has to be cut. The cut
    // has to be honest: a stated number of characters kept, and the queue keeps all of it.
    const long = await page.evaluate((text) => {
      const box = document.querySelector('#commands textarea[name="text"]');
      const link = document.getElementById('send-telegram');
      box.value = text;
      box.dispatchEvent(new Event('input', { bubbles: true }));
      const url = new URL(link.getAttribute('href') || 'https://t.me/x');
      return {
        encoded: (url.searchParams.get('text') || '').length,
        text: url.searchParams.get('text') || '',
        note: (document.getElementById('send-telegram-note')?.textContent || '')
      };
    }, 'ب'.repeat(900));
    check(long.text.endsWith('…') && long.encoded < 3600,
      'a message too long for a URL is cut, not mangled', long.encoded + ' chars: ' + long.text.slice(-12));
    check(/first \d+ characters/.test(long.note), 'the page says how much of a long message Telegram takes', long.note);

    const cleared = await page.evaluate(() => {
      const box = document.querySelector('#commands textarea[name="text"]');
      const link = document.getElementById('send-telegram');
      box.value = '';
      box.dispatchEvent(new Event('input', { bubbles: true }));
      return link.hidden;
    });
    check(cleared === true, 'clearing the box takes the button away again');

    await composer.fill('how much space is left on C:');
    await page.locator('form[action="/m/command"] button[type="submit"]').click();
    await page.waitForLoadState('domcontentloaded');
    await page.waitForFunction(() => /how much space is left on C:/.test(document.body.innerText), { timeout: 15000 }).catch(() => {});
    const asked = await page.textContent('body');
    check(/how much space is left on C:/.test(asked || '') && /waiting for the agent/.test(asked || ''),
      'the instruction is on the page, waiting for the agent', (asked || '').slice(0, 300));

    // What is still waiting, said as a number at the top of the list and in the dashboard's own state - the
    // owner should not have to read the list to find out whether anything of his is unanswered.
    const counted = await page.textContent('#waiting-count').catch(() => '');
    check(/1 instruction is still waiting for the agent/.test(counted || ''),
      'the page counts what is still waiting', counted || '(no counter)');
    const dashboard = await adminGet('/admin/mobile');
    check((dashboard.body?.commandsWaiting ?? 0) >= 1,
      'the dashboard is told how many instructions are waiting', JSON.stringify(dashboard.body?.commandsWaiting));

    // The toast is raised by the machine, not the page, so this is the one place the Windows run can prove
    // the attempt happened. The outcome is printed either way: "shown" on a machine that takes
    // notifications, "not shown" with the reason - which is the difference between a silent queue and a
    // queue that says why it stayed silent.
    // It runs off the request and starts a shell, which on a cold machine takes a few seconds - so the row is
    // waited for rather than assumed, and the wait is bounded.
    let toastRow = null;
    for (let attempt = 0; attempt < 12 && !toastRow; attempt++) {
      await page.waitForTimeout(2000);
      const journal = await (await fetch(baseUrl + '/admin/log?limit=80', { headers: admin })).json().catch(() => []);
      toastRow = (journal || []).find((row) => row.action === 'mobile.toast');
    }
    console.log('  toast: ' + JSON.stringify(toastRow || '(no row)'));
    check(!!toastRow, 'a new instruction tries to raise a Windows toast and the journal records the result',
      JSON.stringify(toastRow || null).slice(0, 200));

    const listed = await fetch(baseUrl + '/tools/call', { method: 'POST', headers: bearer,
      body: JSON.stringify({ tool: 'commands.list', arguments: {} }) });
    const listedText = await listed.text();
    check(/how much space is left on C:/.test(listedText), 'the agent can see the waiting instruction', listedText.slice(0, 300));

    const claimed = await fetch(baseUrl + '/tools/call', { method: 'POST', headers: bearer,
      body: JSON.stringify({ tool: 'commands.claim', arguments: { by: 'the browser run' } }) });
    const claimedText = await claimed.text();
    const idMatch = claimedText.match(/cmd-[0-9a-f]{6,}/);
    check(!!idMatch, 'the agent can claim it once', claimedText.slice(0, 300));

    const again = await fetch(baseUrl + '/tools/call', { method: 'POST', headers: bearer,
      body: JSON.stringify({ tool: 'commands.claim', arguments: { by: 'the browser run' } }) });
    const againText = await again.text();
    check(/no command was waiting/.test(againText), 'a claimed instruction is not handed out twice', againText.slice(0, 300));

    if (idMatch) {
      const done = await fetch(baseUrl + '/tools/call', { method: 'POST', headers: bearer,
        body: JSON.stringify({ tool: 'commands.complete', arguments: { id: idMatch[0], ok: true, result: 'C: has 84 GB free', by: 'the browser run' } }) });
      const doneText = await done.text();
      check(/completed/.test(doneText), 'the answer is written back to the phone', doneText.slice(0, 300));
      await page.reload({ waitUntil: 'domcontentloaded' });
      await page.waitForFunction(() => /84 GB free/.test(document.body.innerText), { timeout: 15000 }).catch(() => {});
      const after = await page.textContent('body');
      check(/84 GB free/.test(after || '') && /done/.test(after || ''),
        'the phone shows the answer on the page it is holding', (after || '').slice(0, 300));
    }
  } catch (error) {
    check(false, 'the composer round trip ran to the end', String(error).slice(0, 300));
  }

  // A file from the phone: it lands in the inbox, and the page shows it back. This is the owner sending
  // himself something, so what matters is that the bytes arrive whole, under a name the inbox accepts, and
  // that nothing about it is opened or run.
  try {
    await page.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
    await page.waitForSelector('#files', { timeout: 15000 });
    const stamp = Date.now();
    const fileName = 'from-the-phone-' + stamp + '.txt';
    await page.setInputFiles('input[type=file][name=file]', {
      name: fileName,
      mimeType: 'text/plain',
      buffer: Buffer.from('sent from the phone\n')
    });
    await page.locator('form[action="/m/upload"] button[type="submit"]').click();
    await page.waitForLoadState('domcontentloaded');
    await page.waitForFunction((name) => document.body.innerText.includes(name), fileName, { timeout: 15000 }).catch(() => {});
    const afterUpload = await page.textContent('body');
    check((afterUpload || '').includes(fileName), 'the file the phone sent is in the inbox', (afterUpload || '').slice(0, 300));

    // The inbox refuses a name that is really a program, and says why instead of taking it.
    await page.setInputFiles('input[type=file][name=file]', {
      name: 'payload.exe',
      mimeType: 'application/octet-stream',
      buffer: Buffer.from('MZ')
    });
    await page.locator('form[action="/m/upload"] button[type="submit"]').click();
    await page.waitForLoadState('domcontentloaded');
    const refusal = await page.textContent('body');
    check(/does not accept \.exe/.test(refusal || ''), 'the inbox refuses an executable by name', (refusal || '').slice(0, 200));
  } catch (error) {
    check(false, 'the file upload ran to the end', String(error).slice(0, 300));
  }

  // Notifications are a press, not something that happens to a person on their first visit. Whether a push
  // actually arrives depends on a push service this runner does not have; what can be checked here is that
  // the page offers the switch and says what state it is in.
  try {
    await page.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
    // The card, not the button: a browser that has already answered the permission question hides the
    // button, and waiting for a hidden element is a test that fails on correct behaviour.
    await page.waitForSelector('#notifications', { timeout: 15000 });
    const notifyLine = (await page.textContent('#notify-state')) || '';
    check(/Off|On\./.test(notifyLine), 'the phone says whether it will be woken', notifyLine.slice(0, 120));
    check(await page.locator('#notify-on').count() === 1, 'turning notifications on is a button, not a surprise');
  } catch (error) {
    check(false, 'the notifications switch is on the page', String(error).slice(0, 200));
  }

  // The failure he photographed: the page over a public tunnel sat on its skeleton for ever. A tunnel in
  // front of a bridge answers a browser with its own warning page, and either the script or the data comes
  // back as HTML. Both are reproduced here by intercepting the request, and both have to end in a sentence
  // on the phone instead of a skeleton with nothing to read.
  try {
    const state = await context.storageState();

    const noScript = await browser.newContext({ viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, storageState: state, ignoreHTTPSErrors: true });
    const noScriptPage = await noScript.newPage();
    try {
      await noScript.route('**/m/app.js', (route) => route.fulfill({
        status: 200, contentType: 'text/html', body: '<html><body>tunnel warning</body></html>'
      }));
      await noScriptPage.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
      await noScriptPage.waitForFunction(() => /did not finish loading/i.test(document.body.innerText), { timeout: 12000 }).catch(() => {});
      const said = await noScriptPage.textContent('body');
      check(/did not finish loading/i.test(said || ''), 'a page whose script never arrived says so instead of spinning', (said || '').slice(0, 200));
    } finally { await noScript.close(); }

    // The one that actually bites: the state-key registration comes back as a warning page. Without the
    // skip header every later call is 409 and the page can never fill in - which is the skeleton he saw.
    const noKey = await browser.newContext({ viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, storageState: state, ignoreHTTPSErrors: true });
    const noKeyPage = await noKey.newPage();
    try {
      await noKey.route('**/m/statekey', (route) => route.fulfill({
        status: 200, contentType: 'text/html', body: '<html><body>tunnel warning</body></html>'
      }));
      await noKeyPage.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
      await noKeyPage.waitForFunction(
        () => /did not load|web page instead of the bridge|did not finish loading/i.test(document.body.innerText),
        { timeout: 12000 }).catch(() => {});
      const said = await noKeyPage.textContent('body');
      check(/did not load|web page instead of the bridge|did not finish loading/i.test(said || ''),
        'a blocked key registration ends in a sentence, not a skeleton', (said || '').slice(0, 200));
    } finally { await noKey.close(); }

    const noData = await browser.newContext({ viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, storageState: state, ignoreHTTPSErrors: true });
    const noDataPage = await noData.newPage();
    try {
      await noData.route('**/m/state.json', (route) => route.fulfill({
        status: 200, contentType: 'text/html', body: '<html><body>tunnel warning</body></html>'
      }));
      await noDataPage.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
      await noDataPage.waitForFunction(() => /web page instead of the bridge/i.test(document.body.innerText), { timeout: 12000 }).catch(() => {});
      const said = await noDataPage.textContent('body');
      check(/web page instead of the bridge/i.test(said || ''), 'a data call answered with a web page says so instead of spinning', (said || '').slice(0, 200));
    } finally { await noData.close(); }
  } catch (error) {
    check(false, 'the tunnel-interception checks ran to the end', String(error).slice(0, 300));
  }

  // Every call the page makes carries the tunnel skip header, so a free-tier tunnel cannot answer one of
  // them with its warning page. This is a source assertion on the served script, which is the only place
  // the guarantee can be seen without a tunnel.
  {
    // The script rides in the document now, so it is read from the page the phone is holding.
    const script = await page.content();
    const calls = (script.match(/window\.fetch\(|\bask\(/g) || []).length;
    const withHeader = (script.match(/ngrok-skip-browser-warning/g) || []).length;
    check(calls > 0 && withHeader >= 1, 'the page sends the tunnel skip header on its calls', 'calls=' + calls + ' header=' + withHeader);
    check(!/window\.fetch\('\/m\/(state|key|approve|push)/.test(script),
      'no data call bypasses the helper', script.slice(0, 0));
  }

  // The QR path: the same code, but the link carries it in the fragment instead of the path, so no
  // server ever sees it. A fresh browser with no cookie, exactly like a phone that just scanned.
  const scanned = await adminPost('/admin/mobile/pairing', {});
  const scanCode = scanned.body?.pairingCode;
  check(!!scanCode, 'the bridge minted a code for the QR path', JSON.stringify(scanned.body).slice(0, 200));
  if (scanCode) {
    const freshContext = await browser.newContext({ viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, ignoreHTTPSErrors: true });
    const scanPage = await freshContext.newPage();
    try {
      // The address a QR would carry, followed exactly: the fragment never leaves this browser.
      await scanPage.goto(baseUrl + '/m/pair#p=' + encodeURIComponent(scanCode), { waitUntil: 'domcontentloaded' });
      await scanPage.waitForURL((url) => url.pathname === '/m', { timeout: 15000 }).catch(() => {});
      const landed = scanPage.url();
      check(new URL(landed).pathname === '/m', 'scanning the code pairs the phone and lands on the page', landed);
      check(!landed.includes('#') && !landed.includes(scanCode),
        'the code is gone from the address bar once it has been read', landed);

      // And the session is real: the page renders as a paired phone, not the "open the pairing code" text.
      // It renders after the shell decrypts its payload, so this waits for the drawn page rather than
      // reading the shell's placeholder.
      try {
        await scanPage.waitForFunction(
          () => {
            const app = document.getElementById('app');
            return app && app.textContent && app.textContent.length > 40 && !/opening\.\.\./.test(app.textContent);
          },
          { timeout: 15000 });
      } catch { /* the check below is the authority */ }
      const body = await scanPage.textContent('body');
      check(/read and answer/.test(body || '') && !/Open the pairing code/.test(body || ''),
        'the scanned phone gets a real session', (body || '').slice(0, 200));
    } finally {
      await freshContext.close();
    }
  }

  // Opening the pair link must not spend the code: Chrome prefetches a URL pasted into the address bar, and
  // a prefetch used to eat it, so pressing Enter landed on "that code has expired". A GET renders the
  // confirm page and runs no script in a prefetch; the POST spends it.
  {
    const minted = await adminPost('/admin/mobile/pairing', {});
    const linkCode = minted.body?.pairingCode;
    check(!!linkCode, 'the bridge minted a code for the link path', JSON.stringify(minted.body).slice(0, 160));
    if (linkCode) {
      const link = baseUrl + '/m/pair/' + encodeURIComponent(linkCode);
      const first = await fetch(link, { redirect: 'manual' });
      const firstBody = await first.text();
      check(first.status === 200 && /data-code/.test(firstBody),
        'opening the link renders the confirm page instead of spending the code', String(first.status));
      // The prefetch did not spend it: the code is still good, which is the whole point.
      const second = await fetch(link, { redirect: 'manual' });
      check(second.status === 200, 'a second fetch of the same link still works, because nothing was spent', String(second.status));

      const linkContext = await browser.newContext({ viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, ignoreHTTPSErrors: true });
      const linkPage = await linkContext.newPage();
      try {
        await linkPage.goto(link, { waitUntil: 'domcontentloaded' });
        await linkPage.waitForURL((url) => url.pathname === '/m', { timeout: 15000 }).catch(() => {});
        check(new URL(linkPage.url()).pathname === '/m', 'the page itself spends the code and lands on the bridge', linkPage.url());
      } finally { await linkContext.close(); }

      const again = await fetch(link, { redirect: 'manual' });
      check(again.status === 401, 'once it is really used, the link is spent', String(again.status));
      const spentBody = await again.text();
      check(/Create pairing code/.test(spentBody) && /Pairing &amp; Access|Pairing & Access/.test(spentBody),
        'the spent page says where to get a new code instead of a dead end', spentBody.slice(0, 160));
    }
  }

  // The local network: the path a phone on the same WiFi takes, with no tunnel and no third party in it.
  // This is the one the owner is told to use, so it is the one that has to be proved in a browser - the
  // listener, the address the bridge hands out, the pairing flow on that address, and the fact that the
  // port answers the phone page and nothing else.
  {
    const status = await adminGet('/admin/mobile');
    const lanOrigin = status.body?.lanOrigin || '';
    const lanPageUrl = status.body?.lanPageUrl || '';
    const lanPort = status.body?.lanPort || 0;
    const origin = lanOrigin || (status.body?.pageUrl || '').replace(/\/m$/, '') || ('https://127.0.0.1:' + lanPort);
    const pageUrl = lanPageUrl || (origin + '/m');
    // https, because the page needs a secure origin for its own crypto and its cookies. The certificate is
    // this machine's own, so every request here is made the way a phone that has tapped through does.
    check(!!lanOrigin && /^https:\/\/(10\.|192\.168\.|172\.(1[6-9]|2[0-9]|3[01])\.)/.test(lanOrigin),
      'the bridge hands out a private https address on the local network', lanOrigin || '(none)');
    check(lanPageUrl.endsWith('/m'), 'the address it hands out is the page itself', lanPageUrl || '(none)');

    // The port answers the phone page and nothing else: no admin API, no MCP endpoint, no setup document.
    // /install.md is the one path on this port meant for a client rather than a phone, and it is checked
    // below by reading it. Everything else here stays refused.
    for (const path of ['/admin/mobile', '/mcp', '/health', '/pair']) {
      const refused = await fetch(origin + path, { redirect: 'manual' });
      check(refused.status === 404, 'the local-network port refuses ' + path, String(refused.status));
    }

    // The setup document an agent on this network reads before it has a token. It is the one path on this
    // port that is meant for a client rather than a phone, and it has to state the address it is on: an
    // agent told to configure itself against a public address it does not need cannot connect.
    const document = await fetch(origin + '/install.md');
    const documentText = await document.text();
    check(document.status === 200
        && /text\/markdown/.test(document.headers.get('content-type') || '')
        && documentText.includes('origin: ' + origin)
        && documentText.includes('/mcp'),
      'the setup document is served on the local-network address and states that address',
      String(document.status) + ' ' + (documentText.slice(0, 120) || '(empty)'));

    // The handoff line, which is the thing the owner actually does: mint a client code on the bridge, open
    // the page he already has, and copy one line out of it. The page shows it only while the code is alive,
    // and only on this door - never through the tunnel.
    {
      const mintedForPage = await adminPost('/admin/pairing', {});
      const clientCode = mintedForPage.body?.code || '';
      const handoffContext = await browser.newContext({
        viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, ignoreHTTPSErrors: true,
        permissions: ['clipboard-read', 'clipboard-write']
      });
      const handoffPage = await handoffContext.newPage();
      try {
        // The page needs a session of its own: pair it the same way a phone would.
        const code = (await adminPost('/admin/mobile/pairing', {})).body?.pairingCode || '';
        if (code) {
          await handoffPage.goto(origin + '/m/pair/' + encodeURIComponent(code), { waitUntil: 'domcontentloaded' });
          await handoffPage.waitForURL((url) => url.pathname === '/m', { timeout: 15000 }).catch(() => {});
          await keyStateOf(handoffPage, 15000);
          const line = ((await handoffPage.textContent('#handoff-line').catch(() => '')) || '').trim();
          check(line.includes(origin + '/install.md') && line.includes(clientCode),
            'the page hands over one line: the document on this address and a live client code',
            line || '(no handoff card)');

          await handoffPage.click('#copy-handoff').catch(() => {});
          const copied = await handoffPage.evaluate(() => navigator.clipboard.readText()).catch(() => '');
          check(copied.includes(origin + '/install.md') && copied.includes(clientCode),
            'the copy button puts that whole line on the clipboard', String(copied).slice(0, 120));
        }
      } finally { await handoffContext.close(); }
    }

    // A phone-shaped browser on that address, pairing the way a phone would: the code in the link, then
    // the page it lands on.
    const lanContext = await browser.newContext({
      viewport: { width: 360, height: 740 }, isMobile: true, hasTouch: true, ignoreHTTPSErrors: true
    });
    const lanPage = await lanContext.newPage();
    try {
      const minted = await adminPost('/admin/mobile/pairing', {});
      const code = minted.body?.pairingCode;
      check(!!code, 'the bridge minted a code for the local-network pass', JSON.stringify(minted.body).slice(0, 120));
      if (code) {
        await lanPage.goto(origin + '/m/pair/' + encodeURIComponent(code), { waitUntil: 'domcontentloaded' });
        await lanPage.waitForURL((url) => url.pathname === '/m', { timeout: 15000 }).catch(() => {});
        const landed = lanPage.url();
        const body = (await lanPage.textContent('body')) || '';
        check(new URL(landed).pathname === '/m' && new URL(landed).port === String(lanPort),
          'a phone on the local network pairs and lands on the page', landed + ' :: ' + body.replace(/\s+/g, ' ').slice(0, 200));
        const lanKeys = await keyStateOf(lanPage, 15000);
        check(lanKeys.ok && /holds a signing key/.test(lanKeys.text),
          'the same browser generates its key and the bridge accepts it over the local network',
          lanKeys.why || lanKeys.text);
        // #app, not body: the body carries the watchdog's own source, which contains the sentence
        // "did not finish loading", so a check against the body failed on a page that had drawn perfectly.
        const rendered = (await lanPage.textContent('#app')) || '';
        check(!/did not load/.test(rendered) && !/not paired yet/.test(rendered) && /Ask the computer/.test(rendered),
          'the page fills in on the local-network address instead of a skeleton', rendered.replace(/\s+/g, ' ').slice(0, 200));
      }
    } finally { await lanContext.close(); }
  }

  // A scanned code is spent the moment it is used: the same link again must not pair a second phone.
  if (scanCode) {
    const reuse = await fetch(baseUrl + '/m/pair', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code: scanCode })
    });
    check(reuse.status === 401, 'a used code cannot pair a second phone', String(reuse.status));
  }

  // The cap on what the phone can push: 25 instructions waiting at once, and the 26th refused with the sentence the
  // owner approved - on the page, as a sentence, with nothing silently dropped. It is driven here rather than only in a
  // unit test because the refusal is something he reads on his phone, and a store test cannot prove the page prints it.
  {
    await page.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => !!document.querySelector('textarea[name="text"]'), { timeout: 15000 }).catch(() => {});

    // Fill the queue through the same route the composer posts to, until the route itself refuses. The count comes from
    // the route's own answer rather than from arithmetic on the dashboard's number, which counts what is open and not
    // only what is waiting - the first version of this check filled 11 and believed it had filled 25.
    const filled = await page.evaluate(async () => {
      for (let index = 0; index < 40; index++) {
        const form = new FormData();
        form.set('text', 'note ' + (index + 1) + ' from the cap check');
        const response = await fetch('/m/command', { method: 'POST', body: form, credentials: 'same-origin' });
        const body = await response.text();
        if (response.status === 429) { return { sent: index + 1, status: response.status, body: body }; }
      }
      return { sent: 40, status: 200, body: 'the queue never refused' };
    });
    // How many sends it took depends on what the earlier checks left waiting, so the count is asserted below, against
    // the dashboard, rather than here against a number this check would have to guess.
    check(filled.status === 429 && filled.sent <= 26,
      'the queue refuses once it is full rather than growing', JSON.stringify(filled).slice(0, 240));

    const atCap = await adminGet('/admin/mobile');
    check((atCap.body?.commandsWaiting ?? 0) === 25,
      'the dashboard reports exactly the cap, no more and no less', JSON.stringify(atCap.body?.commandsWaiting));

    // The refusal as the owner meets it: the real form, on the real page, with something typed in it.
    await page.goto(baseUrl + '/m', { waitUntil: 'domcontentloaded' });
    await page.waitForFunction(() => !!document.querySelector('textarea[name="text"]'), { timeout: 15000 }).catch(() => {});
    const refusedDraft = 'the one that does not fit';
    const composer = page.locator('textarea[name="text"]');
    await composer.fill(refusedDraft);
    const [answered] = await Promise.all([
      page.waitForResponse((response) => response.url().includes('/m/command'), { timeout: 15000 }).catch(() => null),
      page.locator('form[action="/m/command"] button[type="submit"]').click()
    ]);
    await page.waitForFunction(() => {
      const note = document.getElementById('command-refusal');
      return !!note && note.hidden === false && note.textContent.trim().length > 0;
    }, { timeout: 15000 }).catch(() => {});

    const kept = await page.evaluate(() => ({
      url: location.pathname,
      note: (document.getElementById('command-refusal')?.textContent || '').trim(),
      draft: document.querySelector('#commands textarea[name="text"]')?.value ?? null
    }));
    check(answered?.status() === 429
      && /25 are already waiting for the agent; answer one and this box will take another\./.test(kept.note),
      'the twenty-sixth instruction is refused with the sentence, not dropped and not a 500',
      (answered?.status() ?? 'no response') + ' :: ' + kept.note.slice(0, 200));
    check(kept.url === '/m' && kept.draft === refusedDraft,
      'a refused instruction keeps what he typed, in the box, with the sentence beside it',
      JSON.stringify(kept).slice(0, 240));

    const after = await adminGet('/admin/mobile');
    check((after.body?.commandsWaiting ?? 0) === 25,
      'the refused instruction is not in the queue, and nothing already waiting was lost',
      JSON.stringify(after.body?.commandsWaiting));
  }


  // What the dashboard and the phone see while the core is restarting. The tunnel client is the core's child, so a core
  // that is not answering is not running a tunnel - and the phone must not be offered a public address nobody can vouch
  // for. The core is killed here on purpose, at the very end of the run, because nothing after this can use it.
  {
    const whileAnswering = await adminGet('/admin/mobile');
    check(whileAnswering.status === 200 && whileAnswering.body?.tunnelUnconfirmed !== true,
      'while the core answers, the phone status is built from its answer',
      JSON.stringify(whileAnswering.body?.tunnelUnconfirmed));

    let killed = true;
    try { execSync('taskkill /IM bridge-core.exe /F', { stdio: 'ignore' }); } catch { killed = false; }

    let unconfirmed = null;
    for (let attempt = 0; attempt < 60 && killed; attempt++) {
      await new Promise((resolve) => setTimeout(resolve, 250));
      const status = await adminGet('/admin/mobile');
      if (status.body?.tunnelUnconfirmed === true) { unconfirmed = status.body; break; }
    }
    check(killed && unconfirmed !== null && unconfirmed.tunnelOrigin === null,
      'with the core gone, the phone page is built without a tunnel address it cannot vouch for',
      (killed ? '' : 'the core could not be stopped :: ') + JSON.stringify(unconfirmed?.tunnelOrigin ?? null));

    // Nothing goes blank and nothing claims to be fine. Each surface that cannot reach the core has to answer with a
    // sentence a person can act on, or with what its own store really holds - never an empty page and never a 200 that
    // says everything is well.
    // Fetched from the paired browser, not with the admin token: /m answers a paired phone, and an unpaired request gets
    // the pairing sentence instead - which is honest, but it is not the case this check is about.
    const pageNow = await page.evaluate(async () => {
      const response = await fetch('/m', { credentials: 'same-origin' });
      return { status: response.status, text: (await response.text()).slice(0, 400) };
    });
    check(pageNow.status === 503 && /core is not answering|core is not/i.test(pageNow.text),
      'with the core gone the phone page answers with a sentence rather than a blank page',
      pageNow.status + ' :: ' + pageNow.text.replace(/\s+/g, ' ').slice(0, 160));

    const confirmationsNow = await adminGet('/admin/confirmations');
    check(confirmationsNow.status === 200 && Array.isArray(confirmationsNow.body?.waiting),
      'the confirmations card still reads its own store, so it neither goes blank nor claims nothing is waiting',
      confirmationsNow.status + ' :: ' + JSON.stringify(confirmationsNow.body?.waiting ?? null).slice(0, 120));

    const tasksNow = await adminGet('/admin/tasks');
    check(tasksNow.status === 200 && Array.isArray(tasksNow.body),
      'the tasks card reads the database it always read', String(tasksNow.status));

    const tunnelNow = await adminGet('/admin/tunnel');
    // The key is looked up rather than spelled: this route answers in the dashboard's own field names, and which case
    // they arrive in is the serializer's business, not this check's.
    const errorKey = Object.keys(tunnelNow.body || {}).find((name) => name.toLowerCase() === 'corestateerror');
    const coreStateError = errorKey ? tunnelNow.body[errorKey] : null;
    check(typeof coreStateError === 'string' && /core|not answering|state/i.test(coreStateError),
      'the dashboard says the tunnel state can no longer be vouched for, instead of claiming it is down',
      JSON.stringify(coreStateError ?? null));
  }

} finally {
  await browser.close();
}

console.log(failures === 0 ? 'mobile browser test: all checks passed' : 'mobile browser test: ' + failures + ' check(s) failed');
process.exit(failures === 0 ? 0 : 1);
