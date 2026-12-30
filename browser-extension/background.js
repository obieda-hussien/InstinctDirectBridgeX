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

function connect() {
  if (port) return port;
  port = chrome.runtime.connectNative(HOST);
  // The bridge's commands arrive on this port. Without this listener they are delivered to nobody: the worker
  // says hello, the card turns green, and every tool call then waits 45 seconds for an answer that no code was
  // listening for.
  port.onMessage.addListener((message) => serve(message, (body) => port && port.postMessage(body)));
  port.onDisconnect.addListener(() => {
    // The host exits when the bridge is not running. That is normal, not an error to shout about: the next
    // request reconnects, and the dashboard's card is what tells the owner whether the bridge is up.
    port = null;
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

const actions = {
  async status() {
    const windows = await chrome.windows.getAll({ populate: true });
    return {
      connected: true,
      windows: windows.map((window) => ({
        id: window.id,
        focused: window.focused,
        tabs: (window.tabs || []).map((tab) => ({ id: tab.id, title: tab.title, url: tab.url, active: tab.active }))
      }))
    };
  },

  async open({ url, active }) {
    const tab = await chrome.tabs.create({ url, active: active !== false });
    // Wait for the page to settle, but never forever: a page that keeps loading is still a page to read.
    const deadline = Date.now() + 20000;
    while (Date.now() < deadline) {
      const current = await chrome.tabs.get(tab.id);
      if (current.status === 'complete') break;
      await new Promise((resolve) => setTimeout(resolve, 250));
    }
    const done = await chrome.tabs.get(tab.id);
    return { tabId: done.id, url: done.url, title: done.title, status: done.status };
  },

  async read({ tabId }) {
    const id = tabId || (await activeTabId());
    const [result] = await chrome.scripting.executeScript({ target: { tabId: id }, func: readPage });
    return Object.assign({ tabId: id }, result.result);
  },

  async click({ tabId, selector }) {
    const id = tabId || (await activeTabId());
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: id },
      func: (chosen) => {
        const element = document.querySelector(chosen);
        if (!element) return { clicked: false, reason: 'nothing on the page matches that selector' };
        element.scrollIntoView({ block: 'center' });
        element.click();
        return { clicked: true, tag: element.tagName.toLowerCase(), text: (element.innerText || '').trim().slice(0, 80) };
      },
      args: [selector]
    });
    return result.result;
  },

  async type({ tabId, selector, text, submit }) {
    const id = tabId || (await activeTabId());
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: id },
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
    return result.result;
  },

  async scroll({ tabId, selector, by }) {
    const id = tabId || (await activeTabId());
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: id }, func: scrollPage, args: [selector || null, typeof by === 'number' ? by : null]
    });
    return result.result;
  },

  async hover({ tabId, selector }) {
    const id = tabId || (await activeTabId());
    const [result] = await chrome.scripting.executeScript({
      target: { tabId: id }, func: hoverElement, args: [selector]
    });
    return result.result;
  },

  async download({ url, filename }) {
    const id = await chrome.downloads.download({ url, filename, saveAs: false });
    return { downloadId: id };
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

// The host is started by Chrome, so the first move is ours: say hello, so the bridge learns the browser is
// there without waiting for the first tool call.
send({ action: 'hello', arguments: { version: chrome.runtime.getManifest().version } }).catch(() => {});
