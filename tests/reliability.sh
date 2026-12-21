#!/usr/bin/env bash
# Reliability checks that must pass before a release.
#   1. five concurrent MCP calls from separate sessions all return inside a bound
#   2. a durable task interrupted by a hard kill is reconciled on restart, never replayed
#   3. a batch over the wire records one child per step
# Usage: tests/reliability.sh [port]
set -u

PORT="${1:-8831}"
DATA="$(mktemp -d /tmp/bridge-rel-XXXXXX)"
HOST="$(cd "$(dirname "$0")/.." && pwd)/src/Bridge.TestHost/bin/Debug/net10.0/Bridge.TestHost.dll"
PASS=0
FAIL=0

say() { printf '%s\n' "$*"; }
check() { if [ "$2" = "1" ]; then say "PASS $1"; PASS=$((PASS+1)); else say "FAIL $1 :: $3"; FAIL=$((FAIL+1)); fi; }

start_host() {
  dotnet "$HOST" --data="$DATA" --port="$PORT" > "$DATA/host.log" 2>&1 &
  HOST_PID=$!
  for _ in $(seq 1 40); do
    sleep 0.5
    if curl -s -m 2 "http://127.0.0.1:$PORT/health" > /dev/null 2>&1; then return 0; fi
  done
  say "host did not start; log:"; tail -20 "$DATA/host.log"; return 1
}

stop_host() { [ -n "${HOST_PID:-}" ] && kill -9 "$HOST_PID" 2>/dev/null; wait "$HOST_PID" 2>/dev/null; }

start_host || exit 1

TOKEN=$(cat "$DATA/dashboard.token")
CODE=$(curl -s -m 5 -X POST -H "X-Bridge-Admin-Token: $TOKEN" "http://127.0.0.1:$PORT/admin/pairing" | jq -r .code)
ACCESS=$(curl -s -m 5 -X POST -H 'Content-Type: application/json' -d "{\"code\":\"$CODE\"}" "http://127.0.0.1:$PORT/pair" | jq -r .access_token)
[ -n "$ACCESS" ] && [ "$ACCESS" != "null" ] || { say "could not pair"; stop_host; exit 1; }

call() {
  curl -s -m 25 -X POST "http://127.0.0.1:$PORT/mcp" \
    -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
    -H "Authorization: Bearer $ACCESS" -d "$1" \
    | grep '^data: ' | head -1 | sed 's/^data: //' | jq -r '.result.content[0].text'
}

say "== 1. five concurrent calls from separate sessions =="
PIDS=""
for i in 1 2 3 4 5; do
  curl -s -m 20 -o "$DATA/c$i.txt" -w "%{http_code} %{time_total}\n" \
    -X POST "http://127.0.0.1:$PORT/mcp" \
    -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
    -H "Authorization: Bearer $ACCESS" \
    -d "{\"jsonrpc\":\"2.0\",\"id\":$i,\"method\":\"tools/call\",\"params\":{\"name\":\"shell.run\",\"arguments\":{\"command\":\"echo concurrent-$i\"}}}" \
    > "$DATA/t$i.txt" &
  eval "P$i=$!"
done
wait $P1 $P2 $P3 $P4 $P5
CONC_OK=1; DETAIL=""
for i in 1 2 3 4 5; do
  read -r CODE_HTTP SECONDS_USED < "$DATA/t$i.txt"
  BODY=$(grep -c "concurrent-$i" "$DATA/c$i.txt" 2>/dev/null || echo 0)
  DETAIL="$DETAIL req$i=$CODE_HTTP/${SECONDS_USED}s/body=$BODY"
  if [ "$CODE_HTTP" != "200" ] || [ "$BODY" -lt 1 ] || ! awk -v t="$SECONDS_USED" 'BEGIN{exit !(t<10)}'; then CONC_OK=0; fi
done
check "five concurrent calls all returned 200 with their own output inside 10s" "$CONC_OK" "$DETAIL"

say "== 2. batch over the wire =="
BATCH=$(call '{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"tasks.batch","arguments":{"steps_json":"[{\"tool\":\"shell.run\",\"arguments\":{\"command\":\"echo one\"}},{\"tool\":\"filesystem.write_text\",\"arguments\":{\"path\":\"'"$DATA"'/batch.txt\",\"content\":\"x\"}}]","idempotency_key":"rel-batch"}}}')
BATCH_STATE=$(printf '%s' "$BATCH" | jq -r .data.state 2>/dev/null)
BATCH_STEPS=$(printf '%s' "$BATCH" | jq -r '[.data.steps[]] | length' 2>/dev/null)
[ "$BATCH_STATE" = "Completed" ] && [ "$BATCH_STEPS" = "2" ] && check "batch completed with two child tasks" 1 "" \
  || check "batch completed with two child tasks" 0 "state=$BATCH_STATE steps=$BATCH_STEPS"

say "== 3. hard kill mid-task, then restart and reconcile =="
call '{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"tasks.start","arguments":{"tool":"shell.run","arguments_json":"{\"command\":\"sleep 40\"}","idempotency_key":"rel-kill"}}}' > "$DATA/long.txt" 2>&1 &
LONG=$!
sleep 4
stop_host
wait "$LONG" 2>/dev/null
say "   host killed while the task was running"
start_host || exit 1
TOKEN=$(cat "$DATA/dashboard.token")
STATE=$(curl -s -m 5 -H "X-Bridge-Admin-Token: $TOKEN" "http://127.0.0.1:$PORT/admin/tasks" | jq -r '[.[] | select(.toolName=="shell.run")][0].state')
ERR=$(curl -s -m 5 -H "X-Bridge-Admin-Token: $TOKEN" "http://127.0.0.1:$PORT/admin/tasks" | jq -r '[.[] | select(.toolName=="shell.run")][0].error // ""')
[ "$STATE" = "Unknown" ] && check "interrupted mutating task became Unknown after restart" 1 "" \
  || check "interrupted mutating task became Unknown after restart" 0 "state=$STATE"
printf '%s' "$ERR" | grep -qi "may or may not" && check "its error explains the uncertainty" 1 "" \
  || check "its error explains the uncertainty" 0 "$ERR"

RECOVER=$(curl -s -m 5 -X POST -H "X-Bridge-Admin-Token: $TOKEN" "http://127.0.0.1:$PORT/admin/tasks" 2>/dev/null)
RESOLVED=$(curl -s -m 10 -X POST "http://127.0.0.1:$PORT/mcp" -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' -H "Authorization: Bearer $ACCESS" \
  -d '{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"tasks.list","arguments":{"limit":5}}}' | grep '^data: ' | head -1 | sed 's/^data: //' | jq -r '.result.content[0].text | fromjson | .data.tasks[0].state')
[ "$RESOLVED" = "Unknown" ] && check "tasks.list also reports the uncertain task" 1 "" \
  || check "tasks.list also reports the uncertain task" 0 "state=$RESOLVED"

stop_host
say ""
say "SUMMARY: $PASS passed, $FAIL failed"
[ "$FAIL" -eq 0 ] || exit 1
