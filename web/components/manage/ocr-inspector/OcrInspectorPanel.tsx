"use client";

import { useCallback, useEffect, useMemo, useState } from "react";
import { AlertCircle, ChevronLeft, ChevronRight, History, KeyRound, Loader2, RefreshCw, RotateCcw, ScanSearch, Trash2 } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import {
  adminPurgeDocument,
  adminReOcrPage,
  adminReprocessDocument,
  adminSaveChunk,
  buildOverlayBoxes,
  buildPipelineStages,
  fetchInspectorDocuments,
  fetchInspectorPage,
} from "./adminApi";
import { PageDetectionCanvas } from "./PageDetectionCanvas";
import { RegionDiagnosticsDrawer } from "./RegionDiagnosticsDrawer";
import { PipelineStagePills, REPROCESS_STAGE_OPTIONS } from "../PipelineStagePills";
import type {
  AdminInspectedDocumentSummary,
  AdminInspectorChunk,
  AdminInspectorNotebookOption,
  AdminInspectorPageResponse,
  IngestionStageName,
  OcrInspectedRegion,
  OverlayBox,
} from "./types";

interface OcrInspectorPanelProps {
  initialDocumentId?: string;
  initialPage?: number;
}

export function OcrInspectorPanel({ initialDocumentId, initialPage }: OcrInspectorPanelProps) {
  const { isDemoBypass, isAdminSession, adminKey, setAdminKey } = useAdminAuth();
  const [tenantFilter, setTenantFilter] = useState("");
  const [notebookFilter, setNotebookFilter] = useState("");
  const [statusFilter, setStatusFilter] = useState("");

  const [tenantIds, setTenantIds] = useState<string[]>([]);
  const [notebooks, setNotebooks] = useState<AdminInspectorNotebookOption[]>([]);
  const [documents, setDocuments] = useState<AdminInspectedDocumentSummary[]>([]);

  const [selectedDocId, setSelectedDocId] = useState(initialDocumentId ?? "");
  const [pageNumber, setPageNumber] = useState(initialPage && initialPage >= 1 ? initialPage : 1);
  const [pageData, setPageData] = useState<AdminInspectorPageResponse | null>(null);
  const [selectedBox, setSelectedBox] = useState<OverlayBox | null>(null);

  const [showOrderNumbers, setShowOrderNumbers] = useState(true);
  const [showAbandon, setShowAbandon] = useState(true);
  const [showBatchGrouping, setShowBatchGrouping] = useState(false);
  const [orderMode, setOrderMode] = useState<"xycut" | "onnx">("xycut");

  const [draftMarkdown, setDraftMarkdown] = useState("");
  const [reprocessStage, setReprocessStage] = useState<IngestionStageName>("auto");
  const [loadingList, setLoadingList] = useState(false);
  const [loadingPage, setLoadingPage] = useState(false);
  const [workingAction, setWorkingAction] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [actionFeedback, setActionFeedback] = useState<string | null>(null);
  const [reloadTick, setReloadTick] = useState(0);

  const syncSelectionForPage = useCallback((data: AdminInspectorPageResponse, box?: OverlayBox | null) => {
    const boxes = buildOverlayBoxes(data.pageDiagnostics, { showAbandon: true, orderMode: "xycut" });
    const target = box ?? boxes.find((b) => b.outcome === "Failed") ?? boxes[0] ?? null;
    setSelectedBox(target);

    if (target?.orderIndex != null) {
      const reg = data.pageDiagnostics.regions.find((r) => r.orderIndex === target.orderIndex);
      const chunk = findChunkForRegion(data.pageDiagnostics.regions, data.chunks, reg, data.isSynthesized);
      setDraftMarkdown(chunk?.content ?? reg?.markdownText ?? "");
    } else {
      setDraftMarkdown("");
    }
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void fetchInspectorDocuments(
      adminKey,
      {
        tenantId: tenantFilter || undefined,
        notebookId: notebookFilter || undefined,
        status: statusFilter || undefined,
      },
      controller.signal,
    )
      .then((res) => {
        if (controller.signal.aborted) return;
        setTenantIds(res.tenantIds);
        setNotebooks(res.notebooks);
        setDocuments(res.documents);
        setLoadingList(false);
        setError(null);
        setSelectedDocId((prev) => {
          if (prev && res.documents.some((d) => d.documentId === prev)) return prev;
          return res.documents[0]?.documentId ?? "";
        });
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setLoadingList(false);
          setError(err instanceof Error ? err.message : "Failed to load OCR inspector documents.");
        }
      });

    return () => controller.abort();
  }, [adminKey, tenantFilter, notebookFilter, statusFilter, reloadTick]);

  useEffect(() => {
    if (!selectedDocId) {
      return;
    }
    const controller = new AbortController();
    void fetchInspectorPage(adminKey, selectedDocId, pageNumber, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setPageData(data);
        setLoadingPage(false);
        setError(null);
        syncSelectionForPage(data);
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setLoadingPage(false);
          setError(err instanceof Error ? err.message : "Failed to load page diagnostics.");
        }
      });

    return () => controller.abort();
  }, [adminKey, pageNumber, selectedDocId, reloadTick, syncSelectionForPage]);

  const selectedDoc = useMemo(
    () => pageData?.document ?? documents.find((d) => d.documentId === selectedDocId) ?? null,
    [documents, pageData, selectedDocId],
  );

  const hasActiveInspectorJob =
    selectedDoc?.jobStatus === "Queued" ||
    selectedDoc?.jobStatus === "Processing" ||
    documents.some((d) => d.jobStatus === "Queued" || d.jobStatus === "Processing");

  useEffect(() => {
    if (!hasActiveInspectorJob) return;
    const timer = window.setInterval(() => setReloadTick((t) => t + 1), 3000);
    return () => window.clearInterval(timer);
  }, [hasActiveInspectorJob]);

  const matchedChunk = useMemo(() => {
    if (!pageData || selectedBox?.orderIndex == null) return null;
    const reg = pageData.pageDiagnostics.regions.find((r) => r.orderIndex === selectedBox.orderIndex);
    return findChunkForRegion(pageData.pageDiagnostics.regions, pageData.chunks, reg, pageData.isSynthesized);
  }, [pageData, selectedBox]);

  const stages = useMemo(() => {
    if (!pageData) return [];
    return buildPipelineStages(pageData.pageDiagnostics, pageData.chunks, pageData.isSynthesized);
  }, [pageData]);

  function handleSelectBox(box: OverlayBox) {
    setSelectedBox(box);
    setActionFeedback(null);
    if (!pageData || box.orderIndex == null) {
      setDraftMarkdown("");
      return;
    }
    const reg = pageData.pageDiagnostics.regions.find((r) => r.orderIndex === box.orderIndex);
    const chunk = findChunkForRegion(pageData.pageDiagnostics.regions, pageData.chunks, reg, pageData.isSynthesized);
    setDraftMarkdown(chunk?.content ?? reg?.markdownText ?? "");
  }

  async function handleReOcrPage() {
    if (!selectedDocId) return;
    setWorkingAction("reocr");
    setError(null);
    setActionFeedback(null);
    try {
      const result = await adminReOcrPage(adminKey, selectedDocId, pageNumber);
      setActionFeedback(`Re-OCR Page ${pageNumber} completed (${Math.round(result.confidence * 100)}% confidence).`);
      setReloadTick((t) => t + 1);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Re-OCR failed.");
    } finally {
      setWorkingAction(null);
    }
  }

  async function handleReprocess() {
    if (!selectedDocId) return;
    setWorkingAction("reprocess");
    setError(null);
    setActionFeedback(null);
    try {
      const res = await adminReprocessDocument(adminKey, selectedDocId, reprocessStage);
      setSelectedDocId(res.id);
      setPageNumber(1);
      setActionFeedback(`Queued v${res.version} (${reprocessStage} · ${res.status}). Refreshing pipeline trace…`);
      setReloadTick((t) => t + 1);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Reprocess request failed.");
    } finally {
      setWorkingAction(null);
    }
  }

  async function handleSaveChunk() {
    if (!matchedChunk || !draftMarkdown.trim()) return;
    setWorkingAction("save");
    setError(null);
    setActionFeedback(null);
    try {
      const updated = await adminSaveChunk(adminKey, matchedChunk.id, draftMarkdown.trim());
      setPageData((prev) =>
        prev
          ? { ...prev, chunks: prev.chunks.map((c) => (c.id === updated.id ? updated : c)) }
          : prev,
      );
      setActionFeedback(`Saved & re-embedded Chunk #${updated.chunkIndex + 1}.`);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to save chunk.");
    } finally {
      setWorkingAction(null);
    }
  }

  async function handlePurgeDocument() {
    if (!selectedDocId || workingAction !== null) return;
    setWorkingAction("purge");
    setError(null);
    setActionFeedback(null);
    try {
      await adminPurgeDocument(adminKey, selectedDocId);
      setPageData(null);
      setSelectedDocId("");
      setActionFeedback("Permanently purged document and retained OCR logs.");
      setReloadTick((t) => t + 1);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Purge request failed.");
    } finally {
      setWorkingAction(null);
    }
  }

  const availablePages = pageData?.availablePages ?? [1];
  const currentIdx = availablePages.indexOf(pageNumber);
  const failedBanner =
    pageData?.pageDiagnostics.pageOutcome === "Failed"
      ? pageData.pageDiagnostics.errorMessage ?? selectedDoc?.errorMessage
      : selectedDoc?.documentStatus === "Failed"
        ? selectedDoc.errorMessage
        : null;

  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col">
      <section
        aria-label="Pipeline context filters"
        className="flex min-w-0 flex-wrap items-center justify-between gap-2 border-b border-zinc-800 bg-panel px-4 py-2.5 sm:px-6"
      >
        <div className="flex w-full min-w-0 max-w-full flex-wrap items-center gap-2 xl:w-auto">
          <select
            aria-label="Filter by tenant"
            value={tenantFilter}
            onChange={(e) => {
              setTenantFilter(e.target.value);
              setNotebookFilter("");
              setLoadingList(true);
            }}
            className="dm-field h-8 max-w-full !py-0 text-xs"
          >
            <option value="">All Tenants ({tenantIds.length})</option>
            {tenantIds.map((t) => (
              <option key={t} value={t}>
                Tenant {t.slice(0, 8)}
              </option>
            ))}
          </select>

          <select
            aria-label="Filter by notebook"
            value={notebookFilter}
            onChange={(e) => {
              setNotebookFilter(e.target.value);
              setLoadingList(true);
            }}
            className="dm-field h-8 max-w-full !py-0 text-xs"
          >
            <option value="">All Notebooks ({notebooks.length})</option>
            {notebooks.map((nb) => (
              <option key={nb.id} value={nb.id}>
                {nb.title}
              </option>
            ))}
          </select>

          <select
            aria-label="Filter by status"
            value={statusFilter}
            onChange={(e) => {
              setStatusFilter(e.target.value);
              setLoadingList(true);
            }}
            className="dm-field h-8 max-w-full !py-0 text-xs"
          >
            <option value="">All Statuses</option>
            <option value="Ready">Ready</option>
            <option value="Failed">Failed</option>
            <option value="Processing">Processing</option>
          </select>

          <div className="flex min-w-0 max-w-full items-center gap-1.5">
            <select
              aria-label="Select document"
              value={selectedDocId}
              onChange={(e) => {
                setSelectedDocId(e.target.value);
                setPageNumber(1);
                setLoadingPage(true);
                setActionFeedback(null);
              }}
              className="dm-field h-8 min-w-0 max-w-full flex-1 !py-0 font-mono text-xs sm:max-w-[16rem]"
            >
              {documents.length === 0 && <option value="">No documents</option>}
              {documents.map((d) => (
                <option key={d.documentId} value={d.documentId}>
                  {d.fileName} (v{d.version} · {d.jobStatus ?? d.documentStatus}{d.isWorkspaceDeleted ? " · Workspace Deleted" : ""})
                </option>
              ))}
            </select>
            {selectedDoc && (
              <span
                className={`shrink-0 rounded px-2 py-0.5 text-[11px] font-medium ${
                  (selectedDoc.jobStatus ?? selectedDoc.documentStatus) === "Failed"
                    ? "bg-rose-500/15 text-rose-300"
                    : "bg-emerald-500/15 text-emerald-300"
                }`}
              >
                {selectedDoc.jobStatus ?? selectedDoc.documentStatus}
              </span>
            )}
            {(selectedDoc?.isWorkspaceDeleted ?? pageData?.document.isWorkspaceDeleted) && (
              <span className="inline-flex shrink-0 items-center gap-1 rounded border border-amber-500/40 bg-amber-500/15 px-2 py-0.5 text-[11px] font-medium text-amber-300">
                <History className="size-3" /> Workspace Deleted · Logs retained
              </span>
            )}
          </div>

          {isDemoBypass || isAdminSession ? (
            <span className="inline-flex h-8 items-center gap-1.5 rounded-md border border-emerald-500/30 bg-emerald-500/10 px-2.5 text-[11px] text-emerald-300">
              <span className="size-1.5 rounded-full bg-emerald-400" />
              {isAdminSession ? "Admin session active" : "DemoBypass active"}
            </span>
          ) : (
            <label className="inline-flex h-8 max-w-full items-center gap-1.5 rounded-md border border-zinc-700 bg-zinc-950 px-2.5 text-xs text-zinc-400">
              <KeyRound className="size-3.5 shrink-0 text-amber-400" />
              <span className="sr-only">Admin Key</span>
              <input
                type="password"
                aria-label="Admin Key"
                value={adminKey}
                onChange={(e) => setAdminKey(e.target.value)}
                placeholder="Admin Key"
                className="w-24 min-w-0 bg-transparent font-mono text-xs text-zinc-100 focus:outline-none"
              />
            </label>
          )}
        </div>

        <div className="flex w-full min-w-0 max-w-full flex-wrap items-center gap-2 xl:w-auto">
          <div className="inline-flex h-8 items-center gap-1 rounded-md border border-zinc-700 bg-zinc-950 px-1.5 font-mono text-xs text-zinc-200 tabular-nums">
            <button
              type="button"
              aria-label="Previous page"
              disabled={currentIdx <= 0}
              onClick={() => setPageNumber(availablePages[Math.max(0, currentIdx - 1)])}
              className="p-1 text-zinc-400 hover:text-zinc-100 disabled:opacity-40"
            >
              <ChevronLeft className="size-3.5" />
            </button>
            <span>
              Page {pageNumber} of {availablePages[availablePages.length - 1] ?? 1}
            </span>
            <button
              type="button"
              aria-label="Next page"
              disabled={currentIdx < 0 || currentIdx >= availablePages.length - 1}
              onClick={() => setPageNumber(availablePages[Math.min(availablePages.length - 1, currentIdx + 1)])}
              className="p-1 text-zinc-400 hover:text-zinc-100 disabled:opacity-40"
            >
              <ChevronRight className="size-3.5" />
            </button>
          </div>

          <div className="flex flex-wrap items-center gap-1.5">
            <select
              aria-label="Reprocess from stage"
              value={reprocessStage}
              onChange={(e) => setReprocessStage(e.target.value as IngestionStageName)}
              disabled={Boolean(selectedDoc?.isWorkspaceDeleted)}
              className="dm-field h-8 !py-0 text-xs disabled:opacity-45"
            >
              {REPROCESS_STAGE_OPTIONS.map((opt) => (
                <option key={opt.value} value={opt.value}>
                  {opt.label}
                </option>
              ))}
            </select>
            <button
              type="button"
              disabled={!selectedDocId || workingAction !== null || Boolean(selectedDoc?.isWorkspaceDeleted)}
              onClick={() => void handleReprocess()}
              className="dm-button disabled:opacity-45"
              title={selectedDoc?.isWorkspaceDeleted ? "Document was removed from workspace (logs retained read-only)" : "Queue a fresh ingestion job from the selected stage"}
            >
              <RotateCcw className={`size-3.5 ${workingAction === "reprocess" ? "animate-spin" : ""}`} />
              {selectedDoc?.jobStatus === "Failed" ? "Resume" : "Reprocess"}
            </button>
          </div>

          <button
            type="button"
            disabled={!selectedDocId || workingAction !== null}
            onClick={() => void handleReOcrPage()}
            className="dm-button dm-primary"
          >
            <RefreshCw className={`size-3.5 ${workingAction === "reocr" ? "animate-spin" : ""}`} />
            Re-OCR Page
          </button>

          <button
            type="button"
            disabled={!selectedDocId || workingAction !== null}
            onClick={() => void handlePurgeDocument()}
            title="Permanently purge document, chunks, and OCR diagnostics"
            aria-label="Purge document logs permanently"
            className="dm-button hover:border-rose-500/40 hover:bg-rose-500/10 hover:text-rose-300"
          >
            <Trash2 className="size-3.5" />
            Purge
          </button>
        </div>
      </section>

      {error && (
        <div role="alert" className="border-b border-rose-500/40 bg-rose-500/10 px-4 py-2 text-xs text-rose-200 sm:px-6">
          {error}
        </div>
      )}

      <div className="flex min-h-0 flex-1 flex-col gap-4 p-4 sm:p-5">
        {failedBanner && (
          <div role="alert" className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-rose-500/50 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-200">
            <div className="flex min-w-0 items-center gap-2">
              <AlertCircle className="size-4 shrink-0 text-rose-400" />
              <span className="break-words">{failedBanner}</span>
            </div>
            <button
              type="button"
              disabled={workingAction !== null}
              onClick={() => void handleReprocess()}
              className="dm-button shrink-0"
            >
              Retry Job
            </button>
          </div>
        )}

        {(loadingList || loadingPage) && !pageData && (
          <div className="flex flex-1 items-center justify-center gap-2 py-12 text-xs text-zinc-400">
            <Loader2 className="size-4 animate-spin" /> Loading OCR pipeline trace…
          </div>
        )}

        {pageData ? (
          <>
            <section aria-label="Full-Trace OCR Pipeline Telemetry" className="dm-card flex flex-col gap-3 p-3 sm:p-4">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="flex flex-wrap items-center gap-2">
                  <h2 className="text-xs font-semibold text-zinc-100 sm:text-sm">
                    6-Stage Pipeline Trace (Page {pageData.pageNumber})
                  </h2>
                  <PipelineStagePills stages={selectedDoc?.stages ?? pageData.document.stages} showTitles />
                </div>
                <span className="font-mono text-[11px] text-zinc-400 tabular-nums">
                  {pageData.pageDiagnostics.totalDetected} detected → {pageData.pageDiagnostics.keptRegionCount} active ·{" "}
                  {pageData.pageDiagnostics.timings.popplerMs +
                    pageData.pageDiagnostics.timings.onnxMs +
                    pageData.pageDiagnostics.timings.xyCutMs +
                    pageData.pageDiagnostics.timings.cropMs +
                    pageData.pageDiagnostics.timings.visionOcrMs}{" "}
                  ms total
                </span>
              </div>

              <div className="grid grid-cols-2 gap-2 md:grid-cols-3 lg:grid-cols-6 tabular-nums">
                {stages.map((stage) => {
                  const border =
                    stage.status === "error"
                      ? "border-rose-500/60 bg-rose-500/10 text-rose-200"
                      : stage.status === "warning"
                        ? "border-amber-500/50 bg-panel-low text-amber-200"
                        : "border-zinc-800 bg-panel-low text-zinc-200";
                  const titleColor =
                    stage.status === "error"
                      ? "text-rose-300"
                      : stage.status === "warning"
                        ? "text-amber-300"
                        : stage.status === "pass"
                          ? "text-emerald-300"
                          : "text-zinc-400";
                  return (
                    <div key={stage.id} className={`flex flex-col gap-1 rounded border p-2.5 ${border}`}>
                      <span className={`text-[11px] font-medium ${titleColor}`}>{stage.title}</span>
                      <span className="truncate font-mono text-xs text-zinc-100">{stage.primary}</span>
                      <span className="truncate font-mono text-[11px] text-zinc-400">{stage.secondary}</span>
                    </div>
                  );
                })}
              </div>
            </section>

            <div className="grid min-h-0 flex-1 grid-cols-1 gap-4 lg:grid-cols-[minmax(22rem,44%)_minmax(0,1fr)]">
              <PageDetectionCanvas
                documentId={pageData.document.documentId}
                pageNumber={pageData.pageNumber}
                hasPreview={pageData.hasPreview}
                adminKey={adminKey}
                diagnostics={pageData.pageDiagnostics}
                selectedKey={selectedBox?.key ?? null}
                onSelectBox={handleSelectBox}
                showOrderNumbers={showOrderNumbers}
                onToggleOrderNumbers={setShowOrderNumbers}
                showAbandon={showAbandon}
                onToggleAbandon={setShowAbandon}
                showBatchGrouping={showBatchGrouping}
                onToggleBatchGrouping={setShowBatchGrouping}
                orderMode={orderMode}
                onChangeOrderMode={setOrderMode}
              />

              <RegionDiagnosticsDrawer
                diagnostics={pageData.pageDiagnostics}
                chunks={pageData.chunks}
                selectedBox={selectedBox}
                onSelectFromRow={handleSelectBox}
                showAbandon={showAbandon}
                orderMode={orderMode}
                draftMarkdown={draftMarkdown}
                onDraftChange={setDraftMarkdown}
                matchedChunk={matchedChunk}
                onReOcrPage={() => void handleReOcrPage()}
                onSaveChunk={() => void handleSaveChunk()}
                workingAction={workingAction}
                actionFeedback={actionFeedback}
              />
            </div>
          </>
        ) : (
          !loadingList &&
          !loadingPage && (
            <section className="flex flex-1 flex-col items-center justify-center gap-3 rounded-lg border border-dashed border-zinc-800 p-8 text-center">
              <ScanSearch className="size-8 text-zinc-500" />
              <h2 className="text-sm font-semibold text-zinc-200">No OCR Pipeline Trace Selected</h2>
              <p className="max-w-md text-xs text-zinc-400">
                Upload a PDF in Notebooks &amp; OCR or select an ingested document above to inspect Poppler rasterization, ONNX DocLayout-YOLO regions, XyCut order, and Vision OCR batches.
              </p>
            </section>
          )
        )}
      </div>
    </div>
  );
}

function findChunkForRegion(
  regions: OcrInspectedRegion[],
  chunks: AdminInspectorChunk[],
  region: OcrInspectedRegion | undefined,
  isSynthesized: boolean,
): AdminInspectorChunk | null {
  if (!region) return null;
  if (region.outcome === "Failed" || region.outcome === "Blocked" || region.outcome === "Empty") {
    return null;
  }

  const bbox = region.bbox;
  if (bbox?.length === 4) {
    const byBox = chunks.find((c) => {
      const cb = c.sourceMeta?.bbox;
      return (
        cb?.length === 4 &&
        Math.abs(cb[0] - bbox[0]) < 0.5 &&
        Math.abs(cb[1] - bbox[1]) < 0.5
      );
    });
    if (byBox) return byBox;
  }

  const sameTypeRegions = regions.filter(
    (r) => r.regionType === region.regionType && r.outcome !== "Empty" && r.outcome !== "Failed" && r.outcome !== "Blocked",
  );
  const typeIndex = sameTypeRegions.findIndex((r) => r.orderIndex === region.orderIndex);
  const byType = chunks.filter((c) => c.sourceMeta?.regionType === region.regionType);
  if (typeIndex >= 0 && byType[typeIndex]) return byType[typeIndex];

  return isSynthesized ? chunks[region.orderIndex] ?? null : null;
}
