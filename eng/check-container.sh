#!/usr/bin/env bash
set -euo pipefail

export POSTGRES_PASSWORD
POSTGRES_PASSWORD="$(openssl rand -hex 24)"
export POSTGRES_MCP_PORT=0
project="postgresdatamcp-validation-$(openssl rand -hex 6)"
cleanup() {
  docker compose -p "$project" logs
  docker compose -p "$project" down --volumes
}
trap cleanup EXIT
docker compose -p "$project" up --build --detach --wait --wait-timeout 120
address="$(docker compose -p "$project" port mcp 8080)"
mkdir -p artifacts
curl --fail --retry 20 --retry-connrefused --retry-delay 1 \
  -D artifacts/mcp-headers.txt -o artifacts/mcp-initialize.txt \
  -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}' \
  "http://$address/mcp"
curl --fail -o /dev/null -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -H 'MCP-Protocol-Version: 2025-03-26' \
  -d '{"jsonrpc":"2.0","method":"notifications/initialized"}' "http://$address/mcp"
curl --fail -o artifacts/mcp-tools.txt -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -H 'MCP-Protocol-Version: 2025-03-26' \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}' "http://$address/mcp"
grep -q '"products_query"' artifacts/mcp-tools.txt
curl --fail -o artifacts/mcp-query.txt -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -H 'MCP-Protocol-Version: 2025-03-26' \
  -d '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"products_query","arguments":{}}}' "http://$address/mcp"
python3 -c 'import json; data=next(line[6:] for line in open("artifacts/mcp-query.txt") if line.startswith("data: ")); assert json.loads(data)["result"]["structuredContent"]["rows"] == []'
