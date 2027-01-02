"use client";

import { useCallback, useMemo, useState } from "react";
import { AlertCircle, Loader2, ScanSearch } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import { ConfirmDialog } from "../../ui/ConfirmDialog";
import { PipelineStagePills } from "../PipelineStagePills";
import { InspectorFilterToolbar } from "./InspectorFilterToolbar";
import { OcrAnalyticsStrip } from "./OcrAnalyticsStrip";
import { PageDetectionCanvas } from "./PageDetectionCanvas";
import { RegionDiagnosticsDrawer } from "./RegionDiagnosticsDrawer";
import {
  adminApproveDocument,
  adminPurgeDocument,
  adminRejectDocument,
  adminReOcrPage,
  adminReprocessDocument,
  adminSaveChunk,
  buildOverlayBoxes,
  buildPipelineStages,
} from "./adminApi";
import type {
  AdminInspectorChunk,
  AdminInspectorPageResponse,
  IngestionStageName,
  OcrInspectedRegion,
  OverlayBox,
} from "./types";
import { useInspectorPolling } from "./useInspectorPolling";

interface OcrInspectorPanelProps {
  initialDocumentId?: string;
  initialPage?: number;
}

export function OcrInspectorPanel({ initialDocumentId, initialPage }: OcrInspectorPanelProps) {
  const { isDemoBypass, isAdminSession } = useAdminAuth();
  const [tenantFilter, setTenantFilter] = useState("");
  const [notebookFilter, setNotebookFilter] = useState("");
  const [statusFilter, setStatusFilter] = useState("");
  const [needsReviewOnly, setNeedsReviewOnly] = useState(false);

  const [selectedBox, setSelectedBox] = useState<OverlayBox | null>(null);
  const [showOrderNumbers, setShowOrderNumbers] = useState(true);
  const [showAbandon, setShowAbandon] = useState(true);
  const [showBatchGrouping, setShowBatchGrouping] = useState(false);
  const [orderMode, setOrderMode] = useState<"xycut" | "onnx">("xycut");

  const [draftMarkdown, setDraftMarkdown] = useState("");
  const [errorCategory, setErrorCategory] = useState("");
  const [reprocessStage, setReprocessStage] = useState<IngestionStageName>("auto");
  const [workingAction, setWorkingAction] = useState<string | null>(null);
  const [actionFeedback, setActionFeedback] = useState<string | null>(null);
  const [analyticsTick, setAnalyticsTick] = useState(0);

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

  const {
    tenantIds,
    notebooks,
    documents,
    selectedDoc,
    selectedDocId,
    setSelectedDocId,
    pageNumber,
    setPageNumber,
    pageData,
    setPageData,
    loadingList,
    setLoadingList,
    loadingPage,
    setLoadingPage,
    error,
    setError,
    refreshInspector,
  } = useInspectorPolling({
    tenantFilter,
    notebookFilter,
    statusFilter,
    needsReviewOnly,
    initialDocumentId,
    initialPage,
    onPageSynced: syncSelectionForPage,
  });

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
      const result = await adminReOcrPage(selectedDocId, pageNumber);
      setActionFeedback(`Re-OCR Page ${pageNumber} completed (${Math.round(result.confidence * 100)}% confidence).`);
      refreshInspector(true);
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
      const res = await adminReprocessDocument(selectedDocId, reprocessStage);
      setSelectedDocId(res.id);
      setPageNumber(1);
      setActionFeedback(`Queued v${res.version} (${reprocessStage} · ${res.status}). Refreshing pipeline trace…`);
      refreshInspector(true);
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
      const updated = await adminSaveChunk(matchedChunk.id, draftMarkdown.trim(), {
        rowVersion: matchedChunk.rowVersion,
        errorCategory: errorCategory || undefined,
      });
      setPageData((prev) =>
        prev
          ? { ...prev, chunks: prev.chunks.map((c) => (c.id === updated.id ? updated : c)) }
          : prev,
      );
      setErrorCategory("");
      setActionFeedback(`Saved & re-embedded Chunk #${updated.chunkIndex + 1}.`);
      setAnalyticsTick((n) => n + 1);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to save chunk.");
    } finally {
      setWorkingAction(null);
    }
  }

  async function handleApproveDocument() {
    if (!selectedDocId || workingAction !== null) return;
    setWorkingAction("approve");
    setError(null);
    setActionFeedback(null);
    try {
      await adminApproveDocument(selectedDocId, "Approved in OCR Inspector");
      setActionFeedback("Document approved as Verified and searchable.");
      setAnalyticsTick((n) => n + 1);
      refreshInspector(true);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Approve request failed.");
    } finally {
      setWorkingAction(null);
    }
  }

  async function handleRejectDocument() {
    if (!selectedDocId || workingAction !== null) return;
    setWorkingAction("reject");
    setError(null);
    setActionFeedback(null);
    try {
      await adminRejectDocument(selectedDocId, "Rejected in OCR Inspector");
      setActionFeedback("Document marked Rejected and excluded from retrieval.");
      setAnalyticsTick((n) => n + 1);
      refreshInspector(true);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Reject request failed.");
    } finally {
      setWorkingAction(null);
    }
  }

  const [confirmPurgeOpen, setConfirmPurgeOpen] = useState(false);

  async function handlePurgeDocument() {
    if (!selectedDocId || workingAction !== null) return;
    setWorkingAction("purge");
    setError(null);
    setActionFeedback(null);
    try {
      await adminPurgeDocument(selectedDocId);
      setPageData(null);
      setSelectedDocId("");
      setActionFeedback("Permanently purged document and retained OCR logs.");
      setAnalyticsTick((n) => n + 1);
      refreshInspector(false);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Purge request failed.");
    } finally {
      setWorkingAction(null);
    }
  }

  const availablePages = pageData?.availablePages ?? [1];
  const failedBanner =
    pageData?.pageDiagnostics.pageOutcome === "Failed"
      ? pageData.pageDiagnostics.errorMessage ?? selectedDoc?.errorMessage
      : selectedDoc?.documentStatus === "Failed"
        ? selectedDoc.errorMessage
        : null;

  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col">
      <InspectorFilterToolbar
        tenantIds={tenantIds}
        notebooks={notebooks}
        documents={documents}
        selectedDoc={selectedDoc}
        isWorkspaceDeleted={selectedDoc?.isWorkspaceDeleted ?? pageData?.document.isWorkspaceDeleted}
        tenantFilter={tenantFilter}
        notebookFilter={notebookFilter}
        statusFilter={statusFilter}
        needsReviewOnly={needsReviewOnly}
        selectedDocId={selectedDocId}
        availablePages={availablePages}
        pageNumber={pageNumber}
        reprocessStage={reprocessStage}
        workingAction={workingAction}
        isDemoBypass={isDemoBypass}
        isAdminSession={isAdminSession}
        onTenantFilterChange={(value) => {
          setTenantFilter(value);
          setNotebookFilter("");
          setLoadingList(true);
        }}
        onNotebookFilterChange={(value) => {
          setNotebookFilter(value);
          setLoadingList(true);
        }}
        onStatusFilterChange={(value) => {
          setStatusFilter(value);
          setLoadingList(true);
        }}
        onNeedsReviewOnlyChange={(value) => {
          setNeedsReviewOnly(value);
          setLoadingList(true);
        }}
        onSelectDoc={(docId) => {
          setSelectedDocId(docId);
          setPageNumber(1);
          setLoadingPage(true);
          setActionFeedback(null);
        }}
        onPageChange={setPageNumber}
        onReprocessStageChange={setReprocessStage}
        onReprocess={() => void handleReprocess()}
        onReOcrPage={() => void handleReOcrPage()}
        onApproveDoc={() => void handleApproveDocument()}
        onRejectDoc={() => void handleRejectDocument()}
        onPurge={() => setConfirmPurgeOpen(true)}
      />

      <OcrAnalyticsStrip
        tenantFilter={tenantFilter}
        refreshTick={analyticsTick}
        onError={(msg) => setError(msg)}
      />

      {error && (
        <div role="alert" className="border-b border-rose-500/40 bg-rose-500/10 px-4 py-2 text-xs text-tone-rose sm:px-6">
          {error}
        </div>
      )}

      <div className="flex min-h-0 flex-1 flex-col gap-4 p-4 sm:p-5">
        {failedBanner && (
          <div role="alert" className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-rose-500/50 bg-rose-500/10 px-4 py-2.5 text-xs text-tone-rose">
            <div className="flex min-w-0 items-center gap-2">
              <AlertCircle className="size-4 shrink-0 text-rose-500" />
              <span className="break-words">{failedBanner}</span>
            </div>
            <button type="button" disabled={workingAction !== null} onClick={() => void handleReprocess()} className="dm-button shrink-0">
              Retry Job
            </button>
          </div>
        )}

        {(loadingList || loadingPage) && !pageData && (
          <div className="flex flex-1 items-center justify-center gap-2 py-12 text-xs text-ws-muted">
            <Loader2 className="size-4 animate-spin" /> Loading OCR pipeline trace…
          </div>
        )}

        {pageData ? (
          <>
            <section aria-label="Full-Trace OCR Pipeline Telemetry" className="dm-card flex flex-col gap-3 p-3 sm:p-4">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div className="flex flex-wrap items-center gap-2">
                  <h2 className="text-xs font-semibold text-foreground sm:text-sm">
                    6-Stage Pipeline Trace (Page {pageData.pageNumber})
                  </h2>
                  <PipelineStagePills stages={selectedDoc?.stages ?? pageData.document.stages} showTitles />
                </div>
                <span className="font-mono text-[11px] text-ws-muted tabular-nums">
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
                      ? "border-rose-500/60 bg-rose-500/10 text-tone-rose"
                      : stage.status === "warning"
                        ? "border-amber-500/50 bg-ws-rail text-tone-amber"
                        : "border-ws-line bg-ws-rail text-foreground";
                  const titleColor =
                    stage.status === "error"
                      ? "text-tone-rose"
                      : stage.status === "warning"
                        ? "text-tone-amber"
                        : stage.status === "pass"
                          ? "text-tone-emerald"
                          : "text-ws-muted";
                  return (
                    <div key={stage.id} className={`flex flex-col gap-1 rounded border p-2.5 ${border}`}>
                      <span className={`text-[11px] font-medium ${titleColor}`}>{stage.title}</span>
                      <span className="truncate font-mono text-xs text-foreground">{stage.primary}</span>
                      <span className="truncate font-mono text-[11px] text-ws-muted">{stage.secondary}</span>
                    </div>
                  );
                })}
              </div>

              {pageData.pageDiagnostics.extractedCodes && pageData.pageDiagnostics.extractedCodes.length > 0 && (
                <div className="flex flex-wrap items-center gap-1.5 border-t border-ws-line pt-2 text-[11px]">
                  <span className="font-medium text-ws-muted">Detected Codes (CPU):</span>
                  {pageData.pageDiagnostics.extractedCodes.map((code) => (
                    <span
                      key={`${code.format}:${code.value}`}
                      className="rounded border border-emerald-500/30 bg-emerald-500/10 px-2 py-0.5 font-mono text-tone-emerald"
                    >
                      {code.format}: {code.value}
                    </span>
                  ))}
                </div>
              )}
            </section>

            <div className="grid min-h-0 flex-1 grid-cols-1 gap-4 lg:grid-cols-[minmax(22rem,44%)_minmax(0,1fr)]">
              <PageDetectionCanvas
                documentId={pageData.document.documentId}
                pageNumber={pageData.pageNumber}
                hasPreview={pageData.hasPreview}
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
                errorCategory={errorCategory}
                onErrorCategoryChange={setErrorCategory}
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
            <section className="flex flex-1 flex-col items-center justify-center gap-3 rounded-lg border border-dashed border-ws-line p-8 text-center">
              <ScanSearch className="size-8 text-ws-muted" />
              <h2 className="text-sm font-semibold text-foreground">No OCR Pipeline Trace Selected</h2>
              <p className="max-w-md text-xs text-ws-muted">
                Upload a PDF in Notebooks &amp; OCR or select an ingested document above to inspect Poppler rasterization, ONNX DocLayout-YOLO regions, XyCut order, and Vision OCR batches.
              </p>
            </section>
          )
        )}
      </div>

      <ConfirmDialog
        open={confirmPurgeOpen}
        title="Purge document permanently?"
        description={`Permanently purge "${selectedDoc?.fileName ?? "this document"}"? Its chunks and vector embeddings will be removed while OCR diagnostic logs are retained.`}
        confirmLabel="Purge permanently"
        busy={workingAction === "purge"}
        onCancel={() => setConfirmPurgeOpen(false)}
        onConfirm={() => {
          setConfirmPurgeOpen(false);
          void handlePurgeDocument();
        }}
      />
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
      return cb?.length === 4 && Math.abs(cb[0] - bbox[0]) < 0.5 && Math.abs(cb[1] - bbox[1]) < 0.5;
    });
    if (byBox) return byBox;
  }

  const sameTypeRegions = regions.filter(
    (r) => r.regionType === region.regionType && r.outcome !== "Empty" && r.outcome !== "Failed" && r.outcome !== "Blocked",
  );
  const typeIndex = sameTypeRegions.findIndex((r) => r.orderIndex === region.orderIndex);
  const byType = chunks.filter((c) => c.sourceMeta?.regionType === region.regionType);
  if (typeIndex >= 0 && byType[typeIndex]) return byType[typeIndex];

  if (region.regionType === "full_page") {
    return chunks[0] ?? null;
  }

  return isSynthesized ? chunks[region.orderIndex] ?? null : null;
}
