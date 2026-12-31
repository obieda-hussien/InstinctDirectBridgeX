(function () {
  'use strict';
  var state = document.getElementById('state');
  var retry = document.getElementById('retry');
  function say(text, bad) {
    if (!state) { return; }
    state.textContent = text;
    if (bad) { state.className = 'bad'; }
  }

  // The code is in the fragment, which the browser never sends to a server. It is taken out of the
  // address bar first, so it cannot be read off the screen afterwards and the history entry that
  // keeps this page does not keep the code.
  var hash = window.location.hash || '';
  var match = /(?:^#|&)p=([A-Za-z0-9]+)/.exec(hash);
  var code = match ? match[1].toUpperCase() : '';
  if (hash) {
    try { window.history.replaceState(null, '', window.location.pathname); }
    catch (error) { window.location.hash = ''; }
  }

  if (!code) {
    // A link from the dashboard carries the code in the path, and the page it opens puts it here.
    code = (document.body && document.body.getAttribute('data-code') || '').toUpperCase();
  }
  if (!code) {
    say('That link carried no code. Scan the code in the dashboard again.', true);
    return;
  }

  say('Pairing...');
  window.fetch('/m/pair', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    credentials: 'same-origin',
    body: JSON.stringify({ code: code })
  }).then(function (response) {
    return response.json().then(function (body) { return { ok: response.ok, body: body }; });
  }).then(function (result) {
    if (!result.ok) {
      say((result.body && result.body.error) || 'That code was not accepted.', true);
      if (retry) { retry.hidden = false; }
      return;
    }
    window.location.replace('/m');
  }).catch(function () {
    say('The bridge did not answer. Scan the code again.', true);
  });
})();