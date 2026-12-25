"use client";

import { AlertTriangle, CheckCircle2, RefreshCw } from "lucide-react";
import type {
  AdminInspectorChunk,
  OcrBatchDiagnostic,
  OcrInspectedRegion,
  OcrPageDiagnostics,
  OcrRawDetection,
  OverlayBox,
} from "./types";

interface RegionDiagnosticsDrawerProps {
  diagnostics: OcrPageDiagnostics;
  chunks: AdminInspectorChunk[];
  selectedBox: OverlayBox | null;
  onSelectFromRow: (box: OverlayBox) => void;
  showAbandon: boolean;
  orderMode: "xycut" | "onnx";
  draftMarkdown: string;
  onDraftChange: (value: string) => void;
  matchedChunk: AdminInspectorChunk | null;
  onReOcrPage: () => void;
  onSaveChunk: () => void;
  workingAction: string | null;
  actionFeedback: string | null;
}

export function RegionDiagnosticsDrawer({
  diagnostics,
  chunks,
  selectedBox,
  onSelectFromRow,
  showAbandon,
  orderMode,
  draftMarkdown,
  onDraftChange,
  matchedChunk,
  onReOcrPage,
  onSaveChunk,
  workingAction,
  actionFeedback,
}: RegionDiagnosticsDrawerProps) {
  const regionByOrder = new Map<number, OcrInspectedRegion>(
    diagnostics.regions.map((r) => [r.orderIndex, r]),
  );
  const batchByIndex = new Map<number, OcrBatchDiagnostic>(
    diagnostics.batches.map((b) => [b.batchIndex, b]),
  );

  const selectedRegion =
    selectedBox?.orderIndex != null ? regionByOrder.get(selectedBox.orderIndex) ?? null : null;
  const selectedRaw: OcrRawDetection | null =
    selectedBox != null
      ? diagnostics.rawDetections.find((r) => r.rawIndex === selectedBox.rawIndex) ?? null
      : null;
  const selectedBatch =
    selectedRegion != null ? batchByIndex.get(selectedRegion.batchIndex) ?? null : null;

  const rows: {
    box: OverlayBox;
    task: string;
    cacheLabel: string;
    outcome: string;
    batchLabel: string;
  }[] = [];

  const w = diagnostics.imageWidth || 1;
  const h = diagnostics.imageHeight || 1;

  if (orderMode === "onnx" && diagnostics.rawDetections.length > 0) {
    for (const raw of diagnostics.rawDetections) {
      if ((raw.isNoise || raw.isDuplicate) && !showAbandon) continue;
      const kept = raw.keptOrderIndex != null ? regionByOrder.get(raw.keptOrderIndex) : undefined;
      rows.push({
        box: {
          key: `raw-${raw.rawIndex}`,
          labelIndex: raw.rawIndex + 1,
          orderIndex: raw.keptOrderIndex ?? null,
          rawIndex: raw.rawIndex,
          regionType: raw.regionType,
          confidence: raw.confidence,
          leftPct: (raw.left / w) * 100,
          topPct: (raw.top / h) * 100,
          widthPct: ((raw.right - raw.left) / w) * 100,
          heightPct: ((raw.bottom - raw.top) / h) * 100,
          isNoise: raw.isNoise,
          isDuplicate: raw.isDuplicate,
          batchIndex: kept?.batchIndex ?? null,
          outcome: raw.isNoise ? "Discarded" : raw.isDuplicate ? "Duplicate" : (kept?.outcome ?? "Pass"),
          cacheHit: kept?.cacheHit ?? false,
        },
        task: kept?.promptTask ?? (raw.isNoise ? "filtered (noise)" : "deduped"),
        cacheLabel: kept ? (kept.cacheHit ? "HIT" : "MISS") : "—",
        outcome: raw.isNoise ? "Noise" : raw.isDuplicate ? "Duplicate" : (kept?.outcome ?? "Pass"),
        batchLabel: kept ? `#${kept.batchIndex + 1}` : "—",
      });
    }
  } else {
    for (const reg of diagnostics.regions) {
      rows.push({
        box: {
          key: `ord-${reg.orderIndex}`,
          labelIndex: reg.orderIndex + 1,
          orderIndex: reg.orderIndex,
          rawIndex: reg.rawIndex,
          regionType: reg.regionType,
          confidence: reg.confidence,
          leftPct: (reg.left / w) * 100,
          topPct: (reg.top / h) * 100,
          widthPct: ((reg.right - reg.left) / w) * 100,
          heightPct: ((reg.bottom - reg.top) / h) * 100,
          isNoise: false,
          isDuplicate: false,
          batchIndex: reg.batchIndex,
          outcome: reg.outcome,
          cacheHit: reg.cacheHit,
        },
        task: reg.promptTask ?? "ocr.vision",
        cacheLabel: reg.cacheHit ? "HIT" : "MISS",
        outcome: reg.outcome,
        batchLabel: `#${reg.batchIndex + 1}`,
      });
    }
    if (showAbandon) {
      for (const raw of diagnostics.rawDetections) {
        if (!raw.isNoise && !raw.isDuplicate) continue;
        rows.push({
          box: {
            key: `noise-${raw.rawIndex}`,
            labelIndex: raw.rawIndex + 1,
            orderIndex: null,
            rawIndex: raw.rawIndex,
            regionType: raw.regionType,
            confidence: raw.confidence,
            leftPct: (raw.left / w) * 100,
            topPct: (raw.top / h) * 100,
            widthPct: ((raw.right - raw.left) / w) * 100,
            heightPct: ((raw.bottom - raw.top) / h) * 100,
            isNoise: raw.isNoise,
            isDuplicate: raw.isDuplicate,
            batchIndex: null,
            outcome: raw.isNoise ? "Discarded" : "Duplicate",
            cacheHit: false,
          },
          task: raw.isNoise ? "filtered (noise)" : "filtered (duplicate)",
          cacheLabel: "—",
          outcome: raw.isNoise ? "Noise" : "Duplicate",
          batchLabel: "—",
        });
      }
    }
  }

  return (
    <section aria-label="Reading Order Table and Batch Diagnostics" className="flex min-w-0 flex-col gap-3">
      <div className="dm-card max-h-[16rem] overflow-auto">
        <table className="w-full border-collapse text-left text-xs">
          <thead className="sticky top-0 border-b border-zinc-800 bg-panel-low text-[11px] text-zinc-400">
            <tr>
              <th scope="col" className="px-3 py-2 font-medium">#</th>
              <th scope="col" className="px-3 py-2 font-medium">Class &amp; Task</th>
              <th scope="col" className="px-2 py-2 font-medium">Conf</th>
              <th scope="col" className="px-2 py-2 font-medium">Batch</th>
              <th scope="col" className="px-2 py-2 font-medium">Cache</th>
              <th scope="col" className="px-3 py-2 text-right font-medium">Outcome</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-zinc-800/80 font-mono text-[11px] tabular-nums">
            {rows.length > 0 ? (
              rows.map((row) => {
                const isSelected = selectedBox?.key === row.box.key;
                const outcomeColor =
                  row.outcome === "Failed"
                    ? "text-rose-300"
                    : row.outcome === "Blocked" || row.outcome === "Unstructured"
                      ? "text-amber-300"
                      : row.outcome === "Noise" || row.outcome === "Duplicate"
                        ? "text-zinc-500"
                        : "text-emerald-300";
                return (
                  <tr
                    key={row.box.key}
                    className={isSelected ? "bg-indigo-500/20 text-indigo-100" : "hover:bg-panel-high"}
                  >
                    <td className="px-3 py-1.5">
                      <button
                        type="button"
                        onClick={() => onSelectFromRow(row.box)}
                        className="w-full text-left font-medium"
                      >
                        {String(row.box.labelIndex).padStart(2, "0")}
                      </button>
                    </td>
                    <td className="px-3 py-1.5">
                      <button
                        type="button"
                        onClick={() => onSelectFromRow(row.box)}
                        className="w-full truncate text-left"
                      >
                        {row.box.regionType} · {row.task}
                      </button>
                    </td>
                    <td className="px-2 py-1.5 text-zinc-300">{row.box.confidence.toFixed(2)}</td>
                    <td className="px-2 py-1.5 text-zinc-300">{row.batchLabel}</td>
                    <td className={`px-2 py-1.5 ${row.cacheLabel === "HIT" ? "text-emerald-300" : row.cacheLabel === "MISS" ? "text-rose-300" : "text-zinc-500"}`}>
                      {row.cacheLabel}
                    </td>
                    <td className={`px-3 py-1.5 text-right font-sans font-medium ${outcomeColor}`}>
                      {row.outcome}
                    </td>
                  </tr>
                );
              })
            ) : (
              <tr>
                <td colSpan={6} className="px-3 py-6 text-center font-sans text-zinc-400">
                  No layout regions recorded for this page.
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>

      <div className="dm-card flex flex-1 flex-col gap-3 p-3 sm:p-4">
        {selectedBox ? (
          <>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span className="text-xs font-semibold text-zinc-100">
                Region {String(selectedBox.labelIndex).padStart(2, "0")} ·{" "}
                {selectedRegion
                  ? `Batch #${selectedRegion.batchIndex + 1} Diagnostics`
                  : selectedBox.isNoise
                    ? "Discarded Noise (abandon)"
                    : "Duplicate Region"}
              </span>
              <span className="font-mono text-[11px] text-indigo-300">
                {selectedRegion?.promptTask ?? selectedBox.regionType}
                {selectedRegion?.promptVersion != null ? ` · v${selectedRegion.promptVersion}` : ""}
                {selectedRegion?.promptHash ? ` · ${selectedRegion.promptHash.slice(0, 10)}` : ""}
              </span>
            </div>

            {(selectedRegion?.errorMessage || selectedBatch?.errorMessage) && (
              <div role="alert" className="flex items-start gap-2 rounded-md border border-rose-500/40 bg-rose-500/10 p-2.5 text-xs text-rose-200">
                <AlertTriangle className="mt-0.5 size-3.5 shrink-0 text-rose-400" />
                <div className="min-w-0 flex-1 space-y-0.5">
                  <p className="font-medium">
                    Batch #{(selectedRegion?.batchIndex ?? 0) + 1}
                    {selectedRegion?.attempts ? ` · Attempt ${selectedRegion.attempts}` : ""} ({selectedRegion?.outcome})
                  </p>
                  <p className="break-words font-mono text-[11px]">
                    {selectedRegion?.errorMessage ?? selectedBatch?.errorMessage}
                  </p>
                </div>
              </div>
            )}

            <div className="grid grid-cols-1 gap-2 rounded border border-zinc-800 bg-panel-low p-2.5 font-mono text-[11px] text-zinc-300 tabular-nums sm:grid-cols-2">
              <span>
                px: [
                {selectedRegion
                  ? `${Math.round(selectedRegion.left)}, ${Math.round(selectedRegion.top)}, ${Math.round(selectedRegion.right)}, ${Math.round(selectedRegion.bottom)}`
                  : selectedRaw
                    ? `${Math.round(selectedRaw.left)}, ${Math.round(selectedRaw.top)}, ${Math.round(selectedRaw.right)}, ${Math.round(selectedRaw.bottom)}`
                    : "—"}
                ]
              </span>
              <span>
                pt: [
                {selectedRegion?.bbox?.length === 4
                  ? selectedRegion.bbox.map((v) => v.toFixed(1)).join(", ")
                  : "—"}
                ]
              </span>
            </div>

            <label className="flex flex-1 flex-col gap-1.5 text-xs text-zinc-300">
              <span>
                {matchedChunk
                  ? `Extracted Markdown (Chunk #${matchedChunk.chunkIndex + 1} · ${chunks.length} on page)`
                  : "Extracted Markdown / Raw Output"}
              </span>
              <textarea
                rows={4}
                aria-label="Extracted Markdown editor"
                value={draftMarkdown}
                readOnly={!matchedChunk}
                onChange={(e) => onDraftChange(e.target.value)}
                placeholder={
                  selectedBox.isNoise
                    ? "Noise region discarded before Vision OCR."
                    : "No extracted Markdown recorded (failed or empty batch)."
                }
                className="dm-field min-h-24 flex-1 resize-y p-2.5 font-mono text-xs leading-relaxed read-only:opacity-80"
              />
            </label>

            {actionFeedback && (
              <p role="status" className="flex items-center gap-1.5 text-xs text-emerald-300">
                <CheckCircle2 className="size-3.5 shrink-0" />
                <span>{actionFeedback}</span>
              </p>
            )}

            <div className="flex flex-wrap items-center justify-end gap-2">
              <button
                type="button"
                disabled={workingAction !== null}
                onClick={onReOcrPage}
                className="dm-button"
              >
                <RefreshCw className={`size-3.5 ${workingAction === "reocr" ? "animate-spin" : ""}`} />
                {workingAction === "reocr" ? "Re-OCR…" : "Re-OCR"}
              </button>
              <button
                type="button"
                disabled={workingAction !== null || !matchedChunk || !draftMarkdown.trim()}
                onClick={onSaveChunk}
                className="dm-button dm-primary"
              >
                {workingAction === "save" ? "Saving…" : "Save & Re-embed"}
              </button>
            </div>
          </>
        ) : (
          <p className="py-6 text-center text-xs text-zinc-400">
            Select a region on the page canvas or table above to inspect bounding coordinates, prompt metadata, and OCR output.
          </p>
        )}
      </div>
    </section>
  );
}
