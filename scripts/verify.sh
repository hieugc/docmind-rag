#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

case "${1:-all}" in
  all|backend|frontend) scope="${1:-all}" ;;
  *) echo "Usage: bash scripts/verify.sh [backend|frontend]" >&2; exit 2 ;;
esac

echo "==> [1/4] Checking for tracked local secret files (.env.local)..."
tracked_local="$(git ls-files -- .env.local '**/.env.local')"
if [[ -n "$tracked_local" ]]; then
  echo "Tracked local settings detected. Check these paths:" >&2
  echo "$tracked_local" >&2
  exit 1
fi

if [[ "$scope" != frontend ]]; then
  if [[ -z "${DOCMIND_TEST_POSTGRES:-}" ]]; then
    db_addr="$(docker compose port db 5432 2>/dev/null | head -n 1 || true)"
    if [[ -z "$db_addr" ]]; then
      echo "Shared Docker Compose PostgreSQL container (db) is not running." >&2
      echo "Start it first: DOCMIND_DB_PORT=5434 docker compose up -d --wait db" >&2
      exit 1
    fi
    if ! docker compose exec -T db pg_isready -U docmind -d docmind >/dev/null 2>&1; then
      echo "PostgreSQL container (db) is not healthy yet. Wait or inspect 'docker compose logs db'." >&2
      exit 1
    fi
    db_port="${db_addr##*:}"
    export DOCMIND_TEST_POSTGRES="Host=127.0.0.1;Port=${db_port};Database=docmind;Username=docmind;Password=${DOCMIND_DB_PASSWORD:-docmind_dev_password}"
    echo "==> Using running compose PostgreSQL (127.0.0.1:${db_port}) for IntegrationTests..."
  fi

  echo "==> [2/4] Building and testing .NET backend (Release)..."
  dotnet restore
  dotnet build --configuration Release --no-restore
  dotnet test --configuration Release --no-build
fi

if [[ "$scope" == backend ]]; then
  echo "==> Backend checks passed!"
  exit 0
fi

echo "==> [3/4] Linting and building Next.js frontend (web/)..."
(
  cd "$ROOT_DIR/web"
  pnpm lint
  pnpm typecheck
  pnpm test:contracts
  pnpm build
  pnpm build:cloudflare
)

echo "==> [4/4] Running Modern Web Guidance legacy-scan (web/)..."
SCAN_JSON="$(cd "$ROOT_DIR/web" && pnpx modern-web-guidance@1.0.2 legacy-scan . --json)"
node -e '
  const data = JSON.parse(process.argv[1]);
  const total = data.totalFindings ?? (Array.isArray(data.findings) ? data.findings.length : 0);
  console.log(`legacy-scan totalFindings: ${total}`);
  if (total > 0) {
    console.error(JSON.stringify(data, null, 2));
    process.exit(1);
  }
' "$SCAN_JSON"

if [[ -d "$ROOT_DIR/cloudflare/node_modules" ]]; then
  echo "==> [5/5] Verifying Cloudflare Worker (cloudflare/)..."
  (
    cd "$ROOT_DIR/cloudflare"
    npx tsc --noEmit
    npm test
  )
fi

echo "==> Verification passed ($scope)!"
