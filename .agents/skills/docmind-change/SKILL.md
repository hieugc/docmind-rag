---
name: docmind-change
description: Use when planning, implementing or verifying a DocMind-RAG behavior change or architecture guardrail. Trace the contract, capture Red–Green evidence and run the repository checks while preserving existing edits.
---

# Change DocMind-RAG

[Root AGENTS](../../../AGENTS.md) owns scope, approval and delivery policy.
For frontend work also read [web/AGENTS](../../../web/AGENTS.md).
Select only the matching entry in the [task index](references/task-index.md).

1. Verify the intended branch, HEAD, index and dirty files. Start with the
   [README](../../../README.md), relevant [SPEC](../../../docs/SPEC.md)
   section and existing plans. Trace the entry point, callers, boundary and
   tests. Map requirements to observable acceptance criteria with file and
   line evidence. Follow root §1 for clarification, plan and approval before
   coding. Reuse existing approval within scope. Coordinate writes and
   leave unrelated files and local processes intact.
2. For behavior changes, add or identify a narrow acceptance assertion.
   Run it against the unchanged behavior before implementation. Save the command,
   test name and sanitized expected vs actual result immediately. Confirm the
   failure comes from the missing behavior. Record an environment blocker
   separately and run independent checks. If code already exists,
   characterize it and mark historical Red as reported rather than reverting
   the worktree. For a behavior-preserving refactor, capture passing
   characterization before and after. For docs, check consistency and links.
   Record why Red was inapplicable or unavailable in each exception.
3. Make the smallest approved change. Rerun the same assertion for Green,
   then rerun after refactoring if any. Use deterministic fixtures; don't
   open live provider or deployment paths just to get a passing test.
4. Run the affected section of [verify.sh](../../../scripts/verify.sh), and
   run the full gate when required and allowed. For browser changes verify
   the real built client against the relevant local API or an explicit stub.
   Never conflate a stub with API or database evidence. If an existing tool
   cannot run without an unapproved install, report the gap and run the
   available equivalent commands without hiding the difference.
5. Add commands, SHA, pass/fail/skip counts, reasons and residual risks to
   [the walkthrough](../../../docs/walkthrough.md). Report worktree state,
   identify the next unfinished step, and honor any no-stage,
   no-commit, no-push or no-install instruction.
