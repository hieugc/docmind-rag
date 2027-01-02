"use client";

import Link from "next/link";
import { Check, ChevronLeft, ChevronRight, History, RefreshCw, RotateCcw, Trash2, XCircle } from "lucide-react";
import { REPROCESS_STAGE_OPTIONS } from "../PipelineStagePills";
import type {
  AdminInspectedDocumentSummary,
  AdminInspectorNotebookOption,
  IngestionStageName,
} from "./types";

interface InspectorFilterToolbarProps {
  tenantIds: string[];
  notebooks: AdminInspectorNotebookOption[];
  documents: AdminInspectedDocumentSummary[];
  selectedDoc: AdminInspectedDocumentSummary | null;
  isWorkspaceDeleted?: boolean;
  tenantFilter: string;
  notebookFilter: string;
  statusFilter: string;
  needsReviewOnly: boolean;
  selectedDocId: string;
  availablePages: number[];
  pageNumber: number;
  reprocessStage: IngestionStageName;
  workingAction: string | null;
  isDemoBypass: boolean;
  isAdminSession: boolean;
  onTenantFilterChange: (value: string) => void;
  onNotebookFilterChange: (value: string) => void;
  onStatusFilterChange: (value: string) => void;
  onNeedsReviewOnlyChange: (value: boolean) => void;
  onSelectDoc: (docId: string) => void;
  onPageChange: (page: number) => void;
  onReprocessStageChange: (stage: IngestionStageName) => void;
  onReprocess: () => void;
  onReOcrPage: () => void;
  onApproveDoc: () => void;
  onRejectDoc: () => void;
  onPurge: () => void;
}

export function InspectorFilterToolbar({
  tenantIds,
  notebooks,
  documents,
  selectedDoc,
  isWorkspaceDeleted,
  tenantFilter,
  notebookFilter,
  statusFilter,
  needsReviewOnly,
  selectedDocId,
  availablePages,
  pageNumber,
  reprocessStage,
  workingAction,
  isDemoBypass,
  isAdminSession,
  onTenantFilterChange,
  onNotebookFilterChange,
  onStatusFilterChange,
  onNeedsReviewOnlyChange,
  onSelectDoc,
  onPageChange,
  onReprocessStageChange,
  onReprocess,
  onReOcrPage,
  onApproveDoc,
  onRejectDoc,
  onPurge,
}: InspectorFilterToolbarProps) {
  const currentIdx = availablePages.indexOf(pageNumber);

  return (
    <section
      aria-label="Pipeline context filters"
      className="flex min-w-0 flex-wrap items-center justify-between gap-2 border-b border-ws-line bg-ws-card px-4 py-2.5 sm:px-6"
    >
      <div className="flex w-full min-w-0 max-w-full flex-wrap items-center gap-2 xl:w-auto">
        <select
          aria-label="Filter by tenant"
          value={tenantFilter}
          onChange={(e) => onTenantFilterChange(e.target.value)}
          className="dm-field h-8 max-w-full !py-0 text-xs"
        >
          <option value="">All Tenants ({tenantIds.length})</option>
          {tenantIds.map((t) => (
            <option key={t} value={t}>Tenant {t.slice(0, 8)}</option>
          ))}
        </select>

        <select
          aria-label="Filter by notebook"
          value={notebookFilter}
          onChange={(e) => onNotebookFilterChange(e.target.value)}
          className="dm-field h-8 max-w-full !py-0 text-xs"
        >
          <option value="">All Notebooks ({notebooks.length})</option>
          {notebooks.map((nb) => (
            <option key={nb.id} value={nb.id}>{nb.title}</option>
          ))}
        </select>

        <select
          aria-label="Filter by status"
          value={statusFilter}
          onChange={(e) => onStatusFilterChange(e.target.value)}
          className="dm-field h-8 max-w-full !py-0 text-xs"
        >
          <option value="">All Statuses</option>
          <option value="Ready">Ready</option>
          <option value="Failed">Failed</option>
          <option value="Processing">Processing</option>
        </select>

        <label className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-md border border-ws-line bg-background px-2.5 text-xs text-foreground">
          <input
            type="checkbox"
            checked={needsReviewOnly}
            onChange={(e) => onNeedsReviewOnlyChange(e.target.checked)}
            className="size-3.5 accent-amber-500"
          />
          <span>Needs Review</span>
        </label>

        <div className="flex min-w-0 max-w-full items-center gap-1.5">
          <select
            aria-label="Select document"
            value={selectedDocId}
            onChange={(e) => onSelectDoc(e.target.value)}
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
                  ? "bg-rose-500/15 text-tone-rose"
                  : "bg-emerald-500/15 text-tone-emerald"
              }`}
            >
              {selectedDoc.jobStatus ?? selectedDoc.documentStatus}
            </span>
          )}
          {selectedDoc?.ocrQualityStatus && selectedDoc.ocrQualityStatus !== "NotApplicable" && (
            <span
              className={`shrink-0 rounded px-2 py-0.5 text-[11px] font-medium ${
                selectedDoc.ocrQualityStatus === "Rejected"
                  ? "bg-rose-500/15 text-tone-rose"
                  : selectedDoc.ocrQualityStatus === "NeedsReview"
                    ? "bg-amber-500/15 text-tone-amber"
                    : "bg-emerald-500/15 text-tone-emerald"
              }`}
            >
              {selectedDoc.ocrQualityStatus}
              {selectedDoc.ocrPipelineMode ? ` · ${selectedDoc.ocrPipelineMode}` : ""}
            </span>
          )}
          {isWorkspaceDeleted && (
            <span className="inline-flex shrink-0 items-center gap-1 rounded border border-amber-500/40 bg-amber-500/15 px-2 py-0.5 text-[11px] font-medium text-tone-amber">
              <History className="size-3" /> Workspace Deleted · Logs retained
            </span>
          )}
        </div>

        {isDemoBypass || isAdminSession ? (
          <span className="inline-flex h-8 items-center gap-1.5 rounded-md border border-emerald-500/35 bg-emerald-500/10 px-2.5 text-[11px] text-tone-emerald">
            <span className="size-1.5 rounded-full bg-emerald-500" />
            {isAdminSession ? "Admin session active" : "DemoBypass active"}
          </span>
        ) : (
          <Link href="/login?tab=admin&next=/manage?tab=ocr-inspector" className="dm-button h-8 text-xs">
            Admin Login
          </Link>
        )}
      </div>

      <div className="flex w-full min-w-0 max-w-full flex-wrap items-center gap-2 xl:w-auto">
        <div className="inline-flex h-8 items-center gap-1 rounded-md border border-ws-line bg-background px-1.5 font-mono text-xs text-foreground tabular-nums">
          <button
            type="button"
            aria-label="Previous page"
            disabled={currentIdx <= 0}
            onClick={() => onPageChange(availablePages[Math.max(0, currentIdx - 1)])}
            className="p-1 text-ws-muted hover:text-foreground disabled:opacity-40"
          >
            <ChevronLeft className="size-3.5" />
          </button>
          <span>Page {pageNumber} of {availablePages[availablePages.length - 1] ?? 1}</span>
          <button
            type="button"
            aria-label="Next page"
            disabled={currentIdx < 0 || currentIdx >= availablePages.length - 1}
            onClick={() => onPageChange(availablePages[Math.min(availablePages.length - 1, currentIdx + 1)])}
            className="p-1 text-ws-muted hover:text-foreground disabled:opacity-40"
          >
            <ChevronRight className="size-3.5" />
          </button>
        </div>

        <div className="flex flex-wrap items-center gap-1.5">
          <select
            aria-label="Reprocess from stage"
            value={reprocessStage}
            onChange={(e) => onReprocessStageChange(e.target.value as IngestionStageName)}
            disabled={Boolean(isWorkspaceDeleted)}
            className="dm-field h-8 !py-0 text-xs disabled:opacity-45"
          >
            {REPROCESS_STAGE_OPTIONS.map((opt) => (
              <option key={opt.value} value={opt.value}>{opt.label}</option>
            ))}
          </select>
          <button
            type="button"
            disabled={!selectedDocId || workingAction !== null || Boolean(isWorkspaceDeleted)}
            onClick={onReprocess}
            className="dm-button disabled:opacity-45"
            title={isWorkspaceDeleted ? "Document was removed from workspace (logs retained read-only)" : "Queue a fresh ingestion job from the selected stage"}
          >
            <RotateCcw className={`size-3.5 ${workingAction === "reprocess" ? "animate-spin" : ""}`} />
            {selectedDoc?.jobStatus === "Failed" ? "Resume" : "Reprocess"}
          </button>
        </div>

        <button
          type="button"
          disabled={!selectedDocId || workingAction !== null}
          onClick={onReOcrPage}
          className="dm-button dm-primary"
        >
          <RefreshCw className={`size-3.5 ${workingAction === "reocr" ? "animate-spin" : ""}`} />
          Re-OCR Page
        </button>

        <button
          type="button"
          disabled={!selectedDocId || workingAction !== null || Boolean(isWorkspaceDeleted)}
          onClick={onApproveDoc}
          title="Approve OCR quality as-is (marks Verified and searchable)"
          className="dm-button hover:border-emerald-500/40 hover:bg-emerald-500/10 hover:text-tone-emerald disabled:opacity-45"
        >
          <Check className="size-3.5" />
          Approve
        </button>

        <button
          type="button"
          disabled={!selectedDocId || workingAction !== null || Boolean(isWorkspaceDeleted)}
          onClick={onRejectDoc}
          title="Reject OCR output (excludes document from retrieval)"
          className="dm-button hover:border-rose-500/40 hover:bg-rose-500/10 hover:text-tone-rose disabled:opacity-45"
        >
          <XCircle className="size-3.5" />
          Reject
        </button>

        <button
          type="button"
          disabled={!selectedDocId || workingAction !== null}
          onClick={onPurge}
          title="Permanently purge document, chunks, and OCR diagnostics"
          aria-label="Purge document logs permanently"
          className="dm-button hover:border-rose-500/40 hover:bg-rose-500/10 hover:text-tone-rose"
        >
          <Trash2 className="size-3.5" />
          Purge
        </button>
      </div>
    </section>
  );
}
