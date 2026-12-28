#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
state=cloudflare/.wrangler/public-demo
# Only the launcher can signal its own child. A stale PID must never select another process.
if [[ -d $state ]]; then
  touch "$state/stop"
  for ((i=0; i<45; i++)); do
    [[ -d $state ]] || break
    sleep 1
  done
  if [[ -d $state ]]; then
    echo "Launcher did not exit. Inspect $state and the tunnel before restarting." >&2
  fi
fi
# An invalid origin disables proxying even when the named connector is managed separately.
printf 'offline' | pnpm --dir cloudflare exec wrangler secret put TUNNEL_ORIGIN_URL
