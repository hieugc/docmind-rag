import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";

test("N1.2 OCR page cap helper separates system, account, and effective caps without defaulting unset to 20", async () => {
  const mod = await import("../components/manage/accountUsage.ts");
  assert.equal(typeof mod.summarizeOcrPageLimits, "function", "summarizeOcrPageLimits helper must be exported");

  const unset = mod.summarizeOcrPageLimits({
    maxOcrPagesPerFile: null,
    systemMaxOcrPagesPerFile: 30,
    effectiveMaxOcrPagesPerFile: 30,
  });
  assert.equal(unset.effectivePerFile, 30);
  assert.equal(unset.accountPerFile, null);
  assert.equal(unset.systemPerFile, 30);
  assert.match(unset.accountLabel, /unset|system/i);
  assert.doesNotMatch(unset.effectiveLabel, /\b20p\b/);

  const lower = mod.summarizeOcrPageLimits({
    maxOcrPagesPerFile: 20,
    systemMaxOcrPagesPerFile: 30,
  });
  assert.equal(lower.effectivePerFile, 20);
  assert.equal(lower.accountPerFile, 20);
  assert.equal(lower.systemPerFile, 30);

  const cappedBySystem = mod.summarizeOcrPageLimits({
    maxOcrPagesPerFile: 40,
    systemMaxOcrPagesPerFile: 30,
  });
  assert.equal(cappedBySystem.effectivePerFile, 30);
  assert.equal(cappedBySystem.cappedBySystem, true);
});

test("N1.2 AccountsPanel does not hardcode 20 as unset OCR page cap fallback or mandatory default", () => {
  const panelSource = fs.readFileSync(
    path.resolve(import.meta.dirname, "../components/manage/AccountsPanel.tsx"),
    "utf8",
  );
  assert.doesNotMatch(panelSource, /a\.maxOcrPagesPerFile\s*\?\?\s*20/);
  assert.doesNotMatch(panelSource, /useState\(\s*20\s*\)/);
});
