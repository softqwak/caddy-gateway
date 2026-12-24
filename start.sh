#!/usr/bin/env sh
set -eu
cd "$(dirname "$0")"

if [ ! -f .env ]; then
  echo "Create .env from .env.example first" >&2
  exit 1
fi

edge_network=$(sed -n 's/^[[:space:]]*EDGE_NETWORK[[:space:]]*=[[:space:]]*//p' .env | tail -n 1 | tr -d '\r"'"'"'\')
edge_network=${edge_network:-gateway-edge-net}

if ! docker network ls --format '{{.Name}}' | grep -qx "$edge_network"; then
  docker network create "$edge_network" >/dev/null
fi

if [ "${1:-}" = "--ui" ]; then
  docker compose --env-file .env --profile ui up -d --build --wait --wait-timeout 180 gateway ui
else
  docker compose --env-file .env up -d --build --wait --wait-timeout 180 gateway
fi
