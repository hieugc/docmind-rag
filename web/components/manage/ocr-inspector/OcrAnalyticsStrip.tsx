"use client";

import { useEffect, useState } from "react";
import { BarChart3, Download, Loader2 } from "lucide-react";
import { exportOcrGoldenDataset, fetchOcrAnalytics } from "./adminApi";
import type { OcrLearningAnalytics } from "./types";

interface OcrAnalyticsStripProps {
  tenantFilter: string;
  refreshTick: number;
  onError: (message: string) => void;
}

export function OcrAnalyticsStrip({ tenantFilter, refreshTick, onError }: OcrAnalyticsStripProps) {
  const [analytics, setAnalytics] = useState<OcrLearningAnalytics | null>(null);
  const [exporting, setExporting] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    void fetchOcrAnalytics(tenantFilter || undefined, controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) setAnalytics(data);
      })
      .catch(() => {
        // Non-blocking analytics strip; core inspector toolbar surfaces auth/network errors.
      });
    return () => controller.abort();
  }, [tenantFilter, refreshTick]);

  async function handleExportGolden() {
    if (exporting) return;
    setExporting(true);
    try {
      const payload = await exportOcrGoldenDataset({
        tenantId: tenantFilter || undefined,
        limit: 500,
      });
      const blob = new Blob([JSON.stringify(payload, null, 2)], { type: "application/json" });
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = `docmind-ocr-golden-${new Date().toISOString().slice(0, 10)}.json`;
      document.body.appendChild(a);
      a.click();
      a.remove();
      URL.revokeObjectURL(url);
    } catch (err) {
      onError(err instanceof Error ? err.message : "Failed to export golden OCR dataset.");
    } finally {
      setExporting(false);
    }
  }

  if (!analytics) return null;

  const needsReviewPct = (analytics.needsReviewRate * 100).toFixed(1);
  const avgCerPct = analytics.averageCer != null ? `${(analytics.averageCer * 100).toFixed(1)}%` : "—";

  return (
    <div className="flex flex-wrap items-center justify-between gap-2 border-b border-ws-line bg-ws-panel/60 px-4 py-2 text-xs sm:px-6">
      <div className="flex min-w-0 flex-wrap items-center gap-2">
        <span className="inline-flex items-center gap-1.5 font-medium text-foreground">
          <BarChart3 className="size-3.5 text-tone-indigo" />
          OCR Learning
        </span>
        <span className="rounded border border-emerald-500/30 bg-emerald-500/10 px-2 py-0.5 tabular-nums text-tone-emerald">
          Verified: {analytics.verifiedDocuments}/{analytics.totalOcrDocuments}
        </span>
        <span className="rounded border border-amber-500/30 bg-amber-500/10 px-2 py-0.5 tabular-nums text-tone-amber">
          Needs Review: {analytics.needsReviewDocuments} ({needsReviewPct}%)
        </span>
        <span className="rounded border border-ws-line bg-background px-2 py-0.5 tabular-nums text-ws-muted">
          Corrections: {analytics.totalCorrections} · Avg CER: {avgCerPct}
        </span>
        {analytics.byPipelineMode.map((m) => (
          <span key={m.pipelineMode} className="rounded border border-ws-line bg-background px-2 py-0.5 font-mono text-[11px] tabular-nums text-ws-muted">
            {m.pipelineMode}: {m.documents}
          </span>
        ))}
        {analytics.correctionsByCategory.slice(0, 3).map((cat) => (
          <span key={cat.errorCategory} className="rounded border border-indigo-500/30 bg-indigo-500/10 px-2 py-0.5 text-[11px] tabular-nums text-tone-indigo">
            {cat.errorCategory}: {cat.count}
          </span>
        ))}
      </div>

      <button
        type="button"
        disabled={exporting}
        onClick={() => void handleExportGolden()}
        className="dm-button h-7 shrink-0 gap-1.5 text-[11px]"
      >
        {exporting ? <Loader2 className="size-3 animate-spin" /> : <Download className="size-3" />}
        Export Golden JSON
      </button>
    </div>
  );
}
