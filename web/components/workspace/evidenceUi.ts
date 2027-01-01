import type { EvidenceAssessment } from "./types";

export interface EvidenceBadgeSummary {
  tone: "emerald" | "amber" | "rose";
  label: string;
  detail: string;
}

export function summarizeEvidenceStatus(
  assessment?: EvidenceAssessment | null,
): EvidenceBadgeSummary | null {
  if (!assessment) return null;
  const total = assessment.applicableRequiredCount ?? 0;
  const verified = assessment.verifiedRequiredCount ?? 0;
  if (total === 0 && assessment.findings.length === 0) return null;

  if (assessment.hasConflicts || assessment.conflictingFacts.length > 0) {
    const count = assessment.conflictingFacts.length
      || assessment.findings.filter((f) => f.status === "Conflicting").length;
    return {
      tone: "rose",
      label: `Conflicting sources (${count})`,
      detail: `Conflicting values across sources: ${assessment.conflictingFacts.join(", ") || "inspect findings"}`,
    };
  }

  if (assessment.hasUnindexedGap || assessment.findings.some((f) => f.status === "OutsideIndexedPages")) {
    return {
      tone: "amber",
      label: "Outside OCR pages",
      detail: "Requested page or fact falls outside the currently OCR-indexed page range.",
    };
  }

  const hasGap = assessment.missingFacts.length > 0
    || assessment.findings.some((f) => f.status === "Missing" || f.status === "Uncertain");
  if (hasGap) {
    return {
      tone: "amber",
      label: total > 0 ? `Partial evidence (${verified}/${total})` : "Partial evidence",
      detail: assessment.missingFacts.length > 0
        ? `Missing or unverified: ${assessment.missingFacts.join(", ")}`
        : "Some requested facts require verification.",
    };
  }

  return {
    tone: "emerald",
    label: total > 0 ? `Verified ${verified}/${total}` : "Evidence verified",
    detail: "All detected required facts are backed by scoped source evidence.",
  };
}
