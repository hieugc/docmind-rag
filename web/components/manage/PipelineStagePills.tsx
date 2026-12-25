"use client";

import type { IngestionStageName, PdfStageMetric, PdfStageSummary } from "../workspace/types";

export const REPROCESS_STAGE_OPTIONS: { value: IngestionStageName; label: string }[] = [
  { value: "auto", label: "Auto (Resume)" },
  { value: "render", label: "S1: Render" },
  { value: "layout", label: "S2: Layout" },
  { value: "ocr", label: "S3: OCR" },
  { value: "embed", label: "S4: Embed" },
];

const STAGE_ENTRIES: { key: keyof PdfStageSummary; code: string; title: string }[] = [
  { key: "render", code: "S1", title: "Render" },
  { key: "layout", code: "S2", title: "Layout" },
  { key: "ocr", code: "S3", title: "OCR" },
  { key: "embed", code: "S4", title: "Embed" },
];

function chipTone(status: string): string {
  switch (status) {
    case "Ready":
      return "border-emerald-500/35 bg-emerald-500/15 text-emerald-300";
    case "Processing":
      return "border-indigo-500/50 bg-indigo-500/15 text-indigo-200";
    case "Failed":
      return "border-rose-500/50 bg-rose-500/15 text-rose-300";
    default:
      return "border-zinc-700/80 bg-zinc-900 text-zinc-400";
  }
}

function formatMetric(code: string, title: string, metric: PdfStageMetric, showTitles: boolean): string {
  const prefix = showTitles ? `${code} ${title}` : code;
  if (metric.total <= 0) return prefix;
  const cachedSuffix = metric.cached > 0 ? ` · ${metric.cached}c` : "";
  if (metric.status === "Ready" && metric.completed >= metric.total && !showTitles && metric.cached === 0) {
    return `${prefix} ${metric.total}`;
  }
  return `${prefix} ${metric.completed}/${metric.total}${cachedSuffix}`;
}

export function PipelineStagePills({
  stages,
  showTitles = false,
}: {
  stages?: PdfStageSummary | null;
  showTitles?: boolean;
}) {
  if (!stages) return null;
  return (
    <div
      className="flex flex-wrap items-center gap-1 font-mono text-[10px] tabular-nums"
      aria-label="Four-stage ingestion progress"
    >
      {STAGE_ENTRIES.map(({ key, code, title }) => {
        const metric = stages[key];
        const tooltip = `${code} ${title}: ${metric.status} (${metric.completed}/${metric.total}, ${metric.cached} cached${metric.error ? ` — ${metric.error}` : ""})`;
        return (
          <span
            key={key}
            title={tooltip}
            className={`inline-flex items-center rounded border px-1.5 py-0.5 leading-tight ${chipTone(metric.status)}`}
          >
            {formatMetric(code, title, metric, showTitles)}
          </span>
        );
      })}
    </div>
  );
}
