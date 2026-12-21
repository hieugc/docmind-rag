#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT_DIR"

echo "==> [1/4] Checking for tracked local secret files (.env.local)..."
if git ls-files --error-unmatch .env.local >/dev/null 2>&1; then
  echo "ERROR: .env.local is tracked by git! Remove it from index with: git rm --cached .env.local"
  exit 1
fi

echo "==> [2/4] Building and testing .NET backend (Release)..."
dotnet restore
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build

echo "==> [3/4] Linting and building Next.js frontend (web/)..."
(
  cd "$ROOT_DIR/web"
  pnpm lint
  pnpm build
)

echo "==> [4/4] Running Modern Web Guidance legacy-scan (web/)..."
SCAN_JSON="$(cd "$ROOT_DIR/web" && pnpx modern-web-guidance@latest legacy-scan . --json)"
node -e '
  const data = JSON.parse(process.argv[1]);
  const total = data.totalFindings ?? (Array.isArray(data.findings) ? data.findings.length : 0);
  console.log(`legacy-scan totalFindings: ${total}`);
  if (total > 0) {
    console.error(JSON.stringify(data, null, 2));
    process.exit(1);
  }
' "$SCAN_JSON"

echo "==> All verification checks passed!"
