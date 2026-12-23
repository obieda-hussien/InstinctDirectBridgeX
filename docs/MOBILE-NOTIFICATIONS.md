# Waking the phone, without a third party reading anything

The page already tells the truth when it is open. This is how it tells the owner something happened when it
is not: **Web Push, with VAPID, sent by this bridge.**

## Why this path

- **No Firebase project, no account, no bill.** VAPID is the standard that lets a server sign its own push:
  the bridge holds a P-256 key, the browser hands the public half to the push service when the phone
  subscribes, and every send carries a short-lived ES256 JWT signed with the private half.
- **The push carries no payload.** A notification with text in it would mean either encrypting that text to
  the push service's key - a second crypto path to get wrong - or sending it in the clear. Instead the push
  is a doorbell: the service worker wakes, shows "something on the bridge is waiting for you", and the page
  fetches the sealed state and decrypts it in the browser. The push service learns that a phone was told
  something happened, and nothing about what.
- **The key is sealed.** `push-vapid.dpapi`, DPAPI under the current user, the same protection the transport
  identity has. On a platform without DPAPI the key is per run and nothing is written.

## The flow

1. The page asks once for notification permission (a refusal is remembered for that browser).
2. It fetches `GET /m/push/key` - the VAPID public key, session-gated like everything else on the page.
3. It subscribes through `PushManager` and posts `{endpoint, keys}` to `POST /m/push`. The subscription is
   bound to **the session's device**, never to a device id the caller names.
4. `PushNotifier` sweeps every ten seconds for two kinds of news, and pushes once for either:
   - **a request that is waiting and was not waiting before** - the owner's answer is needed;
   - **a top-level task that reached a final state** (`Completed`, `Failed`, `Canceled`) and was not final
     last sweep - keyed by id and state, so a failure retried into a success is news twice, and a batch's
     steps are not separate news.

   A `404`/`410` from the push service means the phone is gone, and the subscription is dropped.
5. The service worker's `push` handler shows one notification tagged `bridge` (five events in a minute are
   one notification), and a tap opens `/m`.

## What is refused, and where

- **An endpoint is a URL this bridge will POST to**, so it is the one place a caller-supplied string becomes
  an outbound request. `PushSubscriptionStore.RefusalFor` accepts only `https`, only an exact host from the
  push services browsers actually use, and no custom port. `127.0.0.1`, `169.254.169.254` and
  `fcm.googleapis.com.evil.example` are all refused, with tests.
- A device may hold at most four subscriptions; the list is capped at thirty-two.
- A subscription belongs to a session's device, so one phone cannot register another phone's endpoint.
