"use client";

import { useEffect, useMemo, useRef, useState } from "react";
import { Loader2, ZoomIn, ZoomOut } from "lucide-react";
import { buildOverlayBoxes, fetchPreviewBlob } from "./adminApi";
import type { OcrPageDiagnostics, OverlayBox } from "./types";

const REGION_STYLES: Record<string, { border: string; badge: string; fill: string }> = {
  title: {
    border: "border-indigo-400",
    badge: "bg-indigo-600 text-white",
    fill: "bg-indigo-500/15",
  },
  figure: {
    border: "border-sky-400",
    badge: "bg-sky-600 text-white",
    fill: "bg-sky-500/10",
  },
  figure_caption: {
    border: "border-emerald-400",
    badge: "bg-emerald-700 text-white",
    fill: "bg-emerald-500/10",
  },
  table: {
    border: "border-emerald-400",
    badge: "bg-emerald-600 text-white",
    fill: "bg-emerald-500/15",
  },
  table_caption: {
    border: "border-teal-400",
    badge: "bg-teal-700 text-white",
    fill: "bg-teal-500/10",
  },
  isolate_formula: {
    border: "border-amber-400",
    badge: "bg-amber-600 text-zinc-950",
    fill: "bg-amber-500/15",
  },
  formula_caption: {
    border: "border-amber-300",
    badge: "bg-amber-700 text-white",
    fill: "bg-amber-500/10",
  },
};

const DEFAULT_STYLE = {
  border: "border-zinc-400",
  badge: "bg-zinc-700 text-zinc-100",
  fill: "bg-zinc-500/10",
};

interface PageDetectionCanvasProps {
  documentId: string;
  pageNumber: number;
  hasPreview: boolean;
  adminKey: string;
  diagnostics: OcrPageDiagnostics;
  selectedKey: string | null;
  onSelectBox: (box: OverlayBox) => void;
  showOrderNumbers: boolean;
  onToggleOrderNumbers: (next: boolean) => void;
  showAbandon: boolean;
  onToggleAbandon: (next: boolean) => void;
  showBatchGrouping: boolean;
  onToggleBatchGrouping: (next: boolean) => void;
  orderMode: "xycut" | "onnx";
  onChangeOrderMode: (mode: "xycut" | "onnx") => void;
}

export function PageDetectionCanvas({
  documentId,
  pageNumber,
  hasPreview,
  adminKey,
  diagnostics,
  selectedKey,
  onSelectBox,
  showOrderNumbers,
  onToggleOrderNumbers,
  showAbandon,
  onToggleAbandon,
  showBatchGrouping,
  onToggleBatchGrouping,
  orderMode,
  onChangeOrderMode,
}: PageDetectionCanvasProps) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const [zoomPct, setZoomPct] = useState(100);
  const [loadingPreview, setLoadingPreview] = useState(false);
  const [previewError, setPreviewError] = useState<string | null>(null);

  const boxes = useMemo(
    () => buildOverlayBoxes(diagnostics, { showAbandon, orderMode }),
    [diagnostics, showAbandon, orderMode],
  );

  // Render larger outer boxes first so nested child regions stay clickable above parent fills.
  const sortedBoxes = useMemo(
    () =>
      boxes.toSorted(
        (a, b) => b.widthPct * b.heightPct - a.widthPct * a.heightPct,
      ),
    [boxes],
  );

  useEffect(() => {
    if (!hasPreview || !documentId) {
      const canvas = canvasRef.current;
      const ctx = canvas?.getContext("2d");
      if (canvas && ctx) ctx.clearRect(0, 0, canvas.width, canvas.height);
      return;
    }

    const controller = new AbortController();
    let objectUrl: string | undefined;

    void fetchPreviewBlob(adminKey, documentId, pageNumber, controller.signal)
      .then((blob) => {
        if (controller.signal.aborted) return;
        objectUrl = URL.createObjectURL(blob);
        const image = new Image();
        image.onload = () => {
          if (controller.signal.aborted || !canvasRef.current) return;
          const el = canvasRef.current;
          el.width = image.naturalWidth;
          el.height = image.naturalHeight;
          const ctx = el.getContext("2d");
          ctx?.drawImage(image, 0, 0);
          setLoadingPreview(false);
          setPreviewError(null);
        };
        image.onerror = () => {
          if (!controller.signal.aborted) {
            setLoadingPreview(false);
            setPreviewError("Unable to decode preview PNG.");
          }
        };
        setLoadingPreview(true);
        image.src = objectUrl;
      })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) {
          setLoadingPreview(false);
          setPreviewError(error instanceof Error ? error.message : "Failed to load page preview.");
        }
      });

    return () => {
      controller.abort();
      if (objectUrl) URL.revokeObjectURL(objectUrl);
    };
  }, [adminKey, documentId, hasPreview, pageNumber]);

  const aspectRatio =
    diagnostics.imageWidth > 0 && diagnostics.imageHeight > 0
      ? `${diagnostics.imageWidth} / ${diagnostics.imageHeight}`
      : "85 / 110";
  const scalePx = diagnostics.renderScalePx ?? (diagnostics.imageHeight > 0 ? diagnostics.imageHeight : null);
  const scaleLabel = scalePx ? `${scalePx}px` : "rendered";

  return (
    <section
      aria-label="Page Raster Canvas"
      className="dm-card flex min-w-0 flex-col gap-3 p-3 sm:p-4"
    >
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-ws-line pb-2.5">
        <div className="flex flex-wrap items-center gap-x-3 gap-y-1.5 text-xs">
          <label className="inline-flex cursor-pointer items-center gap-1.5 text-foreground">
            <input
              type="checkbox"
              checked={showOrderNumbers}
              onChange={(e) => onToggleOrderNumbers(e.target.checked)}
              className="size-3.5 accent-indigo-500"
            />
            Order #
          </label>
          <label className="inline-flex cursor-pointer items-center gap-1.5 text-foreground">
            <input
              type="checkbox"
              checked={showAbandon}
              onChange={(e) => onToggleAbandon(e.target.checked)}
              className="size-3.5 accent-indigo-500"
            />
            Abandon
          </label>
          <label className="inline-flex cursor-pointer items-center gap-1.5 text-foreground">
            <input
              type="checkbox"
              checked={showBatchGrouping}
              onChange={(e) => onToggleBatchGrouping(e.target.checked)}
              className="size-3.5 accent-indigo-500"
            />
            Batch
          </label>
          <label className="inline-flex cursor-pointer items-center gap-1.5 text-ws-muted">
            <input
              type="checkbox"
              checked={orderMode === "onnx"}
              onChange={(e) => onChangeOrderMode(e.target.checked ? "onnx" : "xycut")}
              className="size-3.5 accent-indigo-500"
            />
            XyCut vs ONNX
          </label>
        </div>

        <div className="inline-flex items-center gap-1 rounded border border-ws-line bg-ws-rail px-1.5 py-0.5 font-mono text-[11px] text-foreground tabular-nums">
          <button
            type="button"
            aria-label="Zoom out"
            onClick={() => setZoomPct((z) => Math.max(60, z - 15))}
            className="p-1 text-ws-muted hover:text-foreground"
          >
            <ZoomOut className="size-3.5" />
          </button>
          <span className="min-w-[3rem] text-center">{zoomPct}%</span>
          <button
            type="button"
            aria-label="Zoom in"
            onClick={() => setZoomPct((z) => Math.min(180, z + 15))}
            className="p-1 text-ws-muted hover:text-foreground"
          >
            <ZoomIn className="size-3.5" />
          </button>
          <button
            type="button"
            onClick={() => setZoomPct(100)}
            className="border-l border-ws-line pl-2 text-tone-indigo hover:opacity-80"
          >
            Fit
          </button>
        </div>
      </div>

      <div className="relative min-h-[20rem] flex-1 overflow-auto rounded-md border border-ws-line bg-ws-rail p-3">
        {loadingPreview && (
          <div className="mb-2 flex items-center gap-1.5 text-xs text-ws-muted">
            <Loader2 className="size-3.5 animate-spin" /> Loading {scaleLabel} page raster…
          </div>
        )}
        {previewError && (
          <p role="alert" className="mb-2 rounded border border-amber-500/40 bg-amber-500/10 px-2.5 py-1.5 text-xs text-tone-amber">
            {previewError}
          </p>
        )}

        <div
          className="relative mx-auto overflow-hidden rounded border border-ws-line bg-background"
          style={{ width: `${zoomPct}%`, aspectRatio }}
        >
          {hasPreview ? (
            <canvas
              ref={canvasRef}
              aria-label={`Page ${pageNumber} ${scaleLabel} Poppler raster`}
              className="block h-full w-full"
            />
          ) : (
            <div className="flex h-full min-h-[18rem] flex-col items-center justify-center gap-2 p-6 text-center text-xs text-ws-muted">
              <p className="font-medium text-foreground">No {scaleLabel} Poppler preview stored for this document</p>
              <p className="max-w-sm">
                This file used {diagnostics.extractionMethod} or was indexed before diagnostic rasters were saved. Use Reprocess to capture live ONNX detection overlays.
              </p>
            </div>
          )}

          {sortedBoxes.map((box) => {
            const selected = selectedKey === box.key;
            const isFailed = box.outcome === "Failed";
            const style = isFailed
              ? { border: "border-rose-500", badge: "bg-rose-600 text-white", fill: "bg-rose-500/20" }
              : box.isNoise || box.isDuplicate
                ? { border: "border-dashed border-ws-muted", badge: "bg-ws-hover text-ws-muted", fill: "bg-ws-hover/30" }
                : (REGION_STYLES[box.regionType] ?? DEFAULT_STYLE);

            return (
              <button
                key={box.key}
                type="button"
                aria-pressed={selected}
                aria-label={`${box.isNoise ? "Discarded" : "Region"} ${box.labelIndex} ${box.regionType} confidence ${box.confidence.toFixed(2)}`}
                onClick={() => onSelectBox(box)}
                style={{
                  left: `${box.leftPct}%`,
                  top: `${box.topPct}%`,
                  width: `${Math.max(box.widthPct, 1.2)}%`,
                  height: `${Math.max(box.heightPct, 1.2)}%`,
                }}
                className={`absolute flex items-start justify-start border-2 text-left transition-colors ${style.border} ${
                  selected ? "ring-2 ring-indigo-400 ring-offset-1 ring-offset-background " + style.fill : `${style.fill} hover:bg-indigo-500/20`
                }`}
                title={`${box.labelIndex}. ${box.regionType} (${box.confidence.toFixed(2)})`}
              >
                {(showOrderNumbers || showBatchGrouping || selected) && (
                  <span
                    className={`pointer-events-none inline-flex max-w-full items-center gap-1 truncate rounded-br px-1 py-0.5 font-mono text-[10px] leading-none tabular-nums ${style.badge}`}
                  >
                    {showOrderNumbers && <span>{String(box.labelIndex).padStart(2, "0")}</span>}
                    <span>{box.regionType}</span>
                    {showBatchGrouping && box.batchIndex !== null && <span>· B{box.batchIndex + 1}</span>}
                  </span>
                )}
              </button>
            );
          })}
        </div>
      </div>
    </section>
  );
}
