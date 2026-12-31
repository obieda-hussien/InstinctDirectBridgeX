// The one place a person can see why the browser half is not working.
//
// The service worker owns the native port, so this page never talks to the host itself: it asks the worker for
// the status it keeps, and shows Chrome's own words when the last attempt failed. A grey card in the dashboard
// says "not connected"; this says why.

const state = document.getElementById('state');
const why = document.getElementById('why');
const extension = document.getElementById('extension');
const hostVersion = document.getElementById('hostVersion');
const retry = document.getElementById('retry');

function draw(status) {
  if (!status) {
    state.textContent = 'no answer from the extension worker';
    state.className = 'state no';
    return;
  }
  state.textContent = status.connected ? 'connected' : 'not connected';
  state.className = 'state ' + (status.connected ? 'yes' : 'no');
  extension.textContent = (status.extensionId || '?') + '  v' + (status.version || '?');
  hostVersion.textContent = status.hostVersion || (status.connected ? 'unknown' : '-');
  if (status.error && !status.connected) {
    why.hidden = false;
    why.textContent = status.error;
  } else {
    why.hidden = true;
    why.textContent = '';
  }
}

function ask(message) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendMessage(message, (reply) => {
        void chrome.runtime.lastError;
        resolve(reply || null);
      });
    } catch (error) {
      resolve(null);
    }
  });
}

retry.addEventListener('click', async () => {
  retry.disabled = true;
  state.textContent = 'testing...';
  state.className = 'state';
  draw(await ask({ action: 'bridge-reconnect' }));
  retry.disabled = false;
});

ask({ action: 'bridge-status' }).then(draw);
