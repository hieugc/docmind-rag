"use client";

import { AlertTriangle, CheckCircle2, RefreshCw } from "lucide-react";
import { buildOverlayBoxes } from "./adminApi";
import {
  OCR_ERROR_CATEGORIES,
  type AdminInspectorChunk,
  type OcrBatchDiagnostic,
  type OcrInspectedRegion,
  type OcrPageDiagnostics,
  type OcrRawDetection,
  type OverlayBox,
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
  errorCategory: string;
  onErrorCategoryChange: (value: string) => void;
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
  errorCategory,
  onErrorCategoryChange,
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

  const boxes = buildOverlayBoxes(diagnostics, { showAbandon, orderMode });
  const rows = boxes.map((box) => {
    const reg = box.orderIndex != null ? regionByOrder.get(box.orderIndex) : undefined;
    return {
      box,
      task: reg?.promptTask ?? (box.isNoise ? "filtered (noise)" : box.isDuplicate ? "filtered (duplicate)" : "ocr.vision"),
      cacheLabel: reg ? (reg.cacheHit ? "HIT" : "MISS") : "—",
      outcome: box.isNoise ? "Noise" : box.isDuplicate ? "Duplicate" : (reg?.outcome ?? "Pass"),
      batchLabel: reg ? `#${reg.batchIndex + 1}` : "—",
    };
  });

  return (
    <section aria-label="Reading Order Table and Batch Diagnostics" className="flex min-w-0 flex-col gap-3">
      <div className="dm-card max-h-[16rem] overflow-auto">
        <table className="w-full border-collapse text-left text-xs">
          <thead className="sticky top-0 border-b border-ws-line bg-ws-rail text-[11px] text-ws-muted">
            <tr>
              <th scope="col" className="px-3 py-2 font-medium">#</th>
              <th scope="col" className="px-3 py-2 font-medium">Class &amp; Task</th>
              <th scope="col" className="px-2 py-2 font-medium">Conf</th>
              <th scope="col" className="px-2 py-2 font-medium">Batch</th>
              <th scope="col" className="px-2 py-2 font-medium">Cache</th>
              <th scope="col" className="px-3 py-2 text-right font-medium">Outcome</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-ws-line font-mono text-[11px] tabular-nums">
            {rows.length > 0 ? (
              rows.map((row) => {
                const isSelected = selectedBox?.key === row.box.key;
                const outcomeColor =
                  row.outcome === "Failed"
                    ? "text-tone-rose"
                    : row.outcome === "Blocked" || row.outcome === "Unstructured"
                      ? "text-tone-amber"
                      : row.outcome === "Noise" || row.outcome === "Duplicate"
                        ? "text-ws-muted"
                        : "text-tone-emerald";
                return (
                  <tr
                    key={row.box.key}
                    className={isSelected ? "bg-indigo-500/20 text-foreground" : "hover:bg-ws-hover"}
                  >
                    <td className="px-3 py-1.5">
                      <button type="button" onClick={() => onSelectFromRow(row.box)} className="w-full text-left font-medium">
                        {String(row.box.labelIndex).padStart(2, "0")}
                      </button>
                    </td>
                    <td className="px-3 py-1.5">
                      <button type="button" onClick={() => onSelectFromRow(row.box)} className="w-full truncate text-left">
                        {row.box.regionType} · {row.task}
                      </button>
                    </td>
                    <td className="px-2 py-1.5 text-foreground">{row.box.confidence.toFixed(2)}</td>
                    <td className="px-2 py-1.5 text-foreground">{row.batchLabel}</td>
                    <td className={`px-2 py-1.5 ${row.cacheLabel === "HIT" ? "text-tone-emerald" : row.cacheLabel === "MISS" ? "text-tone-rose" : "text-ws-muted"}`}>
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
                <td colSpan={6} className="px-3 py-6 text-center font-sans text-ws-muted">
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
              <span className="text-xs font-semibold text-foreground">
                Region {String(selectedBox.labelIndex).padStart(2, "0")} ·{" "}
                {selectedRegion
                  ? `Batch #${selectedRegion.batchIndex + 1} Diagnostics`
                  : selectedBox.isNoise
                    ? "Discarded Noise (abandon)"
                    : "Duplicate Region"}
              </span>
              <span className="font-mono text-[11px] text-tone-indigo">
                {selectedRegion?.promptTask ?? selectedBox.regionType}
                {selectedRegion?.promptVersion != null ? ` · v${selectedRegion.promptVersion}` : ""}
                {selectedRegion?.promptHash ? ` · ${selectedRegion.promptHash.slice(0, 10)}` : ""}
              </span>
            </div>

            {(selectedRegion?.errorMessage || selectedBatch?.errorMessage) && (
              <div role="alert" className="flex items-start gap-2 rounded-md border border-rose-500/40 bg-rose-500/10 p-2.5 text-xs text-tone-rose">
                <AlertTriangle className="mt-0.5 size-3.5 shrink-0 text-rose-500" />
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

            <div className="grid grid-cols-1 gap-2 rounded border border-ws-line bg-ws-rail p-2.5 font-mono text-[11px] text-foreground tabular-nums sm:grid-cols-2">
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

            <label className="flex flex-1 flex-col gap-1.5 text-xs text-foreground">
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
              <p role="status" className="flex items-center gap-1.5 text-xs text-tone-emerald">
                <CheckCircle2 className="size-3.5 shrink-0" />
                <span>{actionFeedback}</span>
              </p>
            )}

            <div className="flex flex-wrap items-center justify-end gap-2">
              <select
                aria-label="OCR correction error category"
                value={errorCategory}
                onChange={(e) => onErrorCategoryChange(e.target.value)}
                disabled={workingAction !== null || !matchedChunk}
                className="dm-field h-8 !py-0 text-xs disabled:opacity-45"
              >
                {OCR_ERROR_CATEGORIES.map((cat) => (
                  <option key={cat.value} value={cat.value}>{cat.label}</option>
                ))}
              </select>
              <button type="button" disabled={workingAction !== null} onClick={onReOcrPage} className="dm-button">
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
          <p className="py-6 text-center text-xs text-ws-muted">
            Select a region on the page canvas or table above to inspect bounding coordinates, prompt metadata, and OCR output.
          </p>
        )}
      </div>
    </section>
  );
}
