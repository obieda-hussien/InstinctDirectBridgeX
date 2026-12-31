'use strict';
self.addEventListener('install', function () { self.skipWaiting(); });
self.addEventListener('activate', function (event) { event.waitUntil(self.clients.claim()); });
self.addEventListener('fetch', function () {
  // Nothing is cached, ever: this page shows live state, and a stored copy would outlive the
  // session that was allowed to see it.
});

// A push arrives with no payload on purpose: the bridge does not hand the push service a sentence to
// deliver. The worker fetches the sealed state, opens it with the key this browser made and never
// exported, and says what it found. So the notification cannot be stale in a way that matters,
// nothing about this machine travels through a third party, and the sentence can name the case:
// a request waiting for an answer, an answer to something the owner asked, or a task that finished.
var INFO = new TextEncoder().encode('bridge-mobile-state-v1');

function fromB64(text) {
  var normal = String(text).replace(/-/g, '+').replace(/_/g, '/');
  while (normal.length % 4) { normal += '='; }
  var binary = self.atob(normal);
  var bytes = new Uint8Array(binary.length);
  for (var i = 0; i < binary.length; i++) { bytes[i] = binary.charCodeAt(i); }
  return bytes;
}

function readStoredKey() {
  return new Promise(function (resolve) {
    var request = self.indexedDB.open('bridge-mobile', 1);
    request.onupgradeneeded = function () { request.result.createObjectStore('keys'); };
    request.onerror = function () { resolve(null); };
    request.onsuccess = function () {
      var db = request.result;
      var get = db.transaction('keys', 'readonly').objectStore('keys').get('state');
      get.onerror = function () { resolve(null); };
      get.onsuccess = function () { resolve(get.result || null); };
    };
  });
}

function unseal(envelope, record) {
  if (!envelope || envelope.alg !== 'ECDH-ES-256-GCM' || !envelope.epk || !record || !record.pair) {
    return Promise.reject(new Error('no key'));
  }
  var epk = { kty: envelope.epk.kty, crv: envelope.epk.crv, x: envelope.epk.x, y: envelope.epk.y, ext: true };
  return self.crypto.subtle
    .importKey('jwk', epk, { name: 'ECDH', namedCurve: 'P-256' }, false, [])
    .then(function (publicKey) {
      return self.crypto.subtle.deriveBits({ name: 'ECDH', public: publicKey }, record.pair.privateKey, 256);
    })
    .then(function (shared) { return self.crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']); })
    .then(function (ikm) {
      return self.crypto.subtle.deriveKey(
        { name: 'HKDF', hash: 'SHA-256', salt: new Uint8Array(0), info: INFO },
        ikm, { name: 'AES-GCM', length: 256 }, false, ['decrypt']);
    })
    .then(function (key) {
      return self.crypto.subtle.decrypt({ name: 'AES-GCM', iv: fromB64(envelope.iv) }, key, fromB64(envelope.ct));
    })
    .then(function (plain) { return new TextDecoder().decode(plain); });
}

// What the page is holding, in three numbers, so the worker can name the case without reading the
// page's text. It is inside the sealed payload like everything else.
function hint() {
  return readStoredKey()
    .then(function (record) {
      if (!record) { return null; }
      return self.fetch('/m/state.json', { credentials: 'same-origin',
        headers: { 'ngrok-skip-browser-warning': 'true' } })
        .then(function (response) { return response.ok ? response.json() : null; })
        .then(function (envelope) { return envelope ? unseal(envelope, record) : null; });
    })
    .then(function (html) {
      if (!html) { return null; }
      var tag = html.match(/<div id="hint"[^>]*>/);
      if (!tag) { return null; }
      var approval = /data-approval="(\d+)"/.exec(tag[0]);
      var answer = /data-answer="(\d+)"/.exec(tag[0]);
      return { approval: approval ? parseInt(approval[1], 10) : 0, answer: answer ? parseInt(answer[1], 10) : 0 };
    })
    .catch(function () { return null; });
}

self.addEventListener('push', function (event) {
  event.waitUntil(hint().then(function (found) {
    var title = 'Instinct Bridge';
    var body = 'Something on the bridge is waiting for you.';
    var url = '/m';
    if (found && found.approval > 0) {
      title = 'Needs your approval';
      body = found.approval === 1
        ? 'One request is waiting for your answer.'
        : found.approval + ' requests are waiting for your answer.';
      url = '/m#waiting';
    } else if (found && found.answer > 0) {
      title = 'The computer answered';
      body = 'Open the bridge to read what it found.';
      url = '/m#commands';
    } else if (found) {
      title = 'A task finished';
      body = 'Open the bridge to see how it went.';
    }
    return self.registration.showNotification(title, {
      body: body,
      tag: 'bridge',
      renotify: false,
      data: { url: url }
    });
  }));
});

self.addEventListener('notificationclick', function (event) {
  event.notification.close();
  var target = (event.notification.data && event.notification.data.url) || '/m';
  event.waitUntil(self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then(function (list) {
    for (var i = 0; i < list.length; i++) {
      if (list[i].url.indexOf(target) >= 0 && 'focus' in list[i]) { return list[i].focus(); }
    }
    return self.clients.openWindow(target);
  }));
});