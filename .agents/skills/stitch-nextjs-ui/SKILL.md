---
name: stitch-nextjs-ui
description: Use when designing, implementing, or verifying DocMind RAG screens and layout in the Next.js web app.
---

# Stitch and Next.js

1. For a new screen or layout change, read `web/AGENTS.md`, the installed Next.js documentation, and `DESIGN.md` if the repository or Stitch project provides it.
2. Use the configured Stitch server and installed design skill to create or update the target screen. Export the actual target screen, then adapt its layout into `web/app/` or `web/components/`.
3. Preserve TypeScript contracts, API configuration and fetch/SSE handling, and `401`, `403`, and `429` handling. Preserve `light-dark()` tokens, color-scheme metadata, and `scrollbar-color`.
4. For layout changes, compare the rendered page with the exported design. For behavior changes, verify the affected interaction in the browser. Run the repo verification script with lint at zero errors and warnings and the legacy scan at zero findings.

Discover the active Stitch tools before use. The upstream design skill documents the tool names for each endpoint version. See `docs/AGENT-SETUP.md` for configuration.
