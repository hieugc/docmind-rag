# DocMind RAG — Agent & Development Rules

These rules govern all design, backend, frontend, and documentation work in `docmind-rag`.

## 1. Default 3-Stage Task Workflow

For every non-trivial feature, refactor, UI change, or architecture task (unless the user explicitly asks for a quick lookup, status check, or pure Q&A):

1. **Clarify (`/grill-me`):** Explore the codebase (`README.md`, `docs/SPEC.md`, and relevant source files) first, then ask the user **one question at a time** via `ask_question` (recommended option first) until all design decisions are aligned.
2. **Plan (`/plan`):** Write a detailed `implementation_plan.md` artifact (`RequestFeedback: true`, `UserFacing: true`) and wait for explicit user approval before editing code.
3. **Execute Thoroughly (`/goal`):** Implement the approved plan, run all verification gates (`bash scripts/verify.sh`), check rendered UI when `web/` changes, deliver a `docs/walkthrough.md` summary, and stage, commit, and `git push` to `origin` once all gates pass.
   - Use `main` as the repository's only development and delivery branch, locally and on `origin`. Keep approved changes on `main` and verify them before pushing.
   - Get explicit approval before pushing migrations, security or auth changes, or multi-file refactors to `main`.
   - After consolidating any existing branches, verify that their commits are reachable from `origin/main` before deleting the merged branch refs.

## 2. Frontend UI Workflow (`/stitch` + Modern Web Guidance)

Whenever creating a new UI screen or modifying an existing UI layout in `web/`:

1. **Design / Update in Stitch (`/stitch`):**
   - Use Stitch MCP / CLI (`/stitch`) to generate or edit the target screen first before writing layout code in `web/`.
2. **Fetch & Adapt Stitch Source:**
   - Retrieve/download the generated Stitch source (`file_get` / export) and port the layout, spacing, typography, and Tailwind structure into `web/app/` and `web/components/`.
   - Preserve existing TypeScript types, `NEXT_PUBLIC_API_URL` fetch/SSE handlers, and `401`/`403`/`429` error handling.
3. **Follow Modern Web Guidance:**
   - Maintain `color-scheme: light dark`, `light-dark()` tokens, `<meta name="color-scheme" content="dark light" />`, and `scrollbar-color` in `web/app/globals.css` and `web/app/layout.tsx`.
   - Keep `pnpm lint` at **0 errors, 0 warnings** and `modern-web-guidance legacy-scan` at **0 findings**.
4. **Visual Verification:**
   - Verify the rendered Next.js UI in browser against the Stitch design before concluding.

## 3. Project Skills

Load the general coding skill and the applicable project skills before implementation or review. See [Agent Setup](docs/AGENT-SETUP.md) for Stitch, Google reference documentation, and Codex configuration.

| Work | Skill |
| --- | --- |
| Code, refactors, and reviews | [Google coding practices](.agents/skills/google-coding-best-practices/SKILL.md) |
| Next.js screens and layout | [Stitch and Next.js](.agents/skills/stitch-nextjs-ui/SKILL.md) |
| Entities, EF Core, and pgvector migrations | [EF Core and pgvector](.agents/skills/ef-pgvector-migration/SKILL.md) |
| File uploads, parsers, OCR, and worker jobs | [Ingestion security](.agents/skills/docmind-ingestion-security/SKILL.md) |
| Retrieval, chat, Studio, and evaluations | [RAG retrieval and evaluation](.agents/skills/rag-retrieval-eval/SKILL.md) |

## 4. Backend Architecture & Local Secrets Discipline

- **4-Layer .NET 10 Architecture:**
  - `src/DocMind.Domain`: Core entities, invariants, domain constants (no infrastructure/framework dependencies).
  - `src/DocMind.Application`: Use-case interfaces, DTOs, orchestration ports.
  - `src/DocMind.Infrastructure`: Persistence (EF Core Postgres + InMemory), OCR/LLM/Embedding adapters, Auth/Quota services.
  - `src/DocMind.Api`: Thin composition root (`Program.cs`), `Middleware/` (`TenantAuthMiddleware`), `Security/` (`DotEnvLoader`, `UploadValidator`), and `Endpoints/` (`*Endpoints.cs`).
- **Secrets & Local Config:**
  - Never commit `.env.local` or real OpenAI, Gemini, or Stitch API keys.
  - Keep `src/DocMind.Api/appsettings.Development.json` free of real secrets; load local keys via `.env.local` (gitignored).

## 5. Pre-Push Verification Gate

Every push to `origin` is gated by `.githooks/pre-push`, which runs `bash scripts/verify.sh`.

- **First-time clone setup:**
  ```bash
  git config core.hooksPath .githooks
  ```
- **Manual verification run:**
  ```bash
  bash scripts/verify.sh
  ```
- `scripts/verify.sh` must exit `0` (no tracked `.env.local`, passing `dotnet build` & `dotnet test` in `Release`, passing `pnpm lint` & `pnpm build`, and `0` `modern-web-guidance legacy-scan` findings).
