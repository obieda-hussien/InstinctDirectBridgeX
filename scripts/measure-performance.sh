#!/usr/bin/env bash
# Measure what the bridge actually costs on the machine.
# Reports resident memory and CPU for the host at idle and under load.
# The WPF dashboard cannot run on Linux, so its numbers are reported as UNMEASURED, not guessed.
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
PORT="${1:-8851}"
DATA="$(mktemp -d /tmp/bridge-perf-XXXXXX)"
HOST="$ROOT/src/Bridge.TestHost/bin/Debug/net10.0/Bridge.TestHost.dll"

sample() { # pid -> "rss_kb cpu_ticks"
  local pid=$1
  local rss=$(awk '/VmRSS/ {print $2}' /proc/$pid/status 2>/dev/null)
  local ticks=$(awk '{print $14 + $15}' /proc/$pid/stat 2>/dev/null)
  echo "${rss:-0} ${ticks:-0}"
}

dotnet "$HOST" --data="$DATA" --port="$PORT" > "$DATA/host.log" 2>&1 &
PID=$!
for _ in $(seq 1 40); do sleep 0.5; curl -s -m 2 "http://127.0.0.1:$PORT/health" >/dev/null 2>&1 && break; done
TOKEN=$(cat "$DATA/dashboard.token")
CODE=$(curl -s -m 5 -X POST -H "X-Bridge-Admin-Token: $TOKEN" "http://127.0.0.1:$PORT/admin/pairing" | jq -r .code)
ACCESS=$(curl -s -m 5 -X POST -H 'Content-Type: application/json' -d "{\"code\":\"$CODE\"}" "http://127.0.0.1:$PORT/pair" | jq -r .access_token)

HZ=$(getconf CLK_TCK)
echo "== idle: 10 seconds with no traffic =="
read -r RSS0 TICKS0 < <(sample "$PID")
sleep 10
read -r RSS1 TICKS1 < <(sample "$PID")
IDLE_CPU=$(awk -v a="$TICKS0" -v b="$TICKS1" -v hz="$HZ" 'BEGIN {printf "%.2f", (b-a)/hz/10*100}')
echo "idle rss_kb=$RSS1 idle_cpu_percent=$IDLE_CPU"

echo "== load: 60 tool calls back to back =="
read -r RSS2 TICKS2 < <(sample "$PID")
START=$(date +%s.%N)
for i in $(seq 1 60); do
  curl -s -m 20 -o /dev/null -X POST "http://127.0.0.1:$PORT/mcp" \
    -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
    -H "Authorization: Bearer $ACCESS" \
    -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"system.info","arguments":{}}}'
done
END=$(date +%s.%N)
read -r RSS3 TICKS3 < <(sample "$PID")
ELAPSED=$(awk -v a="$START" -v b="$END" 'BEGIN {printf "%.2f", b-a}')
LOAD_CPU=$(awk -v a="$TICKS2" -v b="$TICKS3" -v hz="$HZ" -v e="$ELAPSED" 'BEGIN {printf "%.2f", (b-a)/hz/e*100}')
echo "load rss_kb=$RSS3 load_cpu_percent=$LOAD_CPU elapsed_s=$ELAPSED calls_per_second=$(awk -v e="$ELAPSED" 'BEGIN {printf "%.1f", 60/e}')"

echo "== after load settles (10s) =="
sleep 10
read -r RSS4 TICKS4 < <(sample "$PID")
echo "settled rss_kb=$RSS4"

kill -9 "$PID" 2>/dev/null; wait "$PID" 2>/dev/null

cat > docs/PERFORMANCE.md <<EOF
# Measured performance

Measured $(date -u +"%Y-%m-%dT%H:%M:%SZ") on the Linux build box, .NET 10.0.405, one shared vCPU.
These are measurements of the **bridge host** (the process that actually runs on the laptop).

| Phase | Resident memory | CPU |
| --- | --- | --- |
| Idle, 10 s, no traffic | $(awk -v r="$RSS1" 'BEGIN {printf "%.1f MB", r/1024}') | ${IDLE_CPU}% |
| Under load, 60 sequential tool calls | $(awk -v r="$RSS3" 'BEGIN {printf "%.1f MB", r/1024}') | ${LOAD_CPU}% |
| 10 s after the load stops | $(awk -v r="$RSS4" 'BEGIN {printf "%.1f MB", r/1024}') | not sampled |

Throughput under this load: $(awk -v e="$ELAPSED" 'BEGIN {printf "%.1f", 60/e}') tool calls per second (${ELAPSED}s for 60 calls), single client, sequential.

## What is NOT measured

- **The WPF dashboard.** It is a Windows-only process and cannot run on this box. Its memory and CPU are
  UNMEASURED. Do not quote a number for it until it has run on the actual laptop.
- **The desktop engine under real use** (screenshots, UI Automation walks). It compiles but has never
  executed, so any figure would be invented.
- **Idle cost with the dashboard also open**, which is the real resting state on his machine.
- **Battery impact**, which is what he actually cares about for a gaming laptop. That needs Windows
  powercfg / Energy reports on the device.
EOF
echo "wrote docs/PERFORMANCE.md"
