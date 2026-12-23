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

echo "==> Verification passed ($scope)!"
