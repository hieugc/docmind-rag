import test from "node:test";
import assert from "node:assert/strict";
import * as evaluation from "../components/manage/evalSummary.ts";

const legacy = { topK: 3, recallAtK: 0.75, meanReciprocalRank: 0.5, report: { cases: [] } };
const run = (value, count) => ({
  ...legacy,
  report: { cases: [], retrieval: { version: 2, recallAtK: { value, count }, mrrAtK: { value, count } } },
});

test("unranked evaluation stays unavailable while a measured miss is zero", () => {
  assert.equal(typeof evaluation.retrievalScores, "function");
  assert.equal(evaluation.retrievalScores(run(null, 0)).recall, null);
  assert.equal(evaluation.retrievalScores(run(null, 0)).mrr, null);
  assert.equal(evaluation.retrievalScores(run(0, 1)).recall, 0);
  assert.equal(evaluation.retrievalScores(run(0, 1)).mrr, 0);
  assert.equal(evaluation.retrievalScores(legacy).recall, 0.75);
  assert.equal(evaluation.retrievalScores(legacy).mrr, 0.5);
});

test("comparisons require the same scoring version and the same source versions", () => {
  const versioned = (version) => {
    const result = run(0, 1);
    result.report.cases = [{ query: "VAT", retrieval: { requiredSources: [{ documentId: "a", version }] } }];
    return evaluation.evalCorpusKey(result);
  };
  assert.notEqual(evaluation.evalCorpusKey(legacy), evaluation.evalCorpusKey(run(null, 0)));
  assert.notEqual(versioned(1), versioned(2));
  assert.equal(versioned(1), versioned(1));
});

test("unranked and refusal cases cannot look like a scored miss", () => {
  const item = { hitAtK: false, topSources: [], expectedSourceFile: "a.md" };
  const score = { ranking: null, final: { requiredSources: 1, foundSources: 1, requiredFacts: 2, foundFacts: 1 } };
  assert.equal(evaluation.outcomeLabel(item), "Miss");
  assert.equal(evaluation.outcomeLabel({ ...item, retrieval: score }), "Not ranked");
  assert.equal(evaluation.outcomeLabel({ ...item, retrieval: { expectRefusal: true, refusalCorrect: true } }), "Correct refusal");
  assert.match(evaluation.evidenceLabel({ ...item, retrieval: score }), /Final sources 1\/1 · Facts 1\/2/);
});
