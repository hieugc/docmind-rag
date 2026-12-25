---
name: docmind-change
description: Use when planning, implementing or verifying a DocMind-RAG behavior change or architecture guardrail. Trace the contract, capture Red–Green evidence and run the repository checks while preserving existing edits.
---

# Change DocMind-RAG

[Root AGENTS](../../../AGENTS.md) owns scope, execution modes, the 7-step checklist, and delivery policy.
For `web/` work, read [web/AGENTS.md](../../../web/AGENTS.md) and [stitch-nextjs-ui](../stitch-nextjs-ui/SKILL.md) first.
Select only the matching entry in the [task index](references/task-index.md).

1. **Bootstrap:** Check branch, HEAD, `git status`, and `git diff`, and verify `.env.local` and secrets are untracked. Read [docs/BUSINESS-SPEC.md](../../../docs/BUSINESS-SPEC.md) and the relevant [docs/SPEC.md](../../../docs/SPEC.md) section as immutable read-only references. Load only the `2–3` skills matching the active phase.
2. **Trace Real Code:** Use the Feature Map in [root AGENTS](../../../AGENTS.md#feature-map) to trace `DocMind.Api/Endpoints -> Application -> Infrastructure/DependencyInjection.cs -> web/`. Preserve `TenantId` filters, quota checks (`OcrIngestionScope`, `IQuotaService`), and inward project dependencies.
3. **Plan:** Map requirements to exact file scope, API/DTO contracts (`web/components/workspace/types.ts`), and EF migration impact. In Interactive Mode, obtain plan approval before editing; in `[LOOP_MODE]`, stay strictly within `allowed_paths` and `acceptance`.
4. **True Red Test:** For behavior changes and bug fixes, first write a test on the public contract (interface method or HTTP endpoint) with deterministic fakes. It must compile cleanly and fail on an `Assert` before the fix. Compile errors do NOT count as Red. Mark `Red = N/A` only for pure docs, config, visual, or refactor tasks, and state why. Record the exact Red command, test name, and expected vs. actual failure. If code already exists in the worktree, characterize it rather than reverting existing edits.
5. **Minimal Green:** Apply the smallest scoped change to pass the Red test. Use deterministic fakes and fixtures only—never invoke live AI APIs or download `.onnx` models in automated tests. **NEVER** delete, skip, or weaken existing tests to force a pass. Write comments only for non-obvious *Why* (concurrency, retry/quota ordering, security invariants, external quirks) or public contract XML docs.
6. **Verify Gate & Protected Files:** Never modify or weaken `scripts/verify.sh`, `.githooks/`, `tests/DocMind.UnitTests/ArchitectureTests.cs`, `docs/BUSINESS-SPEC.md`, or `docs/SPEC.md`. Run focused tests, then `bash scripts/verify.sh backend` (Phases 1–2) or `bash scripts/verify.sh` (Phase 3) with `0` Release build warnings. For EF migrations, run `dotnet ef migrations has-pending-model-changes` and `dotnet ef migrations script --idempotent`. For `web/`, run Stitch first, `pnpm lint` (`0` warnings), `legacy-scan` (`0` findings), and verify the real built UI in browser.
7. **Audit & Handoff:** Check `git diff --stat` for scope creep or secrets. Append exact commands, SHA, pass/fail/skip counts, and residual risks or live-acceptance gaps to [docs/walkthrough.md](../../../docs/walkthrough.md); never claim full completion when live acceptance is still pending. Honor no-stage, no-commit, and no-push constraints; under `[LOOP_MODE]`, stop after verification without committing.
