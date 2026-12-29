# Operating versioned system prompts

One active version per task applies to **every tenant in this deployment**. Use a
protected operator host or short-lived job with the same released binary as the
API. A change to a registered template needs no source checkout, build, migration
or restart. A new task, placeholder or contract is a code change.

## Initial rollout and configuration

Apply EF migration `20261222082432_AddPromptRegistry` once through the migration
owner. Back up the database first. The migration seeds ten v1 policies.
Apply `20261224121357_AddVisionPrompt` and subsequent migrations before upgrading workers.
This adds `ocr.vision` v1 and leaves existing heads alone. Its body has no slots.
Use the same export, draft, compare, review, publish and rollback sequence with
`ocr.vision` in place of `chat.answer`. Fixture revision 3 changes the digest
across tasks. Compare again before publishing a draft reviewed on a previous
digest. The OCR fixture uses a blank synthetic image. Scripted checks exercise
roles, numbering and parsing. A live comparison cannot establish transcription
accuracy on actual PDFs. Version and hash changes also change OCR cache keys.
The downgrade refuses to discard OCR draft or activation history. Use an
operator rollback for a policy change. Use
PostgreSQL for the API and workers. Provision the grants below before sending
traffic. Keep migration privileges off the serving processes. For separate
migrations explicitly set `Persistence__AutoMigrateOnStartup=false` as described
in the [deployment instructions](../README.md#postgresql-migrations). Only
Development defaults to automatic migration. A shared database owner login in development Compose does
**not** demonstrate role isolation.

The CLI reads required `appsettings.json` beside the DLL, then the .NET environment
provider. Environment values override the JSON, including an empty connection.
The CLI skips web startup, working-directory configuration, environment-specific
JSON, dotenv, user-secrets lookup and command-line configuration. Its positional
arguments contain commands and metadata only. Keep the shipped operator value
empty. Inject secrets from a secret store into the environment of **one command**
under the appropriate identity. Use a protected connection to the same database
as the deployment. The prototype `DOCMIND_PROMPT_CONNECTION` is ignored.
Move its secret mapping to `ConnectionStrings__PromptOperator` before use.

| .NET key | Environment override | Consumer and behavior |
| --- | --- | --- |
| `ConnectionStrings:PromptOperator` | `ConnectionStrings__PromptOperator` | CLI only, required nonblank Npgsql connection. Use an individual or dedicated job login. |
| `ConnectionStrings:DefaultConnection` | `ConnectionStrings__DefaultConnection` | API and worker PostgreSQL identity. Never used by CLI. |
| `Prompts:RefreshSeconds` | `Prompts__RefreshSeconds` | Serving processes, integer, default 30, clamped to 1–30 seconds. |
| `Ai:Provider`, `Ai:ChatModel`, `Ai:ApiKey`, `Ai:BaseUrl` | `Ai__Provider`, `Ai__ChatModel`, `Ai__ApiKey`, `Ai__BaseUrl` | CLI only consumes these for explicit live comparison. Select OpenAI, Gemini or Ollama, a model and a key. Verify the endpoint before supplying a key. |
| `Prompts:InputUsdPerMillion`, `Prompts:OutputUsdPerMillion` | `Prompts__InputUsdPerMillion`, `Prompts__OutputUsdPerMillion` | Optional live estimates. Supply both nonnegative decimal USD rates for the selected model or leave both unset. |

### GitHub Secrets and runtime

[CI](../.github/workflows/ci.yml) builds and tests on pushes and pull requests.
It has no deployment or operator step. Creating a GitHub secret alone gives
neither a runner command nor an already deployed process its value. Example
mapping for a **separate, protected** evaluator step with the released DLL available
and authorized network access, shown for reference only.

```yaml
- name: Compare synthetic fixtures
  env:
    ConnectionStrings__PromptOperator: ${{ secrets.DOCMIND_EVALUATOR_CONNECTION }}
  run: dotnet DocMind.Api.dll prompts compare chat.answer 3
```

Restrict job access, use trusted runner code and gate privileged jobs with
environment approvals. Never give credentials to pull-request code. A publisher
uses a different secret in a separately authorized session. For an operator host
or one-off container, configure the runtime secret store to inject the same .NET
environment key into the operator process directly. Avoid passing values in
arguments, Dockerfile, build args, Compose defaults, shell history, tracing,
config dumps, logs, caches or artifacts. Do not inject operator credentials into
API or worker environments. Restrict access to process environments, disable
parameter logging for secrets and template bodies, and rotate credentials on exposure.

## Minimum prompt privileges

Create these group roles once as a DBA in a deployment with its own roles.
Use separate non-owner logins with CONNECT to this database and inherited
membership in **one** group each. Give the API its ordinary application grants
on the application schema separately. Keep superuser, role management, broad
read/write grants, object ownership and membership in owner roles away from
these identities. Check effective privileges, including inherited grants and
PUBLIC defaults. The migration revokes PUBLIC access to the prompt schema,
tables and functions.

```sql
CREATE ROLE dm_runtime NOLOGIN;
CREATE ROLE dm_author NOLOGIN;
CREATE ROLE dm_evaluator NOLOGIN;
CREATE ROLE dm_publisher NOLOGIN;
GRANT USAGE ON SCHEMA docmind_prompts TO dm_runtime, dm_author, dm_evaluator, dm_publisher;
GRANT SELECT ON docmind_prompts.active TO dm_runtime, dm_evaluator;
GRANT SELECT ON docmind_prompts.versions, docmind_prompts.heads
  TO dm_author, dm_evaluator, dm_publisher;
GRANT SELECT (task, version) ON docmind_prompts.activations TO dm_author, dm_publisher;
GRANT SELECT ON docmind_prompts.reports TO dm_publisher;
GRANT EXECUTE ON FUNCTION docmind_prompts.draft TO dm_author;
GRANT EXECUTE ON FUNCTION docmind_prompts.record_report TO dm_evaluator;
GRANT EXECUTE ON FUNCTION docmind_prompts.activate TO dm_publisher;
```

For example, `GRANT dm_author TO author_login;` assumes an existing, individually
authenticated login. Repeat with the appropriate group for each separate login.
Audit fields use `session_user`. Avoid a shared login plus SET ROLE.
Runtime reads only the active view. The author can list, export and draft.
The controlled evaluator can read versions and compare. The publisher can list,
export, read reports, publish and roll back. These grants include inspection
needed by the commands. The CLI rejects schema owner membership. Direct owner
access remains powerful, so isolate and audit the migration owner separately.

**Trust boundary.** PostgreSQL checks privileges, matching records, revision and
transactional updates. The evaluator supplies `success`, details and fixture
metadata to `record_report`. A caller with that grant can record success with
empty details without running tests. Restrict this login to a controlled runner
using a known binary. The publisher submits a report UUID as a statement of
review. PostgreSQL cannot verify that a human opened it or judged it correctly.
A malicious evaluator or publisher can misrepresent their own actions. Keep
the identities separate, review the runner provenance and audit outcomes. No
HTTP identity or admin key grants these DB capabilities.

## Refine with a released binary

Run the commands in the release directory. For the existing API image use a
one-off container with its existing entrypoint `dotnet DocMind.Api.dll`. Pass only
the arguments starting at `prompts` after the image name. Attach the same private
database network and inject exactly the login for that step. Mount a protected
writable directory for export and use stdin for draft. Never place exported
templates in the image or a shared workspace.

These examples use the IDs from a disposable run. Substitute your actual outputs.
Use fresh random operation UUIDs for new transitions.

### 1. Author

```sh
umask 077
dotnet DocMind.Api.dll prompts list
dotnet DocMind.Api.dll prompts export chat.answer 1 "$private_dir/answer.json"
```

Set `private_dir` to an existing owner-only directory outside the checkout.
Find the row with `active=true`. In this example active is v1, task revision 3
after a previous rollback. Export creates a new file and prints the template
hash. Edit the JSON in a private editor. Preserve `body` and nullable
`correction`. Keep each nonempty part within 16,384 UTF-16 code units. Only
`retrieval.rerank` requires `{{topK}}` once. Only `eval.grounding` has a correction
with `{{claimCount}}` and `{{passageCount}}` once each. Other braces are reserved.
Never include secrets, history or tenant content.

```sh
dotnet DocMind.Api.dll prompts draft chat.answer < "$private_dir/answer.json"
dotnet DocMind.Api.dll prompts list
```

Record the returned task, version and hash. The new immutable draft here is v3.
The active revision stays at 3. To refine again, export the desired version to a
new file, edit and draft again. Every save creates another version. Remove the
protected working copies when finished.

### 2. Trusted evaluator

```sh
dotnet DocMind.Api.dll prompts compare chat.answer 3
```

This compares the current active version with v3 on fixed synthetic fixtures.
It returns an `id` and `comparison`. The report ID identifies this exact pair,
hashes, task revision, fixture digest and contract revision. A successful command
can store a **failed** contract result. Check `passed`. No publish happens here.

### 3. Publisher reviewing the report

```sh
dotnet DocMind.Api.dll prompts list
dotnet DocMind.Api.dll prompts report 6e18e401-6c79-4ab1-929d-85e4da206b40
```

Match the evaluator login and time, active and candidate IDs, hashes and revision
against the intended change. Inspect both templates privately via export if
needed. Check the fixture digest and contract revision against the trusted runner.
Read `results.scope`, `mode`, `unmeasured` and both arrays of checks for citation,
missing evidence, injection and format. Reject incomplete or unexplained reports.
Use judgment on quality. There is no automatic quality threshold.

- **scripted** uses fake replies to check message construction, validation and
  fallback contracts. A pass cannot establish quality or safety. Timings are
  local harness time. Model responses, inference latency, tokens and cost are
  unmeasured. Null means unavailable.
- **scripted+live** requires an explicit `--live` after the version on the compare
  command. It may incur charges. Obtain budget and endpoint authorization first.
  The runner also replays the first synthetic request per valid fixture per arm
  against the configured model. The live rows use limited heuristics and cannot
  establish general quality or safety. `expectedOutput` is a heuristic observation,
  outside contract pass/fail. Live latency describes that call only. Cost is an
  estimate from both reported token counts and the supplied rates. Without those
  inputs it remains null. Actual billed cost is unknown.

### 4. Publisher switching and rolling back

```sh
dotnet DocMind.Api.dll prompts publish chat.answer 3 3 d5af3b22-9f05-4baf-93bf-ad24ff53fcac --reviewed 6e18e401-6c79-4ab1-929d-85e4da206b40
dotnet DocMind.Api.dll prompts list
```

The numeric arguments are target **version** then expected current **revision**.
The first UUID identifies this operation. The report UUID follows `--reviewed`.
The example returns v3 at revision 4. Verify the intended hash and revision on
new requests on each replica after the configured refresh interval. Already
pinned requests retain their snapshot. To revert to the previously active v1
while revision 4 is current, run the following only if rollback is intended.

```sh
dotnet DocMind.Api.dll prompts rollback chat.answer 1 4 35973683-bf79-4db9-9422-f37a44587b9b
dotnet DocMind.Api.dll prompts list
```

The result is v1 at revision 5. History remains intact. Rollback requires a
previous activation of the target on this task. A new publish needs a report
against the new revision.

## Recovery

- Exit 0 indicates command completion. Exit 1 returns a safe error. Exit 130
  indicates cancellation during execution. After an uncertain transition, check
  `list` and replay the identical operation as the same login with the original
  operation UUID. Check current state separately because other changes may have
  followed. For an uncertain draft save, inspect versions before resubmitting.
- `operator_connection_missing` or `configuration_unavailable` means check the
  injected key, empty overrides and shipped JSON beside the DLL.
  `operator_access_denied` means verify effective grants and the chosen login.
  Never substitute the owner or API connection.
- `invalid_input` means check syntax, task case, IDs, JSON and placeholders.
  `conflict_or_invalid_review` means inspect revision, review binding, contract
  outcome and rollback eligibility. On stale revision compare again and review
  the fresh report before a new publish.
- `operation_unavailable` can indicate connectivity, file creation or provider
  failure. Check service health and protected diagnostics without dumping secrets.
  A failed compare cannot switch the pointer. Do not automatically retry paid runs.
- On missing or corrupt active state, isolate affected operations. After expiry,
  new calls stop or use only the safe outcomes in [SPEC §4.3](SPEC.md#43-request-pinning-and-failure-behavior).
  Restore connectivity or grants first. For damaged records, have the DBA verify
  backups and the activation journal on an isolated restore, reconcile the latest
  consistent versions, hashes, heads, reports and audit history, then restore under
  change control and verify fresh reads. Avoid reseeding or downgrading the schema.

## Publishing the bundled v2 prompt drafts (`chat.answer`, `ocr.vision.figure`, `agent.planner`)

Ready-to-publish v2 drafts live under [docs/prompts/v2/](prompts/v2/) (natural conversational `chat.answer`, stamp/signature/barcode-aware `ocr.vision.figure`, and multi-SKU-splitting `agent.planner`). All drafts satisfy `PromptTemplate.ValidateAndHash` (no `{`/`}` braces). Publish each task through the standard role-separated CLI flow:

```sh
# 1. Editor role: stage draft version 2
ConnectionStrings__PromptOperator="$EDITOR_CONN" \
  dotnet DocMind.Api.dll prompts draft chat.answer < docs/prompts/v2/chat.answer.json
ConnectionStrings__PromptOperator="$EDITOR_CONN" \
  dotnet DocMind.Api.dll prompts draft ocr.vision.figure < docs/prompts/v2/ocr.vision.figure.json
ConnectionStrings__PromptOperator="$EDITOR_CONN" \
  dotnet DocMind.Api.dll prompts draft agent.planner < docs/prompts/v2/agent.planner.json

# 2. Evaluator role: run scripted (or --live) comparison and record the returned report UUIDs
ConnectionStrings__PromptOperator="$EVALUATOR_CONN" dotnet DocMind.Api.dll prompts compare chat.answer 2
ConnectionStrings__PromptOperator="$EVALUATOR_CONN" dotnet DocMind.Api.dll prompts compare ocr.vision.figure 2
ConnectionStrings__PromptOperator="$EVALUATOR_CONN" dotnet DocMind.Api.dll prompts compare agent.planner 2

# 3. Publisher role: activate version 2 from revision 1 using each reviewed report UUID
ConnectionStrings__PromptOperator="$PUBLISHER_CONN" \
  dotnet DocMind.Api.dll prompts publish chat.answer 2 1 "$(uuidgen)" --reviewed "$CHAT_REPORT_ID"
ConnectionStrings__PromptOperator="$PUBLISHER_CONN" \
  dotnet DocMind.Api.dll prompts publish ocr.vision.figure 2 1 "$(uuidgen)" --reviewed "$FIGURE_REPORT_ID"
ConnectionStrings__PromptOperator="$PUBLISHER_CONN" \
  dotnet DocMind.Api.dll prompts publish agent.planner 2 1 "$(uuidgen)" --reviewed "$PLANNER_REPORT_ID"
```
