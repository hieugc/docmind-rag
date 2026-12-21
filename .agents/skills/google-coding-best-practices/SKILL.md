---
name: google-coding-best-practices
description: Applies to DocMind RAG code changes, refactors, tests, and reviews. Use Google engineering practices alongside project conventions and .NET idioms.
---

# Coding and review

1. Read `AGENTS.md`, the relevant part of `docs/SPEC.md`, and the affected call sites before changing behavior.
2. Keep changes focused. Review correctness, compatibility, failure paths, and tests before style. Keep tests readable with descriptive data and explicit assertions.
3. Use the relevant TypeScript, Shell, Markdown, or XML guidance from `google-standards` when available. Follow .NET 10 conventions and the repository's four-layer dependency direction for C#.
4. Verify from the normal entry point and report observed results, including incomplete checks.

Use [Google Engineering Practices](https://github.com/google/eng-practices) and [Google Style Guides](https://github.com/google/styleguide) as references. See `docs/AGENT-SETUP.md` for the local MCP setup.
