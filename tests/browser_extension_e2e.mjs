// A real browser, driven by the bridge, on a page this script serves.
//
// The unit tests prove the tools' shape and the pipe's framing. Only a real Chromium proves the parts that live
// in a browser: that the native host is found from the registry, that the extension's worker connects to it, and
// that a click the bridge asks for lands on a page and changes it.
//
// Usage: node tests/browser_extension_e2e.mjs <baseUrl> <extensionPath>
//   baseUrl       http://127.0.0.1:8799  (the bridge, admin API on)
//   extensionPath the browser-extension folder Chrome is told to load

import { createServer } from 'node:http';
import { chromium } from 'playwright';

const [baseUrl, extensionPath] = process.argv.slice(2);
if (!baseUrl || !extensionPath) {
  console.error('usage: node browser_extension_e2e.mjs <baseUrl> <extensionPath>');
  process.exit(2);
}

// A watchdog for the same reason: this script drives a real browser, and a browser can wait forever.
const watchdog = setTimeout(() => {
  console.log('FAIL the run took longer than 8 minutes and was stopped');
  process.exit(1);
}, 8 * 60 * 1000);
watchdog.unref();

let failures = 0;
function check(name, condition, detail) {
  if (condition) {
    console.log(`ok   ${name}`);
  } else {
    failures++;
    console.log(`FAIL ${name}${detail ? ' - ' + detail : ''}`);
  }
}

// The page the agent will drive. Small on purpose: one marker, one button that changes the page, one field.
const page = `<!doctype html><html><head><title>Bridge e2e page</title></head><body>
<nav id="chrome-nav">NAV-JUNK should never be in the readable text</nav>
<main>
<h1 id="marker">BRIDGE-E2E-OK</h1>
<p id="para">A paragraph a person would read.</p>
<button id="go" onclick="document.getElementById('marker').textContent='BRIDGE-E2E-CLICKED'">Change the page</button>
<button id="still">A button that does nothing</button>
<button id="slow" onclick="setTimeout(() => { const d = document.createElement('p'); d.id = 'slow-result'; d.textContent = 'SLOW-ARRIVED'; document.querySelector('main').appendChild(d); }, 700)">Arrive late</button>
<button id="off" disabled>Disabled</button>
<input id="field" />
<div id="echo"></div>
<iframe id="inner" srcdoc="<p id='inside'>INSIDE-THE-FRAME</p><button id='frame-button'>Frame button</button>"></iframe>
</main>
<footer id="chrome-footer">FOOTER-JUNK should never be in the readable text either</footer>
<script>document.getElementById('field').addEventListener('input', (e) => {
  document.getElementById('echo').textContent = 'echo:' + e.target.value;
});
// The page grows after it has finished loading, which is what a wait is for: a tool that reads once reports
// "not found" for a page that was about to have the element.
setTimeout(() => {
  const late = document.createElement('div');
  late.id = 'late';
  late.textContent = 'LATE-ARRIVED';
  document.getElementById('echo').appendChild(late);
}, 900);</script>
</body></html>`;

// A file to download, so the download check has real bytes to compare against what lands on disk.
const FILE_BODY = 'BRIDGE-E2E-DOWNLOAD-0123456789-abcdefghij\n';

const site = createServer((request, response) => {
  if (String(request.url).startsWith('/file.txt')) {
    response.writeHead(200, { 'content-type': 'text/plain; charset=utf-8', 'content-length': Buffer.byteLength(FILE_BODY) });
    response.end(FILE_BODY);
    return;
  }
  response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
  response.end(page);
});
await new Promise((resolve) => site.listen(0, '127.0.0.1', resolve));
const pageUrl = `http://127.0.0.1:${site.address().port}/`;

// ---- the bridge, as a paired client sees it ------------------------------------------------------------
const admin = (path, options = {}) =>
  fetch(`${baseUrl}/admin${path}`, {
    ...options,
    headers: { 'x-bridge-admin-token': process.env.BRIDGE_ADMIN_TOKEN ?? '', ...(options.headers ?? {}) }
  }).then(async (r) => ({ status: r.status, body: await r.json().catch(() => null) }));

const pairing = await admin('/pairing', { method: 'POST' });
if (pairing.status !== 200) {
  console.error('could not mint a pairing code:', JSON.stringify(pairing.body));
  process.exit(1);
}
const paired = await fetch(`${baseUrl}/pair`, {
  method: 'POST',
  headers: { 'content-type': 'application/json' },
  body: JSON.stringify({ code: pairing.body.code, client_name: 'browser e2e' })
}).then((r) => r.json());
if (!paired.access_token) {
  console.error('pairing failed:', JSON.stringify(paired));
  process.exit(1);
}

/** One tool call through the plain HTTP door - the same door an agent without MCP uses. */
async function callTool(tool, args) {
  const response = await fetch(`${baseUrl}/tools/call`, {
    method: 'POST',
    headers: { 'content-type': 'application/json', authorization: `Bearer ${paired.access_token}` },
    body: JSON.stringify({ tool, arguments: args })
  });
  const body = await response.json();
  const text = body?.result?.result?.content?.[0]?.text ?? body?.result?.content?.[0]?.text;
  let parsed = null;
  try { parsed = text ? JSON.parse(text) : null; } catch { /* the sentence is the answer */ }
  return { status: response.status, body, parsed };
}

/** Waits for the extension's hello to reach the bridge. Chrome starts the worker with the browser. */
async function waitForBrowser(seconds) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    const status = await admin('/browser/status');
    if (status.body?.connected) return status.body;
    await new Promise((r) => setTimeout(r, 1000));
  }
  return null;
}

/**
 * A mutating tool asks the owner before it runs, and the owner's yes covers that exact request: the call is
 * refused, the request appears on the owner's side, the owner approves, and the same call then runs. That is the
 * flow the phone and the dashboard both use, so the e2e drives it the same way instead of switching the gate off.
 */
async function callWithApproval(tool, args) {
  const first = await callTool(tool, args);
  const refused = first.parsed?.error?.detail ?? first.parsed?.reason ?? '';
  check(`${tool} was refused until the owner answered`, first.parsed?.ok === false && String(refused).includes('confirmation'),
    JSON.stringify(first.body).slice(0, 300));
  if (first.parsed?.ok === true) return first;

  let entry = null;
  for (let i = 0; i < 40 && entry === null; i++) {
    const waiting = await admin('/confirmations');
    entry = (waiting.body?.waiting ?? []).find((w) => w.tool === tool) ?? null;
    if (entry === null) await new Promise((r) => setTimeout(r, 500));
  }
  check(`${tool} is waiting for the owner, with its target`, entry !== null, 'no confirmation row appeared');
  if (entry === null) return first;

  const answer = await admin(`/confirmations/${entry.id}`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ decision: 'approve' })
  });
  check(`${tool} was approved by the owner`, answer.status === 200, JSON.stringify(answer.body));

  // The same call, now covered by the owner's answer.
  return callTool(tool, args);
}

// ---- the browser --------------------------------------------------------------------------------------
const context = await chromium.launchPersistentContext('', {
  headless: false,
  args: [
    `--disable-extensions-except=${extensionPath}`,
    `--load-extension=${extensionPath}`,
    '--no-first-run',
    '--no-default-browser-check'
  ]
});

/**
 * What Chrome thinks, when the hello does not arrive. Without this a failure says only "no hello", which could be
 * a missing manifest, a key that names another extension, a permission that was never granted, or a host that
 * refuses to start - four different fixes.
 */
async function diagnose() {
  const workers = context.serviceWorkers();
  console.log('service workers: ' + (workers.length ? workers.map((w) => w.url()).join(', ') : 'none'));
  for (const worker of workers) {
    try {
      const info = await worker.evaluate(() => {
        const out = { id: chrome.runtime.id, connectNative: typeof chrome.runtime.connectNative,
          key: (chrome.runtime.getManifest().key ? 'key present' : 'no key') };
        try {
          const port = chrome.runtime.connectNative('com.instinct.bridge');
          out.probe = 'connected';
          port.disconnect();
        } catch (error) {
          out.probeError = String((error && error.message) || error);
        }
        return out;
      });
      console.log('worker: ' + JSON.stringify(info));
    } catch (error) {
      console.log('worker could not be read: ' + String(error));
    }
  }
  const diagnostics = await admin('/browser/status');
  console.log('browser status: ' + JSON.stringify(diagnostics.body));
  const manifest = JSON.parse((await import('node:fs')).readFileSync(`${extensionPath}/manifest.json`, 'utf8'));
  console.log('pinned key: ' + (manifest.key ? 'present' : 'MISSING') + ', allowed origin must be chrome-extension://'
    + process.env.BRIDGE_EXTENSION_ID + '/');
}

// What the folder itself has to be before a browser can use it, checked before anything is started: a popup the
// manifest names and does not exist is a blank box where the explanation should be, and a popup that runs an
// inline script is a popup the extension's own policy refuses to run.
{
  const fs = await import('node:fs');
  const manifest = JSON.parse(fs.readFileSync(`${extensionPath}/manifest.json`, 'utf8'));
  const popup = manifest.action && manifest.action.default_popup;
  check('the manifest names a popup', !!popup, JSON.stringify(manifest.action || null));
  const popupPath = popup ? `${extensionPath}/${popup}` : '';
  check('the popup file exists', !!popupPath && fs.existsSync(popupPath), popupPath);
  if (popupPath && fs.existsSync(popupPath)) {
    const html = fs.readFileSync(popupPath, 'utf8');
    check('the popup has no inline script', !/<script(?![^>]*\bsrc=)/i.test(html), 'an inline script would be blocked by the extension policy');
    check('the popup loads its script from a file', /<script[^>]*\bsrc="[^"]+"/i.test(html), 'no script tag with a src');
    const script = (html.match(/<script[^>]*\bsrc="([^"]+)"/i) || [])[1];
    check('the popup script exists', !!script && fs.existsSync(`${extensionPath}/${script}`), String(script));
  }
  const permissions = manifest.permissions || [];
  check('the extension may keep a status and a retry timer',
    permissions.includes('storage') && permissions.includes('alarms'), JSON.stringify(permissions));
}

try {
  const status = await waitForBrowser(90);
  check('the extension reached the bridge through the native host', status !== null,
    'no hello arrived within 90s: the manifest, the registry key or the worker is wrong');
  if (status === null) {
    await diagnose();
    process.exit(1);
  }
  console.log('extensions: ' + status.extensions.join(', '));

  const opened = await callTool('browser.open', { url: pageUrl, active: true });
  const tabId = opened.parsed?.data?.tabId;
  check('browser.open opened the page', opened.parsed?.ok === true && !!tabId,
    JSON.stringify(opened.body).slice(0, 400));

  // Every later call names the tab the bridge opened. "The tab in front of the person" is the right default for
  // an agent working alongside someone; in a test it is whichever tab Chrome happened to leave focused.
  const read = await callTool('browser.read', { tabId });
  const text = read.parsed?.data?.text ?? '';
  check('browser.read read the page', text.includes('BRIDGE-E2E-OK'), text.slice(0, 200));
  const buttons = (read.parsed?.data?.buttons ?? []).map((b) => b.selector);
  check('browser.read found the button and its selector', buttons.length > 0, JSON.stringify(buttons));

  const clickResult = await callWithApproval('browser.click', { selector: '#go', tabId });
  check('browser.click landed', clickResult.parsed?.ok === true, JSON.stringify(clickResult.body).slice(0, 400));

  const after = await callTool('browser.read', { tabId });
  check('the page really changed', (after.parsed?.data?.text ?? '').includes('BRIDGE-E2E-CLICKED'),
    (after.parsed?.data?.text ?? '').slice(0, 200));

  const typeResult = await callWithApproval('browser.type', { selector: '#field', text: 'hello-e2e', tabId });
  check('browser.type landed', typeResult.parsed?.ok === true, JSON.stringify(typeResult.body).slice(0, 400));

  const echoed = await callTool('browser.read', { tabId });
  check('the field took the text', (echoed.parsed?.data?.text ?? '').includes('echo:hello-e2e'),
    (echoed.parsed?.data?.text ?? '').slice(0, 300));

  // A wait for something that genuinely arrives late: the button starts a 700ms timer, and the wait has to sit
  // there until the element exists rather than read once and report "not found".
  const slow = await callWithApproval('browser.click', { selector: '#slow', tabId });
  check('the button that answers late was clicked', slow.parsed?.ok === true, JSON.stringify(slow.body).slice(0, 300));
  const waited = await callTool('browser.wait', { selector: '#slow-result', timeoutMs: 8000, tabId });
  check('browser.wait found an element the page added late', waited.parsed?.ok === true && waited.parsed?.data?.found === true,
    JSON.stringify(waited.body).slice(0, 300));
  check('browser.wait said how long it waited', typeof waited.parsed?.data?.waitedMs === 'number',
    JSON.stringify(waited.parsed?.data ?? null).slice(0, 200));

  const never = await callTool('browser.wait', { selector: '#never-there', timeoutMs: 1200, tabId });
  const neverText = JSON.stringify(never.body);
  check('a wait that ran out is an error, not a quiet success',
    never.parsed?.ok === false && neverText.includes('browser.not_found') && /waited \d+ms/.test(neverText), neverText.slice(0, 300));

  // The readable text: the article, without the navigation and footer the page also carries.
  const readable = await callTool('browser.text', { tabId });
  const words = readable.parsed?.data?.text ?? '';
  check('browser.text read the content root', words.includes('A paragraph a person would read'), words.slice(0, 200));
  check('browser.text left the navigation and footer out', !words.includes('NAV-JUNK') && !words.includes('FOOTER-JUNK'),
    words.slice(0, 300));
  check('browser.text said where it read from', readable.parsed?.data?.source === 'main', JSON.stringify(readable.parsed?.data?.source));

  const missingText = await callTool('browser.text', { selector: '#no-such-thing', tabId });
  check('browser.text on a selector that matches nothing is an error',
    missingText.parsed?.ok === false && JSON.stringify(missingText.body).includes('browser.not_found'),
    JSON.stringify(missingText.body).slice(0, 200));

  // A click that lands and does nothing is reported as exactly that.
  const noop = await callWithApproval('browser.click', { selector: '#still', tabId });
  check('a click that changes nothing says so', noop.parsed?.ok === true && noop.parsed?.data?.changed === false,
    JSON.stringify(noop.body).slice(0, 400));
  check('and it explains itself', typeof noop.parsed?.data?.note === 'string' && noop.parsed.data.note.length > 0,
    JSON.stringify(noop.parsed?.data ?? null).slice(0, 300));

  // A click on a disabled control never reaches the page: it is refused before anything is dispatched.
  const disabled = await callWithApproval('browser.click', { selector: '#off', tabId });
  check('a click on a disabled element is refused with a reason',
    disabled.parsed?.ok === false && JSON.stringify(disabled.body).includes('disabled'), JSON.stringify(disabled.body).slice(0, 300));

  // A page whose content is in an iframe reads as a shell until the frame is named: list them, then read inside.
  const frames = await callTool('browser.frames', { tabId });
  const frameRows = frames.parsed?.data?.frames ?? [];
  check('browser.frames lists the top document and the iframe', frameRows.length >= 2,
    JSON.stringify(frames.body).slice(0, 300));
  const inner = frameRows.find((row) => !row.top && row.url.includes('about:srcdoc'));
  check('the iframe has an id the other tools can take', !!inner && typeof inner.frameId === 'number',
    JSON.stringify(frameRows).slice(0, 300));

  if (inner) {
    const insideRead = await callTool('browser.read', { tabId, frame: inner.frameId });
    check('browser.read reads inside the frame', (insideRead.parsed?.data?.text ?? '').includes('INSIDE-THE-FRAME'),
      JSON.stringify(insideRead.body).slice(0, 300));

    const insideText = await callTool('browser.text', { tabId, frame: inner.frameId });
    check('browser.text reads inside the frame', (insideText.parsed?.data?.text ?? '').includes('INSIDE-THE-FRAME'),
      JSON.stringify(insideText.body).slice(0, 300));

    const topRead = await callTool('browser.read', { tabId });
    check('the top document still reads without the frame', !(topRead.parsed?.data?.text ?? '').includes('INSIDE-THE-FRAME'),
      (topRead.parsed?.data?.text ?? '').slice(0, 200));

    const frameClick = await callWithApproval('browser.click', { selector: '#frame-button', tabId, frame: inner.frameId });
    check('a click lands inside the frame', frameClick.parsed?.ok === true, JSON.stringify(frameClick.body).slice(0, 300));
  }

  // ---- several tabs at once, and never losing which is which ------------------------------------------
  {
    const fs = await import('node:fs');
    const named = await callTool('browser.open', { url: pageUrl + '?one', label: 'alpha' });
    const other = await callTool('browser.open', { url: pageUrl + '?two', label: 'beta' });
    const unnamed = await callTool('browser.open', { url: pageUrl + '?three' });
    check('a tab opened with a name answers with that name', named.parsed?.data?.label === 'alpha',
      JSON.stringify(named.parsed?.data ?? named.body).slice(0, 200));
    check('a tab opened without a name is given one', typeof unnamed.parsed?.data?.label === 'string'
      && unnamed.parsed.data.label.startsWith('tab-'), JSON.stringify(unnamed.parsed?.data ?? null).slice(0, 200));

    const listed = await callTool('browser.tabs', {});
    const rows = (listed.parsed?.data?.windows ?? []).flatMap((window) => window.tabs ?? []);
    const byLabel = new Map(rows.filter((tab) => tab.label).map((tab) => [tab.label, tab]));
    check('every named tab is listed with its own id',
      byLabel.get('alpha')?.id === named.parsed?.data?.tabId && byLabel.get('beta')?.id === other.parsed?.data?.tabId,
      JSON.stringify({ alpha: byLabel.get('alpha')?.id, beta: byLabel.get('beta')?.id }));
    check('each name still points at its own page',
      String(byLabel.get('alpha')?.url).includes('?one') && String(byLabel.get('beta')?.url).includes('?two'),
      JSON.stringify({ alpha: byLabel.get('alpha')?.url, beta: byLabel.get('beta')?.url }));

    // The point of the name: a call by name acts on that tab, not on whichever tab happens to be in front.
    const readByName = await callTool('browser.read', { label: 'beta' });
    check('a call by name reads that tab, not the one in front',
      readByName.parsed?.data?.label === 'beta' && String(readByName.parsed?.data?.url).includes('?two'),
      JSON.stringify(readByName.parsed?.data?.url ?? readByName.body).slice(0, 200));

    const gone = await callTool('browser.read', { label: 'no-such-tab' });
    check('a name that no tab holds is an error that names it',
      gone.parsed?.ok === false && JSON.stringify(gone.parsed).includes('no-such-tab'),
      JSON.stringify(gone.parsed ?? gone.body).slice(0, 300));

    // ---- bringing a tab to the front, and closing one ------------------------------------------------
    const switched = await callTool('browser.switch', { label: 'alpha' });
    check('switching to a named tab answers with that tab',
      switched.parsed?.ok === true && switched.parsed?.data?.label === 'alpha'
      && String(switched.parsed?.data?.url).includes('?one'),
      JSON.stringify(switched.parsed?.data ?? switched.body).slice(0, 200));

    const closedTab = await callWithApproval('browser.close', { label: 'beta' });
    check('closing a named tab says which tab it closed',
      closedTab.parsed?.ok === true && closedTab.parsed?.data?.closed?.label === 'beta',
      JSON.stringify(closedTab.parsed ?? closedTab.body).slice(0, 300));
    const afterClose = await callTool('browser.tabs', {});
    const stillOpen = (afterClose.parsed?.data?.windows ?? []).flatMap((window) => window.tabs ?? []);
    check('the closed tab is gone from the list', !stillOpen.some((tab) => tab.label === 'beta'),
      JSON.stringify(stillOpen.filter((tab) => tab.label).map((tab) => tab.label)));
    const goneName = await callTool('browser.read', { label: 'beta' });
    check('the closed tab\'s name is an error that says the tab is gone',
      goneName.parsed?.ok === false && JSON.stringify(goneName.parsed).includes('beta'),
      JSON.stringify(goneName.parsed ?? goneName.body).slice(0, 300));

    // ---- a picture of a tab ---------------------------------------------------------------------------
    const shot = await callTool('browser.screenshot', { label: 'alpha' });
    const picture = shot.parsed?.data ?? {};
    check('a tab screenshot answers with a path', shot.parsed?.ok === true && typeof picture.path === 'string',
      JSON.stringify(shot.parsed ?? shot.body).slice(0, 300));
    const onDisk = typeof picture.path === 'string' && fs.existsSync(picture.path) ? fs.readFileSync(picture.path) : null;
    check('the picture is a file on disk, at the size the answer claims',
      onDisk !== null && onDisk.length > 5000 && onDisk.length === picture.bytes,
      JSON.stringify({ bytes: onDisk?.length ?? null, claimed: picture.bytes, path: picture.path }));
    check('the picture is a PNG', onDisk !== null && onDisk[0] === 0x89 && onDisk[1] === 0x50,
      onDisk ? onDisk.subarray(0, 8).toString('hex') : 'no file');
    check('the picture has a pixel size a person would call a window',
      picture.width > 200 && picture.height > 200, JSON.stringify({ width: picture.width, height: picture.height }));
    check('the picture says which tab it is of', picture.label === 'alpha', String(picture.label));

    // ---- a download that says where it landed ---------------------------------------------------------
    const download = await callWithApproval('browser.download', { url: pageUrl + 'file.txt', filename: 'bridge-e2e.txt' });
    const landed = download.parsed?.data ?? {};
    check('the download says where the file landed', typeof landed.path === 'string' && landed.path.length > 0,
      JSON.stringify(landed).slice(0, 300));
    const text = typeof landed.path === 'string' && fs.existsSync(landed.path)
      ? fs.readFileSync(landed.path, 'utf8') : null;
    check('the file is really there, with the bytes that were served', text === FILE_BODY,
      JSON.stringify({ got: text, expected: FILE_BODY, path: landed.path }));
    check('the download finished rather than only starting', landed.state === 'complete', String(landed.state));
    check('the download says its size', landed.bytes === Buffer.byteLength(FILE_BODY),
      JSON.stringify({ bytes: landed.bytes, served: Buffer.byteLength(FILE_BODY) }));
  }

  const audit = await admin('/log?limit=200');
  const rows = JSON.stringify(audit.body ?? {});
  check('the calls are in the journal', rows.includes('browser.click') && rows.includes('browser.read'),
    'the audit tail has no browser rows');
} finally {
  // A headed Chromium that refuses to close must not hold the job open: the checks have already printed, and a
  // job that hangs says less than one that fails.
  await Promise.race([context.close(), new Promise((r) => setTimeout(r, 20000))]).catch(() => {});
  site.close();
}

console.log(failures === 0 ? 'browser e2e: all checks passed' : `browser e2e: ${failures} check(s) failed`);
process.exit(failures === 0 ? 0 : 1);
