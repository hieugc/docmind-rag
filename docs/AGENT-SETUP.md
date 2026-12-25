# DocMind RAG agent setup

## Install the Codex skills

From a shell with Node.js and npm, install the selected upstream skills at the revisions used for this setup.

```bash
npx --yes skills@1.12.1 add \
  https://github.com/google-labs-code/stitch-skills/tree/10b1e077b1f59054af29a3bce87988741f4784e3 \
  --global --agent codex --skill 'stitch::generate-design' 'stitch::extract-static-html' design-md --yes
npx --yes skills@1.12.1 add \
  https://github.com/addyosmani/agent-skills/tree/6d9652ef3c1d10676d2bd61284e66c86cd3c6b41 \
  --global --agent codex --skill spec-driven-development test-driven-development code-review-and-quality --yes
npx --yes skills@1.12.1 add \
  https://github.com/google/skills/tree/7a82f41ee9c481903c043c50e95e9f8f87a903df \
  --global --agent codex --skill gemini-api --yes
npx --yes skills@1.12.1 add \
  https://github.com/google-gemini/gemini-skills/tree/f4f25e3c8b55af599231b0a00f97dfd56d031cb2 \
  --global --agent codex --skill gemini-api-dev --yes
npx --yes skills@1.12.1 list --global --agent codex
```

The project skills are under `.agents/skills/` and are linked from [AGENTS.md](../AGENTS.md#3-project-skills).

## Use the shared DocMind workflow

Open the repository root as the workspace. The shared
[docmind-change skill](../.agents/skills/docmind-change/SKILL.md) is repo-local;
no global installation is needed for this workflow. Keep policy in
[AGENTS.md](../AGENTS.md) and read [web/AGENTS.md](../web/AGENTS.md) for web edits.

- **Codex:** Select `$docmind-change` if offered, or ask Codex to read the
  manifest by path. A launch from `web/` has child instructions in addition
  to root instructions; verify both separately from the skill listing.
- **Antigravity:** From the repo workspace, look for `docmind-change` in the
  skills menu or tell the agent to read the same file by path. Do not add a
  duplicate global skill, rule tree or legacy workflow. Menu visibility
  proves discovery only; check invocation and behavior separately.

Use the stage names in root §1 as workflow steps even on clients without
those slash commands. Recheck discovery after upgrades or a workspace change.

- With Codex CLI 0.167.2, inspect `codex debug prompt-input` locally from root
  and `web/`. Filter in memory for the root and web instruction markers and
  the skill path. Never save or share raw prompt input. [Skill discovery](https://learn.chatgpt.com/docs/build-skills)
  searches from the working directory up to the repo root.
- For Antigravity App 2.42.0 try `/docmind-change` in an empty DocMind composer
  and dismiss the menu without sending. Check `agy` 1.6.2 separately.
  [Skills](https://antigravity.google/docs/skills/) support `.agents/skills`
  and the older `.agent/skills` location. [Workspace rules](https://antigravity.google/docs/rules/)
  do not automatically cover nested rule files. Open the web instructions
  explicitly. [IDE workflows](https://antigravity.google/docs/ide/workflows/)
  are deprecated.

## Phase-Scoped Skill & MCP Matrix

Keep the active tool set small. Unused MCP servers and skills bloat context and degrade tool selection. Load only the `2–3` skills matching your active phase:

| Phase / Scope | MCP Servers | Required Reads / Skills |
| --- | --- | --- |
| **Phase 1 / Ingestion (Backend)** | **0** (local CLI: `dotnet`, `git`, `psql`, `bash scripts/verify.sh`) | `docmind-change`, `docmind-ingestion-security`, `google-coding-best-practices` |
| **Phase 2 / Retrieval, Chat & Migration (Backend)** | **0** (local CLI: `dotnet`, `git`, `psql`, `bash scripts/verify.sh`) | `docmind-change`, `rag-retrieval-eval`, `ef-pgvector-migration` |
| **Phase 3 / Frontend (`web/`) & CJK** | **Stitch MCP only** | `docmind-change`, `web/AGENTS.md`, `stitch-nextjs-ui` (+ `ef-pgvector-migration` if DB schema changes) |

**Role split:**
- **Antigravity App:** interactive `/plan`, Stitch UI, browser checks, and final review.
- **Headless CLI (`codex exec`):** autonomous backend tasks run by the Outer Harness below.

## Outer harness loop

Autonomous runs use `[LOOP_MODE]` from [AGENTS.md §1](../AGENTS.md#1-execution-modes).
Templates are in [docs/loop-templates](loop-templates/).

1. **Isolate:** create a `git worktree` per run, for example `git worktree add ../docmind-loop -b loop/run-1`. The main checkout is never edited. The harness merges accepted commits afterwards.
2. **State:** keep `.loop/tasks.json`, `.loop/progress.md` and `.loop/last_error.log` in the ignored `.loop/` directory ([tasks.example.json](loop-templates/tasks.example.json)).
3. **One task, one fresh session:** pick the first `pending` task, start a new `codex exec` with `[LOOP_MODE]` plus that task JSON, using the task's `mcp_profile` and `skills`.
4. **Hard timeout:** wrap each session in a timeout, for example `timeout 1800 codex exec ...`. A timeout counts as a failed attempt.
5. **Verify:** run the task's `verify_cmd`. On failure write the output to `last_error.log`, increment `retries`, and retry in a fresh session with the sanitized error. Stop at `MAX_RETRIES=3` and mark the task `blocked`.
6. **Diff guard:** reject the attempt if the diff touches paths outside `allowed_paths`, or touches `scripts/verify.sh`, `.githooks/` or `tests/DocMind.UnitTests/ArchitectureTests.cs`, or removes or skips tests.
7. **Independent review:** run a separate read-only session with [reviewer-prompt.md](loop-templates/reviewer-prompt.md). Only `"verdict": "approve"` proceeds.
8. **Commit:** the harness makes the local commit in the worktree. Nothing is pushed; a person approves any push.

## Connect Stitch

Only needed for frontend sessions. Backend sessions should not load it.

Create a key in Stitch settings and make it available as `STITCH_API_KEY` in the environment that launches Codex. Back up `~/.codex/config.toml` before adding these tables. Keep the key out of the file and out of Git.

```toml
[mcp_servers.stitch]
url = "https://stitch.googleapis.com/mcp"

[mcp_servers.stitch.env_http_headers]
X-Goog-Api-Key = "STITCH_API_KEY"
```

In a new Codex session, check the MCP list and confirm access by listing projects. Use the project-list tool advertised by the configured endpoint. The upstream design skill distinguishes `project_list` on the newer endpoint from `list_projects` on the original endpoint. The official repository also shows how to configure other clients. [Stitch MCP setup](https://github.com/google-labs-code/stitch-skills#prerequisites)

## Expose Google references through a read-only MCP server

```bash
mkdir -p "$HOME/mcp-knowledge"
git clone https://github.com/google/styleguide.git "$HOME/mcp-knowledge/google-styleguide"
git clone https://github.com/google/eng-practices.git "$HOME/mcp-knowledge/google-eng-practices"
npm install --prefix "$HOME/mcp-knowledge/.tools" --save-exact --no-audit --no-fund node@24.24.0
PATH="$HOME/mcp-knowledge/.tools/node_modules/node/bin:$PATH" \
  npm install --prefix "$HOME/mcp-knowledge/.tools" --save-exact --no-audit --no-fund \
  @modelcontextprotocol/server-filesystem@2.5.0
```

Add the following table to the same Codex config. Replace `/absolute/home` with your absolute home directory path.

```toml
[mcp_servers.google-standards]
command = "/absolute/home/mcp-knowledge/.tools/node_modules/node/bin/node"
args = [
    "/absolute/home/mcp-knowledge/.tools/node_modules/@modelcontextprotocol/server-filesystem/dist/index.js",
    "--read-only",
    "--confine-roots",
    "/absolute/home/mcp-knowledge/google-styleguide",
    "/absolute/home/mcp-knowledge/google-eng-practices",
]
```

Confirm the server appears in `codex mcp list`, then check its tools in a new session. It should expose reading tools for the two paths. Read `shellguide.md` in the style guide and `review/reviewer/standard.md` in engineering practices to verify access. To undo the configuration, remove the two new MCP tables and the Stitch header table, or restore the backup if it is still the latest intended configuration. [Filesystem MCP options](https://github.com/modelcontextprotocol/servers/tree/main/src/filesystem#read-only-mode)

## Verify an EF Core migration

Install or update `dotnet-ef` to a version compatible with the project's EF Core 10 packages. Use Infrastructure as the startup project so the CLI can resolve its design-time factory and design package.

```bash
dotnet restore
dotnet build --configuration Release --no-restore
dotnet ef migrations has-pending-model-changes \
  --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure \
  --context DocMindDbContext --configuration Release --no-build
dotnet ef migrations script --idempotent \
  --project src/DocMind.Infrastructure --startup-project src/DocMind.Infrastructure \
  --context DocMindDbContext --configuration Release --no-build
bash scripts/verify.sh
```

Retain the original migration IDs when repairing generated metadata. Test migration SQL on a disposable PostgreSQL database before applying it to an existing deployment. [Managing EF Core migrations](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/managing)
