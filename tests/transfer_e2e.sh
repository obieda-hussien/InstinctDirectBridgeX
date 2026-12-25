#!/usr/bin/env bash
# The file transfer, end to end: a real sender process, the real sidecar, the real host, real bytes.
#
# Nothing here is mocked. The sender is the app's own jar in `--send` mode with its own key; the receiver is
# the bridge started from source with the sidecar jar next to it; the approval goes through the same admin API
# the dashboard uses. The three cases the owner asked for are the three cases asserted at the bottom, and the
# numbers are printed so they can be quoted rather than described.
#
# Usage: tests/transfer_e2e.sh   (from the repository root; needs java 17+ and dotnet)
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
WORK="$(mktemp -d)"
JAR="$ROOT/omni-sidecar/build/libs/omni-sidecar-all.jar"
DATA="$WORK/data"
SENDER="$WORK/sender"
INBOX="$DATA/inbox"
PORT=8791
OMNI_PORT=49401

say() { echo "[e2e] $*"; }
fail() { echo "[e2e] FAIL: $*" >&2; exit 1; }

[ -f "$JAR" ] || fail "the sidecar jar is missing; build it with: cd omni-sidecar && gradle fatJar"
mkdir -p "$DATA/omni" "$SENDER"

export BRIDGE_OMNI_JAVA="$(command -v java)"
export BRIDGE_OMNI_JAR="$JAR"
export BRIDGE_OMNI_PORT="$OMNI_PORT"
export BRIDGE_OMNI_BIND=127.0.0.1
export BRIDGE_OMNI_TRANSFER=1

cat > "$DATA/bridge.config.json" <<JSON
{
  "DataDirectory": "",
  "Server": { "BindAddress": "127.0.0.1", "Port": $PORT, "RequireHttps": false },
  "Mobile": { "Enabled": false }
}
JSON

say "sender key and fingerprint"
java -jar "$JAR" --send "$JAR" --to 127.0.0.1:1 --pin x --key "$SENDER/key.json" \
  --data "$SENDER/omni" --print-fingerprint > "$SENDER/fingerprint.json"
FP="$(sed -n 's/.*"value":"\([^"]*\)".*/\1/p' "$SENDER/fingerprint.json")"
[ -n "$FP" ] || fail "the sender did not print a fingerprint"
say "sender fingerprint $FP"

# The owner's approval, written the way the dashboard writes it: one line, fingerprint and tier.
printf '%s\ttrusted_partner\n' "$FP" > "$DATA/omni/pinned-fingerprints.txt"

say "starting the bridge"
dotnet run --project "$ROOT/src/Bridge.TestHost" -c Debug -- --data="$DATA" --port="$PORT" > "$WORK/host.log" 2>&1 &
HOST_PID=$!
trap 'kill $HOST_PID 2>/dev/null || true' EXIT

for _ in $(seq 1 90); do
  [ -f "$DATA/dashboard.token" ] && curl -sf -H "X-Bridge-Admin-Token: $(cat "$DATA/dashboard.token")" \
    "http://127.0.0.1:$PORT/admin/status" > /dev/null 2>&1 && break
  sleep 1
done
TOKEN="$(cat "$DATA/dashboard.token" 2>/dev/null || true)"
[ -n "$TOKEN" ] || { tail -40 "$WORK/host.log"; fail "the bridge never answered on $PORT"; }
say "bridge is up"

admin() { curl -sf -H "X-Bridge-Admin-Token: $TOKEN" "$@"; }

# One send, with the owner's approval handled the way the dashboard does it: the first attempt is refused with
# a request id, the request is approved, and the same transfer is retried.
send_with_approval() {
  local file="$1" id="$2"
  java -jar "$JAR" --send "$file" --to "127.0.0.1:$OMNI_PORT" --pin "$RECEIVER_FP" \
    --key "$SENDER/key.json" --data "$SENDER/omni" --transfer-id "$id" > "$WORK/send-1.json" 2>&1 || true
  local request
  request="$(admin "http://127.0.0.1:$PORT/admin/confirmations" | sed -n 's/.*"id":"\([a-f0-9]\{8\}\)".*/\1/p' | head -1)"
  if [ -n "$request" ]; then
    admin -X POST -H 'Content-Type: application/json' -d '{"approve":true}' \
      "http://127.0.0.1:$PORT/admin/confirmations/$request" > /dev/null || true
  fi
  java -jar "$JAR" --send "$file" --to "127.0.0.1:$OMNI_PORT" --pin "$RECEIVER_FP" \
    --key "$SENDER/key.json" --data "$SENDER/omni" --transfer-id "$id" > "$WORK/send-2.json" 2>&1 || true
  cat "$WORK/send-2.json"
}

say "the receiver's fingerprint, as the host reports it"
RECEIVER_FP="$(admin "http://127.0.0.1:$PORT/admin/omni/status" | sed -n 's/.*"fingerprint":"\([^"]*\)".*/\1/p')"
[ -n "$RECEIVER_FP" ] || fail "the host did not report a fingerprint"
say "receiver fingerprint $RECEIVER_FP"

say "case 1: a 1 KB file lands with a matching hash"
head -c 1024 /dev/urandom > "$WORK/small.bin"
WANT="$(sha256sum "$WORK/small.bin" | cut -d' ' -f1)"
send_with_approval "$WORK/small.bin" "e2e-small" > "$WORK/case1.json" || true
GOT="$(sha256sum "$INBOX/small.bin" 2>/dev/null | cut -d' ' -f1 || true)"
echo "[e2e] case1 sender: $(cat "$WORK/case1.json")"
echo "[e2e] case1 inbox: $(ls -l "$INBOX" 2>/dev/null | tail -n +2 || true)"
[ "$WANT" = "$GOT" ] || fail "case 1: the file did not land with the hash it was sent with (want $WANT got ${GOT:-none})"

say "case 2: an executable is refused by name"
cp "$WORK/small.bin" "$WORK/payload.exe"
send_with_approval "$WORK/payload.exe" "e2e-exe" > "$WORK/case2.json" || true
echo "[e2e] case2 sender: $(cat "$WORK/case2.json")"
grep -q 'name_refused' "$WORK/case2.json" || fail "case 2: an .exe was not refused"
[ ! -e "$INBOX/payload.exe" ] || fail "case 2: the .exe reached the inbox"

say "case 3: the same name twice does not overwrite"
FIRST_HASH="$(sha256sum "$INBOX/small.bin" | cut -d' ' -f1)"
# The same name, different bytes: the second one has to land beside the first, never on top of it.
mkdir -p "$WORK/small-again"
head -c 2048 /dev/urandom > "$WORK/small-again/small.bin"
send_with_approval "$WORK/small-again/small.bin" "e2e-second" > "$WORK/case3.json" || true
echo "[e2e] case3 sender: $(cat "$WORK/case3.json")"
echo "[e2e] case3 inbox: $(ls -l "$INBOX" | tail -n +2)"
[ "$(sha256sum "$INBOX/small.bin" | cut -d' ' -f1)" = "$FIRST_HASH" ] || fail "case 3: the first file changed"
[ -e "$INBOX/small (2).bin" ] || fail "case 3: the second file did not land as 'small (2).bin'"
[ "$(sha256sum "$INBOX/small (2).bin" | cut -d' ' -f1)" != "$FIRST_HASH" ] || fail "case 3: the second file is a copy of the first"

say "case 4: a trusted partner asks what the machine is"
java -jar "$JAR" --ask desktop.info --to "127.0.0.1:$OMNI_PORT" --pin "$RECEIVER_FP" \
  --key "$SENDER/key.json" --data "$SENDER/omni" > "$WORK/case4.json" 2>&1 || true
echo "[e2e] case4: $(cat "$WORK/case4.json")"
# The answer is JSON inside a JSON field, so its quotes arrive escaped: match the shape, not the raw text.
grep -q '"answer":"{' "$WORK/case4.json" || fail "case 4: desktop.info did not answer"
grep -q 'platform' "$WORK/case4.json" || fail "case 4: desktop.info answered without a platform"

say "case 5: a folder listing asks first, then lists the folder that was named"
mkdir -p "$HOME/Downloads"
echo "a file the owner has" > "$HOME/Downloads/e2e-note.txt"
LISTING_ID="e2e-folders"
java -jar "$JAR" --ask desktop.folders --payload "{\"path\":\"Downloads\"}" --to "127.0.0.1:$OMNI_PORT" \
  --pin "$RECEIVER_FP" --key "$SENDER/key.json" --data "$SENDER/omni" > "$WORK/case5-first.json" 2>&1 || true
echo "[e2e] case5 first attempt: $(cat "$WORK/case5-first.json")"
grep -q 'approval_required' "$WORK/case5-first.json" || fail "case 5: a folder listing did not ask the owner first"
REQUEST="$(admin "http://127.0.0.1:$PORT/admin/confirmations" | sed -n 's/.*"id":"\([a-f0-9]\{8\}\)".*/\1/p' | head -1)"
[ -n "$REQUEST" ] || fail "case 5: no approval request was created"
admin -X POST -H 'Content-Type: application/json' -d '{"approve":true}' \
  "http://127.0.0.1:$PORT/admin/confirmations/$REQUEST" > /dev/null || true
java -jar "$JAR" --ask desktop.folders --payload "{\"path\":\"Downloads\"}" --to "127.0.0.1:$OMNI_PORT" \
  --pin "$RECEIVER_FP" --key "$SENDER/key.json" --data "$SENDER/omni" > "$WORK/case5.json" 2>&1 || true
echo "[e2e] case5 after approval: $(cat "$WORK/case5.json")"
grep -q 'e2e-note.txt' "$WORK/case5.json" || fail "case 5: the listing did not name the file that is there"

say "case 6: a folder outside the allowed ones is refused"
java -jar "$JAR" --ask desktop.folders --payload "{\"path\":\"/etc\"}" --to "127.0.0.1:$OMNI_PORT" \
  --pin "$RECEIVER_FP" --key "$SENDER/key.json" --data "$SENDER/omni" > "$WORK/case6.json" 2>&1 || true
echo "[e2e] case6: $(cat "$WORK/case6.json")"
grep -q 'outside_the_allowed_folders' "$WORK/case6.json" || fail "case 6: a listing outside the allowed folders was not refused"

say "case 7: a screenshot asks the owner first, and a refusal captures nothing"
java -jar "$JAR" --ask desktop.screenshot --to "127.0.0.1:$OMNI_PORT" --pin "$RECEIVER_FP" \
  --key "$SENDER/key.json" --data "$SENDER/omni" > "$WORK/case7-first.json" 2>&1 || true
echo "[e2e] case7 first attempt: $(cat "$WORK/case7-first.json")"
grep -q 'approval_required' "$WORK/case7-first.json" || fail "case 7: a screenshot did not ask the owner first"
# The answer is JSON inside a JSON field, so its quotes are escaped in the file: match them literally.
if grep -F -q '\"ok\":true' "$WORK/case7-first.json"; then fail "case 7: an unapproved screenshot answered ok"; fi
SHOTS="$HOME/.local/share/InstinctDirectBridgeX/screenshots"
[ ! -d "$SHOTS" ] || [ -z "$(ls -A "$SHOTS" 2>/dev/null)" ] || fail "case 7: an unapproved screenshot left a file"

say "case 8: after the owner approves, the capture runs and says where the picture is"
REQUEST="$(admin "http://127.0.0.1:$PORT/admin/confirmations" | sed -n 's/.*"id":"\([a-f0-9]\{8\}\)".*/\1/p' | head -1)"
[ -n "$REQUEST" ] || fail "case 8: no approval request was created for the screenshot"
admin -X POST -H 'Content-Type: application/json' -d '{"approve":true}' \
  "http://127.0.0.1:$PORT/admin/confirmations/$REQUEST" > /dev/null || true
java -jar "$JAR" --ask desktop.screenshot --to "127.0.0.1:$OMNI_PORT" --pin "$RECEIVER_FP" \
  --key "$SENDER/key.json" --data "$SENDER/omni" > "$WORK/case8.json" 2>&1 || true
echo "[e2e] case8 after approval: $(cat "$WORK/case8.json")"
if [ "$(uname -s)" = "Linux" ]; then
  # This runner has no Windows desktop. The approved capture still has to answer cleanly instead of failing,
  # which is what makes the capability safe to ship to a machine that turns out to have no screen.
  grep -q 'no_screen' "$WORK/case8.json" || fail "case 8: an approved capture on a screenless host did not say so"
else
  grep -F -q '\"ok\":true' "$WORK/case8.json" || fail "case 8: the approved capture did not answer ok"
  grep -q 'screenshots' "$WORK/case8.json" || fail "case 8: the capture did not say where the picture is"
fi

say "journal rows"
admin "http://127.0.0.1:$PORT/admin/transfers" | tee "$WORK/journal.json"

say "PASS"
