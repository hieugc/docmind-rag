import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";

test("Wave 3 F5 session restore scopes storage by tenant and validates session membership", async () => {
  const mod = await import("../components/workspace/sessionRestore.ts");
  const store = new Map();
  const fakeStorage = {
    get length() { return store.size; },
    key(index) { return Array.from(store.keys())[index] ?? null; },
    getItem(k) { return store.get(k) ?? null; },
    setItem(k, v) { store.set(k, v); },
    removeItem(k) { store.delete(k); },
  };

  mod.writeSavedWorkspaceState(fakeStorage, "tenant-a", "nb-1", "sess-1");
  mod.writeSavedWorkspaceState(fakeStorage, "tenant-b", "nb-2", "sess-2");

  const readA = mod.readSavedWorkspaceState(fakeStorage, "tenant-a");
  assert.deepEqual(readA, { notebookId: "nb-1", sessionId: "sess-1" });
  assert.equal(mod.resolveRestoredSessionId(readA, "nb-1", ["sess-1", "sess-9"]), "sess-1");
  // Never leak session across notebooks or deleted sessions
  assert.equal(mod.resolveRestoredSessionId(readA, "nb-other", ["sess-1"]), null);
  assert.equal(mod.resolveRestoredSessionId(readA, "nb-1", ["sess-9"]), null);

  mod.clearSavedWorkspaceState(fakeStorage);
  assert.equal(mod.readSavedWorkspaceState(fakeStorage, "tenant-a"), null);
  assert.equal(mod.readSavedWorkspaceState(fakeStorage, "tenant-b"), null);
});

test("N2 evidenceUi classifies verified, partial/missing, outside-OCR, and conflicting findings", async () => {
  const mod = await import("../components/workspace/evidenceUi.ts");

  assert.equal(mod.summarizeEvidenceStatus(null), null);
  assert.equal(mod.summarizeEvidenceStatus({
    findings: [],
    verifiedRequiredCount: 0,
    applicableRequiredCount: 0,
    evidenceCoverage: null,
    hasConflicts: false,
    hasUnindexedGap: false,
    missingFacts: [],
    conflictingFacts: [],
  }), null);

  const conflict = mod.summarizeEvidenceStatus({
    findings: [{ factType: "price", subject: "PUMP-X500", status: "Conflicting", summary: "45M vs 51.5M", locations: [] }],
    verifiedRequiredCount: 0,
    applicableRequiredCount: 1,
    evidenceCoverage: 0,
    hasConflicts: true,
    hasUnindexedGap: false,
    missingFacts: [],
    conflictingFacts: ["price"],
  });
  assert.equal(conflict?.tone, "rose");
  assert.match(conflict?.label ?? "", /conflict/i);

  const unindexed = mod.summarizeEvidenceStatus({
    findings: [{ factType: "page", subject: "Page 33", status: "OutsideIndexedPages", summary: "Indexed 1-30", locations: [] }],
    verifiedRequiredCount: 0,
    applicableRequiredCount: 1,
    evidenceCoverage: 0,
    hasConflicts: false,
    hasUnindexedGap: true,
    missingFacts: [],
    conflictingFacts: [],
  });
  assert.equal(unindexed?.tone, "amber");
  assert.match(unindexed?.label ?? "", /outside|ocr/i);

  const verified = mod.summarizeEvidenceStatus({
    findings: [{ factType: "price", subject: "TURB-900X", status: "Verified", summary: "OK", locations: [] }],
    verifiedRequiredCount: 2,
    applicableRequiredCount: 2,
    evidenceCoverage: 1,
    hasConflicts: false,
    hasUnindexedGap: false,
    missingFacts: [],
    conflictingFacts: [],
  });
  assert.equal(verified?.tone, "emerald");
  assert.match(verified?.label ?? "", /2\/2/);
});

test("N1.1 custom eval JSON parser accepts raw EvalQuery[] and wrapped payloads while rejecting invalid JSON", async () => {
  const mod = await import("../components/manage/evalCustomPayload.ts");

  assert.deepEqual(mod.parseCustomEvalQueriesJson("   "), { queries: null });

  const rawArray = mod.parseCustomEvalQueriesJson(JSON.stringify([
    { query: "Compare TURB-900X", expectedSourceFile: "alpha.pdf", expectRefusal: false },
  ]));
  assert.equal(rawArray.error, undefined);
  assert.equal(rawArray.queries?.length, 1);

  const wrapped = mod.parseCustomEvalQueriesJson(JSON.stringify({
    queries: [{ query: "Refusal trap", expectRefusal: true }],
  }));
  assert.equal(wrapped.error, undefined);
  assert.equal(wrapped.queries?.length, 1);

  const invalid = mod.parseCustomEvalQueriesJson("{ bad json");
  assert.ok(invalid.error);
  assert.equal(invalid.queries, null);

  const missingQuery = mod.parseCustomEvalQueriesJson(JSON.stringify([{ expectedSourceFile: "a.pdf" }]));
  assert.ok(missingQuery.error);
});

test("V4 workspace and eval components wire N1.1, N2, N3, N6, N7, and Wave 3 contracts", () => {
  const base = path.resolve(import.meta.dirname, "..");
  const chatSrc = fs.readFileSync(path.join(base, "components/workspace/ChatWorkspacePanel.tsx"), "utf8");
  const hookSrc = fs.readFileSync(path.join(base, "components/workspace/useWorkspace.ts"), "utf8");
  const pageSrc = fs.readFileSync(path.join(base, "app/page.tsx"), "utf8");
  const evalSrc = fs.readFileSync(path.join(base, "components/manage/EvalPanel.tsx"), "utf8");
  const signOutSrc = fs.readFileSync(path.join(base, "components/auth/useGuardedSignOut.ts"), "utf8");

  assert.match(chatSrc, /EvidenceStatusBadge/);
  assert.match(chatSrc, /retrievalMode/);
  assert.match(hookSrc, /retrievalMode/);
  assert.match(hookSrc, /readSavedWorkspaceState/);
  assert.match(signOutSrc, /clearSavedWorkspaceState/);
  assert.match(pageSrc, /ExternalSyncPanel/);
  assert.match(pageSrc, /EntityLookupPanel/);
  assert.match(evalSrc, /parseCustomEvalQueriesJson/);
  assert.match(evalSrc, /topK/);
});
