<!-- BEGIN:nextjs-agent-rules -->

## This is NOT the Next.js you know

This version has breaking changes — APIs, conventions, and file structure may all differ from your training data. Read the relevant guide in `node_modules/next/dist/docs/` (resolved from this file's directory; in monorepos the `next` package may not be visible from the repo root) before writing any code. Heed deprecation notices.

This block is written and re-added by `next dev` — verify at `node_modules/next/dist/server/lib/generate-agent-files.js`. Removing it from a diff only re-creates the uncommitted change; committing it with your work keeps the tree clean.

<!-- END:nextjs-agent-rules -->

<!-- BEGIN:nextjs-agent-upgrade -->

## Next.js upgrade reminders

Upgrade reminders emitted by this project's installed Next.js CLI during `next dev` or `next build` are part of the `experimental.agentUpgrade` workflow. Follow these reminders' instructions while respecting user instructions declining upgrades.

<!-- END:nextjs-agent-upgrade -->

## DocMind web changes

- Read the [root workflow](../AGENTS.md), affected route, component, hook and API endpoint first. For workspace chat, follow `components/workspace/useWorkspace.ts`, `api.ts` and `types.ts` through `ChatAndEvalEndpoints.cs`. Check direct callers in manage and invite when relevant.
- Preserve the configured API origin, session cookies, cancellation, 401/403/429 handling and the POST stream. Keep citations and token chunks in order. Handle terminal errors without treating partial output as a successful answer.
- From `web/` run `pnpm lint`, `pnpm typecheck`, `pnpm test:contracts` and `pnpm build` via `bash ../scripts/verify.sh frontend`. Check the affected interaction in a browser and report evidence and skips per the root workflow.
