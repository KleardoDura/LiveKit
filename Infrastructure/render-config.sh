#!/usr/bin/env bash
#
# Renders config/*.template into the real config files by substituting
# variables from .env. Run this once before `docker compose up`, and again
# any time you change .env.
#
set -euo pipefail
cd "$(dirname "$0")"

if [[ ! -f .env ]]; then
  echo "No .env found. Copy .env.example to .env and fill it in first." >&2
  exit 1
fi

# export every var in .env so envsubst can see them
set -a
# shellcheck disable=SC1091
source .env
set +a

render() {
  local tpl="$1" out="$2"
  envsubst < "$tpl" > "$out"
  echo "rendered $out"
}

render config/livekit.yaml.template config/livekit.yaml
render config/egress.yaml.template   config/egress.yaml

echo "Done. You can now run: docker compose up -d"
