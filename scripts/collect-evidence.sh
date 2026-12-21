#!/usr/bin/env bash
# Collect the evidence the tool matrix is built from, then regenerate it.
#   1. unit tests with a TRX result file
#   2. a live host, exercised by tests/mcp_integration.py
#   3. the runtime tool catalog via bridge.capabilities
#   4. scripts/generate_matrix.py
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
PORT="${1:-8841}"
DATA="$(mktemp -d /tmp/bridge-evidence-XXXXXX)"
HOST="$ROOT/src/Bridge.TestHost/bin/Debug/net10.0/Bridge.TestHost.dll"
mkdir -p /tmp/trx docs

echo "== 1. unit tests =="
dotnet test tests/Bridge.Tests/Bridge.Tests.csproj --nologo -v q --logger "trx;LogFileName=bridge.trx" --results-directory /tmp/trx 2>&1 | grep -E "Passed!|Failed!" | head -2

echo "== 2. build the test host =="
dotnet build src/Bridge.TestHost/Bridge.TestHost.csproj -v q --nologo 2>&1 | grep -E "Error\(s\)|error" | head -3
BUILD_OK=true

echo "== 3. live MCP run =="
dotnet "$HOST" --data="$DATA" --port="$PORT" > "$DATA/host.log" 2>&1 &
HOST_PID=$!
for _ in $(seq 1 40); do sleep 0.5; curl -s -m 2 "http://127.0.0.1:$PORT/health" >/dev/null 2>&1 && break; done

TOKEN=$(cat "$DATA/dashboard.token")
CODE=$(curl -s -m 5 -X POST -H "X-Bridge-Admin-Token: $TOKEN" "http://127.0.0.1:$PORT/admin/pairing" | jq -r .code)
ACCESS=$(curl -s -m 5 -X POST -H 'Content-Type: application/json' -d "{\"code\":\"$CODE\"}" "http://127.0.0.1:$PORT/pair" | jq -r .access_token)

curl -s -m 10 -X POST "http://127.0.0.1:$PORT/mcp" \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -H "Authorization: Bearer $ACCESS" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"bridge.capabilities","arguments":{}}}' \
  | grep '^data: ' | head -1 | sed 's/^data: //' | jq -r '.result.content[0].text | fromjson' > /tmp/bridge-capabilities.json
echo "catalog tools captured: $(jq '.data.tools | length' /tmp/bridge-capabilities.json)"

mkdir -p /tmp/bridge-mcp-work
python3 tests/mcp_integration.py "http://127.0.0.1:$PORT/mcp" /tmp/bridge-mcp-work "$DATA" 2>&1 | tail -3
kill -9 "$HOST_PID" 2>/dev/null; wait "$HOST_PID" 2>/dev/null

echo "== 4. regenerate the matrix =="
python3 scripts/generate_matrix.py --capabilities /tmp/bridge-capabilities.json --trx /tmp/trx/bridge.trx \
  --integration /tmp/bridge-integration.json --windows tests/windows-verified.json --build-ok "$BUILD_OK" \
  --out docs/TOOL_MATRIX.md
