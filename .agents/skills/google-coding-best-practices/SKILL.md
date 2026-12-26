---
name: google-coding-best-practices
description: Applies to DocMind RAG code changes, refactors, tests, and reviews. Use Google engineering practices alongside project conventions and .NET idioms.
---

# Coding and review

1. Read `AGENTS.md`, the relevant part of `docs/SPEC.md`, and the affected call sites before changing behavior.
2. Keep changes focused. Review correctness, compatibility, failure paths, and tests before style. Keep tests readable with descriptive data and explicit assertions.
3. Follow `.editorconfig`, `.NET 10` idioms, the four-layer dependency direction (`Domain <- Application <- Infrastructure <- Api`), and TypeScript/Next.js guidance from `google-standards` when available.
4. Verify from the normal entry point (`bash scripts/verify.sh`) and report observed results, including skipped or unverified checks.

## DocMind Coding & Naming Conventions

### Backend (`src/` — .NET 10 / C#)
- **File naming:**
  - Each independent entity, service, option class, adapter, or endpoint group uses its own `PascalCase.cs` matching the primary type (e.g., `RagChatService.cs`, `Notebook.cs`, `DbQuotaService.cs`, `IngestionOptions.cs`, `MockOcrService.cs`).
  - Tightly coupled small helper types belonging directly to that primary type (status `enum`, small DTO/outcome `record`, paired child row such as `SpreadsheetRow`, or thin single-role forwarding adapters alongside `AiModelRouter`) may stay in the same file rather than splitting into micro-files; use `{Domain}Models.cs` (`RagModels.cs`, `OcrModels.cs`) for shared DTO groups.
  - Single-interface files use `I{Name}.cs` (e.g., `ILayoutDetector.cs`, `IObjectStorage.cs`, `IPdfPageRenderer.cs`).
  - Multi-interface/contract grouping files in `Abstractions/` use `{Feature}Abstractions.cs` — **never** prefix with `I` (e.g., `RagAbstractions.cs`, not `IRagAbstractions.cs`).
  - `partial class` files MUST use `{ClassName}.cs` (when generated-regex only) or `{ClassName}.{Feature}.cs` (e.g., `PostgresDocumentStore.HybridSearch.cs`, `DocumentIngestionService.Durable.cs`).
- **Architecture & idioms:** Prefer `sealed class`, primary constructors, file-scoped namespaces, Minimal APIs, and specialized interfaces/composition over `BaseController` or `GenericRepository<T>`.
- **Async & concurrency:** Never use sync-over-async (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) on HTTP paths; propagate `CancellationToken` end-to-end. Use `ExecuteUpdateAsync` for partial field/counter updates instead of `DbSet.Update()` on `AsNoTracking()` snapshots.
- **Security & invariants:** Enforce `TenantId` query filters, bound list queries (`.Take(...)`), never swallow telemetry/DB errors silently (`catch {}` without logging), and enforce non-Admin restrictions server-side rather than trusting client query flags.

### Frontend (`web/` — Next.js 16 / TypeScript)
- **File naming:** React components in `PascalCase.tsx`, hooks in `use{Name}.ts`, utilities/clients/types in `camelCase.ts`, and feature folders in `kebab-case` (e.g., `ocr-inspector/`). Shared helpers imported by Node contract tests or `next.config.ts` (e.g., `web/lib/apiOrigin.mjs` + `apiOrigin.d.ts`) may use `.mjs` with a matching `.d.ts` declaration file.
- **Shared HTTP core:** Do not call raw `fetch()` inside UI components — route all API calls through `web/lib/httpClient.ts` and `web/lib/authClient.ts` (preserving `credentials: "include"`, `X-Admin-Key`, and `401`/`403`/`429` handling).
- **Effects, state & performance:** Pass `AbortSignal` to async loaders to prevent race conditions, roll back optimistic UI updates on HTTP failure, clean up timers/listeners on unmount, and isolate heavy document loaders (e.g., load `PDFDocumentProxy` by `[path]` separately from highlight/page rendering).

Use [Google Engineering Practices](https://github.com/google/eng-practices) and [Google Style Guides](https://github.com/google/styleguide) as references. See `docs/AGENT-SETUP.md` for the local MCP setup.
