// The browser half of the bridge.
//
// Chrome starts this worker when the browser starts, and the worker connects to the native host that Chrome
// itself launched for us. That host is the bridge's own executable in native-host mode: the only road between
// the browser and the machine, and one that no web page can walk down.
//
// What lives here is the smallest set of powers that answers the question the bridge asks - open a tab, read
// it, click one thing, type into one field, take a download. There is no cookie access, no history, no
// bookmarks: the extension does not request those permissions, so it could not answer even if it were asked.

const HOST = 'com.instinct.bridge';

/** One request in flight at a time, in order. Two clicks racing on one page is never what was meant. */
let queue = Promise.resolve();
let port = null;

/**
 * The last thing that happened to the road to the bridge.
 *
 * A browser that cannot start the host fails here, in this worker, and the error used to be dropped on the
 * floor: `connectNative` throws, the catch swallows it, and the only visible symptom is a card that stays grey
 * while every piece looks correctly installed. So every failure is kept, with Chrome's own words, and the
 * popup on the toolbar shows it.
 */
const status = { connected: false, hostVersion: null, error: null, attempts: 0, lastAttempt: 0 };

async function remember() {
  try { await chrome.storage.session.set({ bridgeStatus: status }); } catch (error) { /* no session store: the popup asks the worker */ }
}

/** Tries again later, on a schedule that backs off, so a host that appears after the browser does still connects. */
function retryLater() {
  status.attempts += 1;
  try { chrome.alarms.create(RECONNECT, { delayInMinutes: Math.min(5, status.attempts) }); } catch (error) { /* the next request reconnects anyway */ }
}

const RECONNECT = 'bridge-reconnect';

/**
 * Names for tabs, so several open at once do not blur into one another.
 *
 * A Chrome tab id is a number that means nothing an hour later, and a page that navigates keeps its id while
 * changing everything a caller would have used to recognise it. So a tab the bridge opens gets a name - the one
 * the caller asked for, or the next free "tab-N" - and the name stays with the id until the tab closes. Every
 * answer says which name it acted on, and every action that takes a tab takes the name as well as the id.
 *
 * A name that no longer exists is an error that says so. Falling back to whatever tab is in front would act on
 * the wrong page, which is the one mistake this whole file exists to avoid.
 */
const LABELS = 'tabLabels';

async function labelMap() {
  try {
    const kept = await chrome.storage.session.get(LABELS);
    return (kept && kept[LABELS]) || {};
  } catch (error) {
    return {}; // no session store: names last as long as this worker does
  }
}

async function keepLabels(map) {
  try { await chrome.storage.session.set({ [LABELS]: map }); } catch (error) { /* as above */ }
}

function nextName(map) {
  const taken = new Set(Object.keys(map));
  let index = 1;
  while (taken.has('tab-' + index)) index += 1;
  return 'tab-' + index;
}

async function nameOf(tabId) {
  const map = await labelMap();
  for (const [label, id] of Object.entries(map)) if (id === tabId) return label;
  return null;
}

async function nameThis(tabId, wanted) {
  const map = await labelMap();
  const label = wanted && String(wanted).trim() ? String(wanted).trim() : nextName(map);
  map[label] = tabId;
  await keepLabels(map);
  return label;
}

async function resolveTab(options) {
  const wanted = options || {};
  if (wanted.label) {
    const label = String(wanted.label);
    const map = await labelMap();
    const id = map[label];
    if (id === undefined) throw new Error('no tab is called "' + label + '": it was closed, or no tab was opened with that name');
    try {
      await chrome.tabs.get(id);
    } catch (error) {
      delete map[label];
      await keepLabels(map);
      throw new Error('no tab is called "' + label + '": it was closed');
    }
    return { id, label };
  }
  if (typeof wanted.tabId === 'number') return { id: wanted.tabId, label: await nameOf(wanted.tabId) };
  const id = await activeTabId();
  return { id, label: await nameOf(id) };
}

// A closed tab takes its name with it, so a later call that used it is told the tab is gone instead of landing
// on a different tab that happens to hold the same id.
try {
  chrome.tabs.onRemoved.addListener((tabId) => {
    labelMap().then((map) => {
      let changed = false;
      for (const [label, id] of Object.entries(map)) {
        if (id === tabId) { delete map[label]; changed = true; }
      }
      return changed ? keepLabels(map) : null;
    }).catch(() => { /* nothing to clean up */ });
  });
} catch (error) { /* no tab events in this browser: a stale name still fails the tabs.get check */ }


function connect() {
  if (port) return port;
  status.lastAttempt = Date.now();
  try {
    port = chrome.runtime.connectNative(HOST);
  } catch (error) {
    // "Specified native messaging host not found" and "Access to the specified native messaging host is
    // forbidden" both arrive right here, and both are the whole diagnosis: one is a missing registry value, the
    // other is a manifest whose allowed origin is not this extension.
    status.connected = false;
    status.error = String((error && error.message) || error);
    port = null;
    remember();
    retryLater();
    return null;
  }
  status.connected = true;
  status.error = null;
  status.attempts = 0;
  try { chrome.alarms.clear(RECONNECT); } catch (error) { /* nothing to clear without alarms */ }
  remember();
  // The bridge's commands arrive on this port. Without this listener they are delivered to nobody: the worker
  // says hello, the card turns green, and every tool call then waits 45 seconds for an answer that no code was
  // listening for.
  port.onMessage.addListener((message) => serve(message, (body) => port && port.postMessage(body)));
  port.onDisconnect.addListener(() => {
    // The host exits when the bridge is not running. That is normal, not an error to shout about: the next
    // request reconnects, and the dashboard's card is what tells the owner whether the bridge is up. Chrome's
    // own reason is read here, inside the callback, because that is the only place it exists.
    const reason = chrome.runtime.lastError && chrome.runtime.lastError.message;
    status.connected = false;
    status.error = reason || 'the native host closed the connection';
    port = null;
    remember();
    retryLater();
  });
  return port;
}

function send(message) {
  return new Promise((resolve, reject) => {
    let settled = false;
    const finish = (value, error) => {
      if (settled) return;
      settled = true;
      if (error) reject(error); else resolve(value);
    };
    try {
      const link = connect();
      if (!link) {
        finish(null, new Error(status.error || 'the browser could not reach the bridge'));
        return;
      }
      const onMessage = (reply) => {
        link.onMessage.removeListener(onMessage);
        if (reply && reply.ok === false) finish(null, new Error(reply.error || 'the bridge refused the request'));
        else finish(reply && reply.data !== undefined ? reply.data : reply);
      };
      link.onMessage.addListener(onMessage);
      link.postMessage(message);
      // The host answers or dies; a request that never answers must not hang the bridge's tool call forever.
      setTimeout(() => finish(null, new Error('the browser did not answer in time')), 30000);
    } catch (error) {
      finish(null, error);
    }
  });
}

/** Runs in the page: reads what a person would see, plus the things a person would click or type into. */
function readPage() {
  const visible = (element) => {
    const box = element.getBoundingClientRect();
    const style = getComputedStyle(element);
    return box.width > 0 && box.height > 0 && style.visibility !== 'hidden' && style.display !== 'none';
  };
  const text = (document.body ? document.body.innerText : '').replace(/\n{3,}/g, '\n\n').trim();
  const links = Array.from(document.querySelectorAll('a[href]'))
    .filter(visible)
    .slice(0, 200)
    .map((a, index) => {
      a.setAttribute('data-bridge-link', String(index));
      return { selector: '[data-bridge-link="' + index + '"]', text: (a.innerText || '').trim().slice(0, 120), href: a.href };
    });
  const fields = Array.from(document.querySelectorAll('input, textarea, select'))
    .filter(visible)
    .slice(0, 100)
    .map((field, index) => {
      field.setAttribute('data-bridge-field', String(index));
      return {
        selector: '[data-bridge-field="' + index + '"]',
        tag: field.tagName.toLowerCase(),
        type: (field.getAttribute('type') || '').toLowerCase(),
        name: field.getAttribute('name') || '',
        label: (field.getAttribute('aria-label') || field.getAttribute('placeholder') || '').slice(0, 80)
      };
    });
  const buttons = Array.from(document.querySelectorAll('button, [role="button"], input[type="submit"]'))
    .filter(visible)
    .slice(0, 100)
    .map((button, index) => {
      button.setAttribute('data-bridge-button', String(index));
      return { selector: '[data-bridge-button="' + index + '"]', text: (button.innerText || button.value || '').trim().slice(0, 120) };
    });
  return { title: document.title, url: location.href, text: text.slice(0, 20000), links, fields, buttons };
}

function scrollPage(selector, by) {
  if (selector) {
    const target = document.querySelector(selector);
    if (!target) return { scrolled: false, reason: 'nothing on the page matches that selector' };
    target.scrollIntoView({ block: 'center' });
    return { scrolled: true, to: Math.round(window.scrollY) };
  }
  const amount = typeof by === 'number' ? by : Math.round(window.innerHeight * 0.9);
  window.scrollBy({ top: amount, behavior: 'instant' });
  return {
    scrolled: true,
    to: Math.round(window.scrollY),
    atEnd: Math.ceil(window.scrollY + window.innerHeight) >= document.body.scrollHeight
  };
}

function hoverElement(selector) {
  const element = document.querySelector(selector);
  if (!element) return { hovered: false, reason: 'nothing on the page matches that selector' };
  element.scrollIntoView({ block: 'center' });
  const box = element.getBoundingClientRect();
  for (const type of ['pointerover', 'mouseover', 'mousemove']) {
    element.dispatchEvent(new MouseEvent(type, {
      bubbles: true, cancelable: true, clientX: box.left + box.width / 2, clientY: box.top + box.height / 2
    }));
  }
  return { hovered: true, tag: element.tagName.toLowerCase() };
}

/**
 * A cheap fingerprint of the page, taken before and after a click.
 *
 * "The click landed" and "the click did something" are different facts, and an agent that is told only the first
 * will go on to read a page that never changed and conclude the wrong thing. This is deliberately crude - the
 * element count, the length of the visible text, the title and the URL - because it has to be cheap enough to run
 * twice around every click, and a change in any of the four is a page that moved.
 */
function signature() {
  const body = document.body;
  return {
    url: location.href,
    title: document.title,
    nodes: document.querySelectorAll('*').length,
    text: body ? (body.innerText || '').length : 0
  };
}

/** Whether one element is there, and whether a person could actually use it. */
function probe(selector, wantVisible) {
  const element = document.querySelector(selector);
  if (!element) return { found: false, visible: false, usable: false };
  const box = element.getBoundingClientRect();
  const style = getComputedStyle(element);
  const visible = box.width > 0 && box.height > 0 && style.visibility !== 'hidden' && style.display !== 'none';
  const disabled = element.disabled === true || element.getAttribute('aria-disabled') === 'true';
  return {
    found: wantVisible ? visible : true,
    visible,
    usable: visible && !disabled,
    tag: element.tagName.toLowerCase(),
    disabled
  };
}

/**
 * The page's readable text: what a person would read, without the furniture.
 *
 * `browser.read` returns the whole body, which on a news page is a headline, forty links and a cookie banner before
 * the article starts. This walks the content root - main, article, or the body when there is neither - and joins
 * the text nodes with line breaks where the markup had blocks, so paragraphs survive and navigation does not.
 * Nothing on the page is changed: the walk happens over a clone.
 */
function readableText(selector) {
  const junk = 'script,style,noscript,svg,canvas,template,nav,header,footer,aside,[role="navigation"],[role="banner"],[role="contentinfo"],[aria-hidden="true"]';
  const chosen = selector ? document.querySelector(selector) : (document.querySelector('main, article, [role="main"]') || document.body);
  if (!chosen) return { text: '', source: 'nothing', reason: 'nothing on the page matches that selector' };
  const root = chosen.cloneNode(true);
  root.querySelectorAll(junk).forEach((node) => node.remove());
  const blocks = /^(p|div|li|h1|h2|h3|h4|h5|h6|tr|section|article|blockquote|pre|ul|ol|table|dd|dt|figcaption|main|form|br)$/;
  const parts = [];
  const walk = (node) => {
    if (node.nodeType === 3) {
      const text = node.textContent.replace(/\s+/g, ' ');
      if (text.trim()) parts.push(text);
      return;
    }
    if (node.nodeType !== 1) return;
    const tag = node.tagName.toLowerCase();
    const block = blocks.test(tag);
    if (block && parts.length) parts.push('\n');
    for (const child of node.childNodes) walk(child);
    if (block) parts.push('\n');
  };
  walk(root);
  const text = parts.join('')
    .replace(/[ \t]+/g, ' ')
    .replace(/ ?\n ?/g, '\n')
    .replace(/\n{3,}/g, '\n\n')
    .trim();
  return {
    text: text.slice(0, 20000),
    source: selector ? 'selector' : (chosen === document.body ? 'body' : chosen.tagName.toLowerCase()),
    words: text ? text.split(/\s+/).length : 0,
    chars: text.length
  };
}

const actions = {
  async status() {
    const windows = await chrome.windows.getAll({ populate: true });
    const map = await labelMap();
    const named = {};
    for (const [label, id] of Object.entries(map)) named[id] = label;
    return {
      connected: true,
      named: Object.keys(map).sort(),
      windows: windows.map((window) => ({
        id: window.id,
        focused: window.focused,
        tabs: (window.tabs || []).map((tab) => ({
          id: tab.id, label: named[tab.id] || null, title: tab.title, url: tab.url, active: tab.active
        }))
      }))
    };
  },

  async open({ url, active, label }) {
    const tab = await chrome.tabs.create({ url, active: active !== false });
    const name = await nameThis(tab.id, label);
    // Wait for the page to settle, but never forever: a page that keeps loading is still a page to read.
    const deadline = Date.now() + 20000;
    while (Date.now() < deadline) {
      const current = await chrome.tabs.get(tab.id);
      if (current.status === 'complete') break;
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
    const done = await chrome.tabs.get(tab.id);
    return { tabId: done.id, label: name, url: done.url, title: done.title, status: done.status };
  },

  /**
   * Every frame in the tab, with the id the other actions take.
   *
   * A page that keeps its content in an iframe - a checkout, a docs site, an embedded form - reads as an empty
   * document to anything that only looks at the top frame. Chrome gives each frame an id, and `allFrames` is how a
   * content script learns them: each frame runs the same probe and reports where it is.
   */
  async frames({ tabId, label }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const results = await chrome.scripting.executeScript({
      target: { tabId: id, allFrames: true },
      func: () => ({ url: location.href, title: document.title, text: (document.body ? document.body.innerText : '').length })
    });
    return {
      tabId: id,
      label: chosen.label,
      frames: results.map((entry) => ({
        frameId: entry.frameId,
        url: (entry.result && entry.result.url) || '',
        title: (entry.result && entry.result.title) || '',
        textLength: (entry.result && entry.result.text) || 0,
        top: entry.frameId === 0
      }))
    };
  },

  async read({ tabId, label, frame }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const target = typeof frame === 'number' ? { tabId: id, frameIds: [frame] } : { tabId: id };
    const [result] = await chrome.scripting.executeScript({ target, func: readPage });
    return Object.assign({ tabId: id, label: chosen.label, frameId: result.frameId }, result.result);
  },

  /**
   * A click, and then the honest question: did anything happen?
   *
   * A click on an element that is there but hidden or disabled does nothing, and a click on a button whose handler
   * opens a menu somewhere else can leave this page unchanged - two very different facts that both used to read as
   * `clicked: true`. So the page is fingerprinted before and after, and the answer says which it was.
   */
  async click({ tabId, label, selector, frame }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const target = typeof frame === 'number' ? { tabId: id, frameIds: [frame] } : { tabId: id };
    const [before] = await chrome.scripting.executeScript({ target, func: signature });
    const [result] = await chrome.scripting.executeScript({
      target,
      func: (chosen) => {
        const element = document.querySelector(chosen);
        if (!element) return { clicked: false, reason: 'nothing on the page matches that selector' };
        const box = element.getBoundingClientRect();
        const style = getComputedStyle(element);
        const visible = box.width > 0 && box.height > 0 && style.visibility !== 'hidden' && style.display !== 'none';
        const disabled = element.disabled === true || element.getAttribute('aria-disabled') === 'true';
        if (!visible) return { clicked: false, reason: 'the element is there but not visible, so a click would do nothing' };
        if (disabled) return { clicked: false, reason: 'the element is there but disabled, so a click would do nothing' };
        element.scrollIntoView({ block: 'center' });
        element.click();
        return { clicked: true, tag: element.tagName.toLowerCase(), text: (element.innerText || '').trim().slice(0, 80) };
      },
      args: [selector]
    });
    if (!result.result || !result.result.clicked) return result.result;
    // Long enough for a click handler to run and a navigation to start, short enough not to stall the queue.
    await new Promise((resolve) => setTimeout(resolve, 400));
    const [after] = await chrome.scripting.executeScript({ target, func: signature });
    const was = before.result || {};
    const now = after.result || {};
    const changed = was.url !== now.url || was.title !== now.title || was.nodes !== now.nodes || was.text !== now.text;
    return Object.assign({ tabId: id, label: chosen.label }, result.result, {
      changed,
      url: now.url,
      note: changed
        ? 'the page changed after the click'
        : 'the click landed but nothing on the page changed within 400ms: the element may do nothing on its own, or its effect is somewhere this page does not show'
    });
  },

  /**
   * Waits for something to appear, instead of failing on a page that is still catching up.
   *
   * A page that renders its content after a fetch is normal, and a tool that reads it once reports "not found" for a
   * page that was about to be there. This looks every 250ms until the deadline and answers with what it saw and how
   * long it took - and when the deadline passes it says so, rather than reporting a page it never saw.
   */
  async wait({ tabId, label, selector, timeoutMs, visible, frame }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const target = typeof frame === 'number' ? { tabId: id, frameIds: [frame] } : { tabId: id };
    const deadline = Date.now() + Math.min(Math.max(typeof timeoutMs === 'number' ? timeoutMs : 10000, 100), 60000);
    const wanted = visible !== false;
    const started = Date.now();
    let last = null;
    while (Date.now() < deadline) {
      const [result] = await chrome.scripting.executeScript({ target, func: probe, args: [selector, wanted] });
      last = result.result || null;
      if (last && last.found) return Object.assign({ tabId: id, label: chosen.label }, last, { waitedMs: Date.now() - started });
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
    return Object.assign({ tabId: id, label: chosen.label, found: false }, last || {}, {
      waitedMs: Date.now() - started,
      reason: wanted
        ? 'nothing matched that selector and became visible before the wait ran out'
        : 'nothing matched that selector before the wait ran out'
    });
  },

  /** The page's readable text, without the furniture. */
  async text({ tabId, label, selector, frame }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const target = typeof frame === 'number' ? { tabId: id, frameIds: [frame] } : { tabId: id };
    const [result] = await chrome.scripting.executeScript({ target, func: readableText, args: [selector || null] });
    return Object.assign({ tabId: id, label: chosen.label, frameId: result.frameId }, result.result);
  },

  async type({ tabId, label, selector, text, submit, frame }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const target = typeof frame === 'number' ? { tabId: id, frameIds: [frame] } : { tabId: id };
    const [result] = await chrome.scripting.executeScript({
      target,
      func: (chosen, value, pressEnter) => {
        const field = document.querySelector(chosen);
        if (!field) return { typed: false, reason: 'nothing on the page matches that selector' };
        field.focus();
        field.value = value;
        // React and Vue listen to these, not to a value assignment.
        field.dispatchEvent(new Event('input', { bubbles: true }));
        field.dispatchEvent(new Event('change', { bubbles: true }));
        if (pressEnter) {
          field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', keyCode: 13, bubbles: true }));
          const form = field.form;
          if (form) form.requestSubmit ? form.requestSubmit() : form.submit();
        }
        return { typed: true, tag: field.tagName.toLowerCase() };
      },
      args: [selector, text, submit === true]
    });
    return Object.assign({ tabId: id, label: chosen.label }, result.result);
  },

  async scroll({ tabId, label, selector, by }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: id }, func: scrollPage, args: [selector || null, typeof by === 'number' ? by : null]
    });
    return result.result;
  },

  async hover({ tabId, label, selector }) {
    const chosen = await resolveTab({ tabId, label });
    const id = chosen.id;
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: id }, func: hoverElement, args: [selector]
    });
    return result.result;
  },

  /**
   * A download, and then the fact the caller actually needs: where the file landed.
   *
   * The file goes to the browser's own download folder - the folder the person already knows - and "uniquify"
   * means a second copy of the same name arrives beside the first instead of replacing it. The answer waits for
   * the download to finish and names the path and the size, because "started" is not a file anyone can open and
   * the name the browser chose is not one a caller could have guessed.
   */
  async download({ url, filename }) {
    const downloadId = await chrome.downloads.download({ url, filename, saveAs: false, conflictAction: 'uniquify' });
    const deadline = Date.now() + 30000;
    let item = null;
    while (Date.now() < deadline) {
      const found = await chrome.downloads.search({ id: downloadId });
      item = (found && found[0]) || null;
      if (item && item.state !== 'in_progress') break;
      await new Promise((resolve) => setTimeout(resolve, 300));
    }
    if (!item) {
      return { downloadId, state: 'unknown', path: null, bytes: 0,
        note: 'the browser accepted the download but does not list it, so the file cannot be named' };
    }
    const path = item.filename || null;
    return {
      downloadId,
      state: item.state,
      path,
      filename: path ? path.split(/[\\/]/).pop() : null,
      folder: path ? path.replace(/[\\/][^\\/]*$/, '') : null,
      bytes: item.bytesReceived || 0,
      totalBytes: item.totalBytes > 0 ? item.totalBytes : null,
      mime: item.mime || null,
      note: item.state === 'complete'
        ? 'the file is saved and can be opened at that path'
        : item.state === 'interrupted'
          ? 'the download failed: ' + (item.error || 'the browser stopped it')
          : 'the download is still running; that path is where it will land'
    };
  },

  /** Brings one tab to the front of its window and the window to the front, which is what a person does when
   * they want to look at a page rather than have it read to them. Read-class: it moves the view, it changes
   * nothing on the page. */
  async switch({ tabId, label }) {
    const chosen = await resolveTab({ tabId, label });
    const tab = await chrome.tabs.get(chosen.id);
    await chrome.tabs.update(chosen.id, { active: true });
    try { await chrome.windows.update(tab.windowId, { focused: true }); } catch (error) { /* a window that will not focus is still the window the tab is in */ }
    const now = await chrome.tabs.get(chosen.id);
    return {
      tabId: now.id, label: chosen.label, url: now.url, title: now.title,
      windowId: now.windowId, loading: now.status === 'loading'
    };
  },

  /**
   * Closes one tab, and says what is in front afterwards.
   *
   * Mutating, so the owner is asked first: a tab can hold a draft, a half-filled form or a checkout, and nothing
   * in a tab id says which. The name goes with the tab, so a later call that used it is told the tab is gone.
   */
  async close({ tabId, label }) {
    const chosen = await resolveTab({ tabId, label });
    const tab = await chrome.tabs.get(chosen.id);
    const closed = { tabId: tab.id, label: chosen.label, url: tab.url, title: tab.title };
    await chrome.tabs.remove(chosen.id);
    const map = await labelMap();
    if (chosen.label && map[chosen.label] === chosen.id) {
      delete map[chosen.label];
      await keepLabels(map);
    }
    const [front] = await chrome.tabs.query({ active: true, windowId: tab.windowId });
    return {
      closed,
      nowInFront: front
        ? { tabId: front.id, label: await nameOf(front.id), url: front.url, title: front.title }
        : null
    };
  },

  /**
   * A picture of one tab, which is the thing a text read cannot show: a layout, a chart, a colour, a broken render.
   *
   * Chrome only photographs the tab a window is showing, so the tab is brought to the front, captured, and the tab
   * that was in front is put back. The answer says which tab the picture is of and whether the person's view had to
   * move for it, because a screenshot that quietly leaves the browser on another page has changed something.
   */
  async screenshot({ tabId, label, format }) {
    const chosen = await resolveTab({ tabId, label });
    const tab = await chrome.tabs.get(chosen.id);
    const windowId = tab.windowId;
    const before = (await chrome.tabs.query({ windowId, active: true }))[0] || null;
    const moved = !before || before.id !== chosen.id;
    if (moved) {
      await chrome.tabs.update(chosen.id, { active: true });
      // Long enough for the tab to be painted, short enough not to hold the queue.
      await new Promise((resolve) => setTimeout(resolve, 400));
    }
    let dataUrl = null;
    try {
      dataUrl = await chrome.tabs.captureVisibleTab(windowId, { format: format === 'jpeg' ? 'jpeg' : 'png' });
    } finally {
      if (moved && before) {
        try { await chrome.tabs.update(before.id, { active: true }); } catch (error) { /* the tab that was in front is gone */ }
      }
    }
    if (!dataUrl) throw new Error('the browser did not return a picture of that tab');
    const after = await chrome.tabs.get(chosen.id);
    return {
      tabId: chosen.id,
      label: chosen.label,
      url: after.url,
      title: after.title,
      format: format === 'jpeg' ? 'jpeg' : 'png',
      movedActiveTab: moved,
      dataUrl
    };
  }
};

async function activeTabId() {
  const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  if (!tab || tab.id === undefined) throw new Error('no tab is active');
  return tab.id;
}

/**
 * Answers one request from the bridge. Used for both directions a message can arrive from, because a listener on
 * the wrong one is a listener that never fires: the port the extension opens is the one the bridge's commands
 * come back on, and `onConnectNative` only covers a connection the host starts.
 *
 * The id goes back on every answer. The bridge sends commands and matches replies by id, because a browser that
 * answers out of order must not have its answers attributed to the wrong question - and an answer with no id is
 * an answer nobody is waiting for, which reads on the other side as "the browser did not answer in time".
 */
function serve(message, post) {
  const action = message && message.action;
  const id = message && typeof message.id === 'string' ? message.id : null;
  const reply = (body) => post(id === null ? body : Object.assign({ id }, body));
  const handler = actions[action];
  if (!handler) {
    reply({ ok: false, error: 'the extension does not know the action ' + String(action) });
    return;
  }
  queue = queue
    .then(() => handler(message.arguments || {}))
    .then((data) => reply({ ok: true, data }))
    .catch((error) => reply({ ok: false, error: String((error && error.message) || error) }));
}

chrome.runtime.onConnectNative.addListener((link) => {
  link.onMessage.addListener((message) => serve(message, (body) => link.postMessage(body)));
});

/** What the popup shows: this extension, and the state of the road to the bridge. */
function snapshot() {
  return {
    host: HOST,
    extensionId: chrome.runtime.id,
    version: chrome.runtime.getManifest().version,
    connected: status.connected,
    hostVersion: status.hostVersion,
    error: status.error,
    attempts: status.attempts,
    lastAttempt: status.lastAttempt
  };
}

// The popup cannot talk to the host itself - only this worker owns the port - so it asks here, and the answer
// is the same status the worker keeps.
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (!message || typeof message.action !== 'string') return false;
  if (message.action === 'bridge-status') {
    respond(snapshot());
    return true;
  }
  if (message.action === 'bridge-reconnect') {
    if (port) {
      try { port.disconnect(); } catch (error) { /* already gone */ }
      port = null;
    }
    status.attempts = 0;
    status.error = null;
    send({ action: 'hello', arguments: { version: chrome.runtime.getManifest().version } })
      .then((data) => {
        status.connected = true;
        status.error = null;
        status.hostVersion = (data && data.version) || null;
        remember();
        respond(snapshot());
      })
      .catch((error) => {
        status.connected = false;
        status.error = String((error && error.message) || error);
        remember();
        respond(snapshot());
      });
    return true;
  }
  return false;
});

// A host that was not there when the browser started can be there a minute later - the bridge gets launched,
// the person installs the build - so a disconnected worker keeps trying instead of waiting to be asked.
try {
  chrome.alarms.onAlarm.addListener((alarm) => {
    if (alarm.name !== RECONNECT || port) return;
    send({ action: 'hello', arguments: { version: chrome.runtime.getManifest().version } })
      .then((data) => { status.connected = true; status.hostVersion = (data && data.version) || null; status.error = null; remember(); })
      .catch(() => { /* still not there; retryLater already has the next attempt */ });
  });
} catch (error) { /* no alarms in this browser: the first request still reconnects */ }

// The host is started by Chrome, so the first move is ours: say hello, so the bridge learns the browser is
// there without waiting for the first tool call.
send({ action: 'hello', arguments: { version: chrome.runtime.getManifest().version } })
  .then((data) => { status.connected = true; status.hostVersion = (data && data.version) || null; status.error = null; remember(); })
  .catch((error) => { status.connected = false; status.error = String((error && error.message) || error); remember(); retryLater(); });
