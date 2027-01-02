(function () {
  'use strict';

  // Installing this page on a phone needs a service worker; the one served here caches nothing.
  if ('serviceWorker' in navigator) {
    navigator.serviceWorker.register('/m/sw.js', { scope: '/m/' }).catch(function (error) {
      // Kept where a test can read it: a registration that fails silently means no install prompt
      // and nobody knows why.
      window.__swError = String(error && error.message ? error.message : error);
    });
  }

  // The line the page says about itself, kept so a redraw can put it back.
  //
  // Every five seconds the page fetches the sealed payload again and swaps it in, and that payload carries its
  // own copy of this line - so a sentence written once at startup was wiped by the next redraw and the phone sat
  // on "checking this browser for a signing key" for ever while the page underneath worked. The test that waits
  // for this line is what caught it; the fix is that the page remembers what it last said and says it again
  // after every draw.
  var lastStatus = null;

  function say(text) {
    lastStatus = text;
    var status = document.getElementById('key-state');
    if (status) { status.textContent = text; }
  }

  if (!window.crypto || !window.crypto.subtle || !window.indexedDB) {
    var app = document.getElementById('app');
    if (app) { app.textContent = 'This browser cannot decrypt this page, so it cannot show it. Use a current browser.'; }
    return;
  }

  var INFO = new window.TextEncoder().encode('bridge-mobile-state-v1');

  // Every call this page makes carries the header a tunnel looks for. Without it a free-tier tunnel
  // answers a fetch with its own warning page - HTTP 200, text/html - and the page sits on a
  // skeleton with nothing to show and nothing to say. It means nothing to any other host.
  function ask(url, options) {
    var settings = options || {};
    var headers = settings.headers || {};
    headers['ngrok-skip-browser-warning'] = 'true';
    settings.headers = headers;
    settings.credentials = 'same-origin';
    return window.fetch(url, settings);
  }


  function openDb() {
    return new Promise(function (resolve, reject) {
      var request = window.indexedDB.open('bridge-mobile', 1);
      request.onupgradeneeded = function () { request.result.createObjectStore('keys'); };
      request.onsuccess = function () { resolve(request.result); };
      request.onerror = function () { reject(request.error); };
    });
  }

  function readKey(db, name) {
    return new Promise(function (resolve, reject) {
      var request = db.transaction('keys', 'readonly').objectStore('keys').get(name);
      request.onsuccess = function () { resolve(request.result || null); };
      request.onerror = function () { reject(request.error); };
    });
  }

  function writeKey(db, name, value) {
    return new Promise(function (resolve, reject) {
      var request = db.transaction('keys', 'readwrite').objectStore('keys').put(value, name);
      request.onsuccess = function () { resolve(value); };
      request.onerror = function () { reject(request.error); };
    });
  }

  function toBase64Url(bytes) {
    var binary = '';
    for (var i = 0; i < bytes.length; i++) { binary += String.fromCharCode(bytes[i]); }
    return window.btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  }

  function fromBase64Url(text) {
    var normal = String(text).replace(/-/g, '+').replace(/_/g, '/');
    while (normal.length % 4) { normal += '='; }
    var binary = window.atob(normal);
    var bytes = new Uint8Array(binary.length);
    for (var i = 0; i < binary.length; i++) { bytes[i] = binary.charCodeAt(i); }
    return bytes;
  }

  // Two keys, on purpose. One signs approvals and is ECDSA; the other is what this page's own
  // contents are encrypted to, and it is ECDH because a signing key cannot derive a secret. Both
  // are made in this browser with extractable:false, so neither private half can leave it.
  function ensureSigningKey(db) {
    return readKey(db, 'signing').then(function (stored) {
      if (stored && stored.pair && stored.pair.privateKey) { return stored; }
      return window.crypto.subtle
        .generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign', 'verify'])
        .then(function (pair) {
          return window.crypto.subtle.exportKey('jwk', pair.publicKey).then(function (jwk) {
            var record = { pair: pair, jwk: { kty: jwk.kty, crv: jwk.crv, x: jwk.x, y: jwk.y } };
            return writeKey(db, 'signing', record);
          });
        });
    });
  }

  function ensureStateKey(db) {
    return readKey(db, 'state').then(function (stored) {
      if (stored && stored.pair && stored.pair.privateKey) { return stored; }
      return window.crypto.subtle
        .generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits'])
        .then(function (pair) {
          return window.crypto.subtle.exportKey('jwk', pair.publicKey).then(function (jwk) {
            var record = { pair: pair, jwk: { kty: jwk.kty, crv: jwk.crv, x: jwk.x, y: jwk.y } };
            return writeKey(db, 'state', record);
          });
        });
    });
  }

  // A registration that is not accepted says so with its status and the first words of the body.
  // Without that, a refused registration looked like a successful one and the page retried for ever
  // with nothing to read - which is what a phone did, nine times in ninety seconds.
  function mustAccept(url, record, what) {
    return ask(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'same-origin',
      body: JSON.stringify(record.jwk)
    }).then(function (response) {
      if (response.ok) { return true; }
      return response.text().then(function (text) {
        throw new Error(what + ' was refused: HTTP ' + response.status + ' '
          + String(text || '').replace(/\s+/g, ' ').slice(0, 120));
      });
    });
  }

  function registerSigningKey(record) { return mustAccept('/m/key', record, 'the signing key'); }
  function registerStateKey(record) { return mustAccept('/m/statekey', record, 'the page key'); }

  function answer(record, id, nonce, decision) {
    var message = id + '.' + nonce + '.' + decision;
    var data = new window.TextEncoder().encode(message);
    return window.crypto.subtle
      .sign({ name: 'ECDSA', hash: 'SHA-256' }, record.pair.privateKey, data)
      .then(function (signature) {
        return ask('/m/approve/' + window.encodeURIComponent(id), {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          credentials: 'same-origin',
          body: JSON.stringify({ decision: decision, signature: toBase64Url(new Uint8Array(signature)) })
        });
      });
  }

  // The page arrives sealed: an ephemeral key from the bridge, a shared secret only this browser
  // can derive, and AES-256-GCM over the contents. Nothing in it is readable in transit, and a
  // modified envelope fails to decrypt instead of showing something false.
  function open(envelope, record) {
    if (!envelope || envelope.alg !== 'ECDH-ES-256-GCM' || !envelope.epk) {
      throw new Error('unknown envelope');
    }
    var epk = { kty: envelope.epk.kty, crv: envelope.epk.crv, x: envelope.epk.x, y: envelope.epk.y, ext: true };
    return window.crypto.subtle
      .importKey('jwk', epk, { name: 'ECDH', namedCurve: 'P-256' }, false, [])
      .then(function (publicKey) {
        return window.crypto.subtle.deriveBits({ name: 'ECDH', public: publicKey }, record.pair.privateKey, 256);
      })
      .then(function (shared) {
        return window.crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']);
      })
      .then(function (ikm) {
        return window.crypto.subtle.deriveKey(
          { name: 'HKDF', hash: 'SHA-256', salt: new Uint8Array(0), info: INFO },
          ikm, { name: 'AES-GCM', length: 256 }, false, ['decrypt']);
      })
      .then(function (key) {
        return window.crypto.subtle.decrypt(
          { name: 'AES-GCM', iv: fromBase64Url(envelope.iv) }, key, fromBase64Url(envelope.ct));
      })
      .then(function (plain) { return new window.TextDecoder().decode(plain); });
  }

  function draw(html) {
    var host = document.getElementById('app');
    if (!host) { return; }
    // Never swap the page out from under a finger: while an answer is in flight the redraw waits
    // for the next tick, and the scroll position is kept so a refresh does not jump to the top.
    // The flag is cleared as soon as the answer lands, so the redraw that removes the answered
    // button is not blocked by the very button it is removing.
    if (answering) { return; }
    var scroll = window.scrollY || 0;
    // The contents are the server's own rendered and escaped output, sealed and authenticated on
    // the way here; the phone never builds any of it. Assigning it is the one place this page
    // writes markup, and what it writes was decrypted with a key only this browser holds.
    host.innerHTML = html;
    // The shell draws a skeleton until the first sealed payload lands; the moment it does, the
    // page stops claiming to be loading, which is also what the error path below looks for.
    host.removeAttribute('data-loading');
    host.setAttribute('aria-busy', 'false');
    if (scroll) { window.scrollTo(0, scroll); }
    // The switch lives inside the sealed payload, so it only exists after a draw. Painting its state
    // once at startup ran before the card was on the page and left the line saying "checking this
    // browser" for ever - which the browser test caught.
    paintNotifyState();
    // Said again, because the payload that just landed brought its own copy of this line with it.
    if (lastStatus) { say(lastStatus); }
    // The header's height is what the section bar has to clear, and it depends on the phone's own font
    // metrics: 58 pixels was 15 short on the runner. Measured after every draw, because a heading that
    // wraps changes it. The stylesheet keeps 73 as the fallback for the first paint.
    var headerBar = document.querySelector('header.bar');
    if (headerBar) {
      document.documentElement.style.setProperty('--header-h', Math.round(headerBar.getBoundingClientRect().height) + 'px');
    }
    // Anything that has to look at the markup that was just drawn - a label on a button, the link a
    // composer builds - runs here. Handlers that only delegate to the document do not need this;
    // anything that binds to an element does, because every draw replaces those elements.
    if (window.bridgeAfterDraw) { try { window.bridgeAfterDraw(); } catch (error) { } }
    // A notification that opened at /m#waiting or /m#commands should land on that card, and the card
    // only exists now.
    var anchor = (window.location.hash || '').replace('#', '');
    if (anchor) {
      var target = document.getElementById(anchor);
      if (target && target.scrollIntoView) { target.scrollIntoView({ block: 'start' }); }
    }
  }

  var answering = false;
  var db = openDb();
  var signing = db.then(ensureSigningKey);
  var state = db.then(ensureStateKey);

  var ready = Promise.all([signing, state]).then(function (keys) {
    return registerSigningKey(keys[0]).then(function () {
      return registerStateKey(keys[1]);
    }).then(function () {
      return { signing: keys[0], state: keys[1] };
    });
  });

  function refresh(keys) {
    // The skip header is for a tunnel that puts a warning page in front of a browser: without it a
    // fetch gets that page back instead of the bridge's answer, which is exactly what left a phone
    // sitting on a skeleton. It means nothing to any other host.
    return ask('/m/state.json').then(function (response) {
      if (response.status === 409) {
        // This session has no state key yet (a fresh pairing, or the browser cleared storage). One
        // retry, not a loop: a key the bridge keeps refusing is a fault to report, not to hammer.
        if (keys.retried) {
          throw new Error('the bridge still has no page key for this session after registering one. '
            + 'Reload once; if it happens again the session is stale - pair the phone again.');
        }
        keys.retried = true;
        return registerStateKey(keys.state).then(function () { return refresh(keys); });
      }
      if (response.status === 503) {
        // The core is starting or restarting, and the bridge says so with 503. That is not this phone's
        // fault and it is not a broken page: wait, and keep what is already drawn instead of painting a
        // failure over a page that works. Bounded, because a core that never comes back is a fault to
        // report rather than to poll for ever.
        keys.busy = (keys.busy || 0) + 1;
        if (keys.busy > 30) {
          throw new Error('the bridge core is not answering (503 for a minute). The bridge is up; its core '
            + 'is not. Reload once it is, or restart the bridge.');
        }
        say('The bridge is starting up; catching up in a moment.');
        return new Promise(function (resolve) { window.setTimeout(resolve, 2000); })
          .then(function () { return refresh(keys); });
      }
      if (response.status === 429) {
        // Busy is not broken. The bridge asked this phone to slow down; wait what it asked for and
        // try again rather than painting an error over a page that is about to work.
        var wait = parseInt(response.headers.get('Retry-After') || '2', 10);
        if (!isFinite(wait) || wait < 1) { wait = 2; }
        say('The bridge is busy; catching up in a moment.');
        return new Promise(function (resolve) { window.setTimeout(resolve, Math.min(30, wait) * 1000); })
          .then(function () { return refresh(keys); });
      }
      if (response.status === 401) {
        // Not an error: this browser has no session yet. Say what to do instead of painting a failure
        // over a page that is waiting for the one-time link from the dashboard.
        throw new Error('this phone is not paired yet - open the pairing link the dashboard showed you');
      }
      if (response.status === 404) {
        throw new Error('the phone page is off on the bridge - turn it on in the dashboard under '
          + 'Pairing & Access');
      }
      if (!response.ok) { throw new Error('the bridge answered ' + response.status); }
      // Read it as text first. A tunnel that intercepts the request answers 200 with its own HTML
      // page, and response.json() on that is a parse error with no story in it - the phone showed a
      // skeleton and nothing else. This says what happened instead.
      return response.text().then(function (text) {
        var envelope = null;
        try { envelope = JSON.parse(text); } catch (error) { envelope = null; }
        if (!envelope) {
          throw new Error('this address answered with a web page instead of the bridge\'s data. '
            + 'Open it once in this browser, tap through any warning it shows, then reload.');
        }
        return open(envelope, keys.state).then(draw);
      });
    });
  }

  function paintNotifyState() {
    var line = document.getElementById('notify-state');
    var button = document.getElementById('notify-on');
    if (!line || !button) { return; }
    if (!('Notification' in window) || !('PushManager' in window)) {
      line.textContent = 'This browser cannot show notifications.';
      button.style.display = 'none';
      return;
    }
    if (window.Notification.permission === 'granted') {
      line.textContent = 'On. This phone is told when a request is waiting, when the computer answers, and when a task finishes.';
      button.style.display = 'none';
    } else if (window.Notification.permission === 'denied') {
      line.textContent = 'Off, and this browser will not ask again. Turn notifications back on in the browser settings for this page.';
      button.style.display = 'none';
    } else {
      line.textContent = 'Off. Nothing is sent to this phone until you turn this on.';
      button.style.display = '';
    }
  }

  window.bridgeTurnOnNotifications = function () {
    var button = document.getElementById('notify-on');
    if (button) { button.disabled = true; }
    window.Notification.requestPermission().then(function (permission) {
      if (button) { button.disabled = false; }
      if (permission !== 'granted') { paintNotifyState(); return; }
      return ask('/m/push/key')
        .then(function (response) { return response.ok ? response.json() : null; })
        .then(function (answer) {
          if (!answer || !answer.key) { return; }
          var raw = window.atob(answer.key.replace(/-/g, '+').replace(/_/g, '/'));
          var key = new Uint8Array(raw.length);
          for (var i = 0; i < raw.length; i++) { key[i] = raw.charCodeAt(i); }
          return navigator.serviceWorker.ready.then(function (registration) {
            return registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
          }).then(function (subscription) {
            var json = subscription.toJSON();
            return ask('/m/push', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              credentials: 'same-origin',
              body: JSON.stringify({ endpoint: json.endpoint, keys: json.keys })
            });
          });
        })
        .then(paintNotifyState);
    }).catch(function () { if (button) { button.disabled = false; } });
  };

  // What the handoff button will do, said on the button. A phone with a share sheet gets one tap;
  // everything else gets the clipboard. It runs after every draw, because the card it labels arrives
  // with the sealed payload - the version that ran once at load found nothing and labelled nothing.
  function labelHandoff() {
    var button = document.getElementById('copy-handoff');
    var hint = document.getElementById('handoff-hint');
    if (!button || !navigator.share) { return; }
    button.textContent = 'Send the line';
    if (hint) { hint.textContent = 'Send it to the agent you talk to - the share sheet has it.'; }
  }

  // The composer's second way out: the same text as a Telegram share link, built from what is in the
  // box. The bot's username is public - it is an address, not a secret - and the text is the owner's
  // own words. Nothing else travels in it.
  var TELEGRAM_BOT = 'instinct_telegram_bot';
  // A URL has a practical ceiling, and an Arabic character is six bytes once encoded: the limit is on
  // the encoded form, so the cut happens where the encoded text would overflow rather than at a
  // character count that means something else in another language.
  var TELEGRAM_URL_LIMIT = 3500;

  function telegramText(text) {
    // Code points, not code units: cutting an emoji in half leaves two replacement characters and a
    // message that reads as corruption.
    var points = Array.from(text);
    var kept = '';
    var encoded = '';
    for (var index = 0; index < points.length; index++) {
      var piece = encodeURIComponent(points[index]);
      if (encoded.length + piece.length > TELEGRAM_URL_LIMIT) {
        return { text: kept + '…', truncated: true };
      }
      encoded += piece;
      kept += points[index];
    }
    return { text: kept, truncated: false };
  }

  function updateTelegramLink() {
    var box = document.querySelector('#commands textarea[name="text"]');
    var link = document.getElementById('send-telegram');
    var note = document.getElementById('send-telegram-note');
    if (!box || !link) { return; }
    var text = box.value || '';
    if (!text.trim()) {
      link.hidden = true;
      link.setAttribute('href', '#');
      if (note) { note.textContent = ''; }
      return;
    }
    var fitted = telegramText(text);
    link.setAttribute('href', 'https://t.me/' + TELEGRAM_BOT + '?text=' + encodeURIComponent(fitted.text));
    link.hidden = false;
    if (note) {
      note.textContent = fitted.truncated
        ? 'Telegram takes the first ' + Array.from(fitted.text).length + ' characters; the queue keeps all of it.'
        : '';
    }
  }

  // Typing is the only thing that changes it, and the box is drawn and re-drawn, so this listens on
  // the document rather than on an element that may not exist yet.
  document.addEventListener('input', function (event) {
    if (event.target && event.target.name === 'text') { updateTelegramLink(); }
  });

  // The composer posts here rather than letting the browser navigate, for one reason: a refused instruction must not
  // cost the owner what he typed. The queue has a cap, and when it is reached the old behaviour replaced the page with
  // the refusal, so going back to the composer lost the text. Now the refusal is shown beside the box, the text stays in
  // it, and after one waiting instruction is answered the same text can be sent as it is.
  document.addEventListener('submit', function (event) {
    var form = event.target;
    if (!form || form.getAttribute('action') !== '/m/command') { return; }
    event.preventDefault();
    var box = form.querySelector('textarea[name="text"]');
    var note = document.getElementById('command-refusal');
    var typed = box ? box.value : '';
    var keep = function (sentence) {
      if (box) { box.value = typed; }
      if (note) { note.textContent = sentence; note.hidden = false; }
      updateTelegramLink();
    };
    fetch(form.getAttribute('action'), {
      method: 'POST',
      body: new FormData(form),
      credentials: 'same-origin'
    }).then(function (response) {
      // A taken instruction is a redirect back to the page, which is the list it now appears in.
      if (response.redirected || response.ok) {
        window.location.assign(response.url || '/m');
        return null;
      }
      return response.text().then(function (body) { return { body: body }; });
    }).then(function (refused) {
      if (!refused) { return; }
      keep((refused.body || '').trim() || 'The bridge did not take that instruction.');
    }).catch(function () {
      keep('The bridge did not answer, so the instruction was not sent. The text is still in the box.');
    });
  });

  window.bridgeAfterDraw = function () {
    labelHandoff();
    updateTelegramLink();
  };

  document.addEventListener('click', function (event) {
    if (event.target && event.target.id === 'notify-on') { window.bridgeTurnOnNotifications(); }
    // The handoff line. Clipboard access needs a secure origin, which this page is on both doors
    // (https on the local network, loopback on the machine). When it is refused - a browser that
    // wants a different gesture - the line is still on screen to select by hand.
    if (event.target && event.target.id === 'copy-handoff') {
      var button = event.target;
      var line = button.getAttribute('data-line') || '';
      var hint = document.getElementById('handoff-hint');
      function copied() {
        button.textContent = 'Copied';
        if (hint) { hint.textContent = 'Paste it into the agent you want to connect.'; }
      }
      function manual() {
        button.textContent = 'Select the line above and copy it';
      }
      function copyIt() {
        if (navigator.clipboard && navigator.clipboard.writeText) {
          navigator.clipboard.writeText(line).then(copied).catch(manual);
        } else { manual(); }
      }
      if (navigator.share) {
        navigator.share({ title: 'Instinct Bridge', text: line }).then(function () {
          button.textContent = 'Sent';
        }).catch(function () { copyIt(); });
      } else {
        copyIt();
      }
    }
  });

  ready.then(function (keys) {
    return refresh(keys).then(function () {
      say('This browser holds a signing key. Approvals you give here are signed with it.');
      paintNotifyState();
    });
  }).catch(function (error) {
    // Never leave the skeleton in place without a sentence. Whatever went wrong, the phone shows it,
    // and the page keeps retrying on its own tick.
    var host = document.getElementById('app');
    var reason = String(error && error.message ? error.message : error);
    if (host && host.getAttribute('data-loading') === '1') {
      host.removeAttribute('data-loading');
      host.setAttribute('aria-busy', 'false');
      host.textContent = 'This page did not load: ' + reason;
    }
    say('Not loaded yet: ' + reason);
  });

  document.addEventListener('click', function (event) {
    var button = event.target && event.target.closest ? event.target.closest('button[data-decision]') : null;
    if (!button) { return; }
    event.preventDefault();
    var id = button.getAttribute('data-id');
    var nonce = button.getAttribute('data-nonce');
    var decision = button.getAttribute('data-decision');
    button.disabled = true;
    answering = true;
    ready.then(function (keys) {
      return answer(keys.signing, id, nonce, decision).then(function (response) {
        return response.json().then(function (body) {
          answering = false;
          if (response.ok) { return refresh(keys); }
          say('The bridge refused that answer: ' + (body && body.error ? body.error : response.status));
          button.disabled = false;
        });
      });
    }).catch(function () {
      answering = false;
      say('That answer could not be signed or sent. Nothing was approved.');
      button.disabled = false;
    });
  });

  // Being woken is opt-in and quiet: the page asks once, and a refusal is remembered for this
  // browser so nobody is asked again on every visit. A push carries no text - the worker says only
  // that something is waiting - so nothing about this machine passes through the push service.
  function offerNotifications(keys) {
    try {
      if (!('Notification' in window) || !('PushManager' in window)) { return; }
      if (window.localStorage.getItem('bridge.push.asked') === '1') { return; }
      window.localStorage.setItem('bridge.push.asked', '1');
      window.Notification.requestPermission().then(function (permission) {
        if (permission !== 'granted') { return; }
        return ask('/m/push/key')
          .then(function (response) { return response.ok ? response.json() : null; })
          .then(function (answer) {
            if (!answer || !answer.key) { return; }
            var raw = window.atob(answer.key.replace(/-/g, '+').replace(/_/g, '/'));
            var applicationServerKey = new Uint8Array(raw.length);
            for (var i = 0; i < raw.length; i++) { applicationServerKey[i] = raw.charCodeAt(i); }
            return navigator.serviceWorker.ready.then(function (registration) {
              return registration.pushManager.subscribe({
                userVisibleOnly: true,
                applicationServerKey: applicationServerKey
              });
            }).then(function (subscription) {
              var json = subscription.toJSON();
              return ask('/m/push', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                credentials: 'same-origin',
                body: JSON.stringify({ endpoint: json.endpoint, keys: json.keys })
              });
            });
          });
      }).catch(function () { /* a phone that refuses is a phone that polls */ });
    } catch (error) { /* notifications are a convenience, never a requirement */ }
  }

  // The page refreshes itself: the contents are fetched again and redrawn, no reload, so the
  // sealed payload is the only thing that ever carries state.
  setInterval(function () {
    ready.then(refresh).catch(function () { /* the next tick tries again */ });
  }, 5000);
})();