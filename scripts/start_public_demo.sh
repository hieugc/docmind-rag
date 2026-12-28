#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
local_api=http://127.0.0.1:5080
state=cloudflare/.wrangler/public-demo
origin=${DOCMIND_PUBLIC_TUNNEL_URL:-}
cloudflared=${CLOUDFLARED_BIN:-"$HOME/.local/bin/cloudflared"}

fail() { echo "$*" >&2; exit 1; }
check_origin() {
  local url=$1
  curl -fsS --max-time 8 "$url/api/health" | node -e '
    const health = JSON.parse(require("node:fs").readFileSync(0, "utf8"));
    if (health.authMode !== "Enforced" || health.publicDemoReady !== true) process.exit(1);
  ' || return 1
  [[ $(curl -sS --max-time 8 -o /dev/null -w '%{http_code}' "$url/api/auth/me") == 401 ]] || return 1
  [[ $(curl -sS --max-time 8 -o /dev/null -w '%{http_code}' "$url/health/ready") == 200 ]]
}

[[ $# == 0 || ( $# == 1 && $1 == --check ) ]] || fail "Usage: $0 [--check]"
command -v pnpm >/dev/null && command -v node >/dev/null || fail "Install Node and pnpm first."
[[ -x cloudflare/node_modules/.bin/wrangler ]] || fail "Install cloudflare dependencies first."
if [[ -n ${PGHOST:-} ]]; then
  pg_isready -q || fail "Check PostgreSQL using PGHOST and PGPORT."
else
  docker compose exec -T db pg_isready -q -U docmind -d docmind || fail "Compose PostgreSQL is not ready."
fi
check_origin "$local_api" || fail "Require a ready Production API on :5080 with Enforced auth, trusted Cloudflare headers and a 50 MiB maximum request size."
if [[ -n $origin ]]; then
  [[ $origin =~ ^https://[A-Za-z0-9.-]+$ ]] || fail "Provide an HTTPS tunnel origin without credentials, path or query."
else
  [[ -x $cloudflared ]] || fail "Set CLOUDFLARED_BIN or provide DOCMIND_PUBLIC_TUNNEL_URL."
  echo "Quick Tunnels do not support SSE chat. Supply DOCMIND_PUBLIC_TUNNEL_URL for the full demo." >&2
fi
if [[ ${1:-} == --check ]]; then echo "Local checks passed."; exit 0; fi

mkdir -p cloudflare/.wrangler
mkdir "$state" || fail "A demo launcher is already active. Check $state."
child=
published=false
cleanup() {
  if [[ -n $child ]] && [[ $(jobs -pr) == "$child" ]]; then
    kill -TERM "$child" || true
    wait "$child" || true
  fi
  if [[ -n $child && $published == true && ! -f $state/stop ]]; then
    printf 'offline' | pnpm --dir cloudflare exec wrangler secret put TUNNEL_ORIGIN_URL ||
      echo "Worker update failed. Retry scripts/stop_public_demo.sh." >&2
  fi
  rm -f "$state/tunnel.log" "$state/stop" "$state/pid"
  rmdir "$state"
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
if [[ -z $origin ]]; then
  "$cloudflared" tunnel --url "$local_api" >"$state/tunnel.log" 2>&1 &
  child=$!
  echo "$child" >"$state/pid"
  for ((i=0; i<60; i++)); do
    [[ ! -f $state/stop ]] || exit 0
    kill -0 "$child" 2>/dev/null || fail "Quick Tunnel exited."
    origin=$(grep -Eo 'https://[a-z0-9-]+\.trycloudflare\.com' "$state/tunnel.log" | head -1 || true)
    if [[ -n $origin ]] && check_origin "$origin" 2>/dev/null; then break; fi
    sleep 1
  done
  [[ $i -lt 60 ]] || fail "Quick Tunnel did not become ready."
else
  check_origin "$origin" || fail "Named tunnel is not ready."
fi

[[ ! -f $state/stop ]] || exit 0
printf '%s' "$origin" | pnpm --dir cloudflare exec wrangler secret put TUNNEL_ORIGIN_URL
published=true
if [[ -n $child ]]; then
  while [[ ! -f $state/stop ]] && kill -0 "$child" 2>/dev/null; do sleep 1; done
fi
