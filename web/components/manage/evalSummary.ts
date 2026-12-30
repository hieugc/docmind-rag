export interface EvalCaseData {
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
