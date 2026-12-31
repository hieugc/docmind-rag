interface Metric {
  value: number | null;
  count: number;
}

interface RetrievalSummary {
  version: number;
  recallAtK: Metric;
  mrrAtK: Metric;
  sourceCoverage: Metric;
  factCoverage: Metric;
  recoveryCoverage: Metric;
  refusalAccuracy: Metric;
}

interface CaseRetrieval {
  requiredSources: { documentId: string; version: number; facts?: object[] | null }[] | null;
  expectedKeywords: string[];
  expectRefusal: boolean;
  refusalCorrect: boolean | null;
  ranking: { hitAtK: boolean; recallAtK: number; rrAtK: number } | null;
  final: { foundSources: number; requiredSources: number; foundFacts: number; requiredFacts: number };
}

export interface EvalCaseData {
  retrieval?: CaseRetrieval | null;
  query: string;
  expectedSourceFile: string;
  hitAtK: boolean;
  reciprocalRank: number;
  retrievalMs: number;
  topSources: string[];
  faithfulnessScore?: number | null;
  citationAccuracy?: number | null;
  reranked?: boolean;
  rerankFallback?: boolean;
  groundingStatus?: string | null;
  claimCount?: number | null;
  citationCount?: number | null;
  citationRecall?: number | null;
  outOfRangeCitationsCount?: number | null;
  topRerankScore?: number | null;
  abstained?: boolean;
  filteredByCutoffCount?: number | null;
  feedbackId?: string | null;
  tier?: string | null;
  answerRelevancy?: number | null;
}

export interface EvalReportData {
  retrieval?: RetrievalSummary | null;
  totalQueries: number;
  cases: EvalCaseData[];
  pipeline?: string | null;
  rerankedCases?: number;
  rerankFallbackCases?: number;
  chatModel?: string | null;
  embeddingModel?: string | null;
  judgedCases?: number | null;
  judgeCoverage?: number | null;
  citationRecall?: number | null;
  answerRelevancy?: number | null;
}

export interface EvalCoverageSummary {
  totalCases: number;
  judgedCases?: number;
  judgeCoverage?: number;
  lowCoverage: boolean;
  citationRecall?: number | null;
}

export function summarizeEvalCoverage(report?: EvalReportData | null): EvalCoverageSummary {
  if (!report) return { totalCases: 0, lowCoverage: false };
  const totalCases = report.totalQueries ?? report.cases.length;
  const judgedCases = report.judgedCases ?? report.cases.filter((item) => item.faithfulnessScore != null).length;
  const judgeCoverage = report.judgeCoverage ?? (totalCases > 0 ? judgedCases / totalCases : undefined);
  const lowCoverage = judgeCoverage != null && totalCases > 0 && judgeCoverage < 0.9;
  return {
    totalCases,
    judgedCases,
    judgeCoverage,
    lowCoverage,
    citationRecall: report.citationRecall ?? null,
  };
}

interface RunScores {
  topK: number;
  recallAtK: number;
  meanReciprocalRank: number;
  report: EvalReportData | null;
}

export function retrievalScores(run?: RunScores) {
  const metrics = run?.report?.retrieval;
  // Legacy numeric columns cannot represent an inapplicable score.
  return {
    recall: metrics ? metrics.recallAtK.value : run?.recallAtK,
    mrr: metrics ? metrics.mrrAtK.value : run?.meanReciprocalRank,
  };
}

export function evalCorpusKey(run: RunScores) {
  return JSON.stringify([run.topK, run.report?.retrieval?.version ?? 1, run.report?.cases.map((item) => [
    item.query, item.expectedSourceFile, item.retrieval?.expectedKeywords,
    item.retrieval?.requiredSources, item.retrieval?.expectRefusal,
  ])]);
}

export function outcomeLabel(item: EvalCaseData) {
  const score = item.retrieval;
  if (score?.expectRefusal) {
    if (score.refusalCorrect == null) return "Refusal unscored";
    return score.refusalCorrect ? "Correct refusal" : "Expected refusal";
  }
  if (score && !score.ranking) return "Not ranked";
  return item.hitAtK ? "Hit" : "Miss";
}

export function evidenceLabel(item: EvalCaseData) {
  const score = item.retrieval;
  if (!score) return `Expected ${item.expectedSourceFile} · Retrieved ${item.topSources.join(", ") || "—"}`;
  const { foundSources, requiredSources, foundFacts, requiredFacts } = score.final;
  return [
    score.ranking && `Direct recall ${(score.ranking.recallAtK * 100).toFixed(1)}%`,
    requiredSources > 0 && `Final sources ${foundSources}/${requiredSources}`,
    requiredFacts > 0 && `Facts ${foundFacts}/${requiredFacts}`,
    item.expectedSourceFile && !score.expectRefusal && `Expected ${item.expectedSourceFile}`,
    `Direct sources ${item.topSources.join(", ") || "—"}`,
  ].filter(Boolean).join(" · ");
}
