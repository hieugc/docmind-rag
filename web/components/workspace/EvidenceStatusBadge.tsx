"use client";

import { useState } from "react";
import { AlertTriangle, CheckCircle2, ChevronDown, FileWarning } from "lucide-react";
import { summarizeEvidenceStatus } from "./evidenceUi";
import type { Citation, EvidenceAssessment, EvidenceFactStatus, EvidenceLocation } from "./types";

const STATUS_BADGE: Record<EvidenceFactStatus, string> = {
  Verified: "border-emerald-500/40 bg-emerald-500/15 text-tone-emerald",
  Missing: "border-amber-500/40 bg-amber-500/15 text-tone-amber",
  Uncertain: "border-amber-500/40 bg-amber-500/15 text-tone-amber",
  OutsideIndexedPages: "border-amber-500/50 bg-amber-500/15 text-tone-amber",
  Conflicting: "border-rose-500/50 bg-rose-500/15 text-tone-rose",
};

const TONE_CLASS = {
  emerald: "border-emerald-500/40 bg-emerald-500/10 text-tone-emerald hover:bg-emerald-500/15",
  amber: "border-amber-500/45 bg-amber-500/10 text-tone-amber hover:bg-amber-500/15",
  rose: "border-rose-500/50 bg-rose-500/10 text-tone-rose hover:bg-rose-500/15",
} as const;

export function EvidenceStatusBadge({
  assessment,
  citations,
  onOpenLocation,
}: {
  assessment?: EvidenceAssessment | null;
  citations?: Citation[];
  onOpenLocation?: (location: EvidenceLocation) => void;
}) {
  const [open, setOpen] = useState(false);
  const summary = summarizeEvidenceStatus(assessment);
  if (!summary || !assessment) return null;

  const Icon = summary.tone === "emerald"
    ? CheckCircle2
    : summary.tone === "rose"
      ? AlertTriangle
      : FileWarning;

  return (
    <div className="inline-flex flex-col items-start gap-1">
      <button
        type="button"
        aria-expanded={open}
        title={summary.detail}
        onClick={() => setOpen((current) => !current)}
        className={`inline-flex items-center gap-1 rounded border px-2 py-0.5 text-[11px] font-medium tabular-nums transition-colors ${TONE_CLASS[summary.tone]}`}
      >
        <Icon size={12} className="shrink-0" />
        <span>{summary.label}</span>
        <ChevronDown size={11} className={`shrink-0 transition-transform ${open ? "rotate-180" : ""}`} />
      </button>

      {open && assessment.findings.length > 0 && (
        <div
          role="region"
          aria-label="Evidence verification details"
          className="mt-1 w-full min-w-[260px] max-w-xl rounded-lg border border-ws-line bg-ws-rail p-2.5 text-xs"
        >
          <p className="mb-1.5 text-[11px] text-ws-muted">{summary.detail}</p>
          <ul className="space-y-1.5">
            {assessment.findings.map((finding, idx) => (
              <li key={`${finding.factType}-${finding.subject}-${idx}`} className="rounded-md border border-ws-line bg-ws-card p-2">
                <div className="flex flex-wrap items-center justify-between gap-1.5">
                  <span className="font-medium text-foreground">
                    <span className="font-mono text-[10px] uppercase text-ws-muted">{finding.factType}</span>
                    {" · "}
                    {finding.subject}
                  </span>
                  <span className={`rounded border px-1.5 py-0.5 font-mono text-[10px] ${STATUS_BADGE[finding.status]}`}>
                    {finding.status}
                  </span>
                </div>
                {finding.summary && <p className="mt-1 break-words text-[11px] text-ws-muted">{finding.summary}</p>}
                {finding.locations.length > 0 && (
                  <div className="mt-1.5 flex flex-wrap gap-1">
                    {finding.locations.map((loc, locIdx) => {
                      const matched = citations?.find((c) => c.chunkId === loc.chunkId);
                      return (
                        <button
                          key={`${loc.chunkId}-${locIdx}`}
                          type="button"
                          onClick={() => onOpenLocation?.(loc)}
                          className="rounded border border-ws-line bg-ws-hover px-1.5 py-0.5 font-mono text-[10px] text-tone-indigo hover:border-indigo-500/60"
                        >
                          {matched ? `[${matched.index}] ` : ""}{loc.fileName}
                          {loc.documentVersion ? ` v${loc.documentVersion}` : ""}
                          {loc.page ? ` · p.${loc.page}` : ""}
                          {loc.sheet ? ` · ${loc.sheet}` : ""}
                        </button>
                      );
                    })}
                  </div>
                )}
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
