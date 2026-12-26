"use client";

import { FileText, RefreshCw, RotateCcw } from "lucide-react";
import type { IngestionStageName } from "../../workspace/types";
import { PipelineStagePills, REPROCESS_STAGE_OPTIONS } from "../PipelineStagePills";
import type { ManageChunkItem, ManageDocItem } from "./types";

interface ChunkEditorPaneProps {
  activeDoc: ManageDocItem | null;
  chunks: ManageChunkItem[];
  activeChunkId: string;
  activeChunk: ManageChunkItem | null;
  editContent: string;
  canReOcrActivePage: boolean;
  stageSelected: IngestionStageName;
  reprocessingDocId: string | null;
  isSavingChunk: boolean;
  isReOcring: boolean;
  statusMsg: string | null;
  onStageChange: (docId: string, stage: IngestionStageName) => void;
  onReprocessDoc: (doc: ManageDocItem) => void;
  onSelectChunk: (chunk: ManageChunkItem) => void;
  onEditContent: (value: string) => void;
  onSaveAndReembed: () => void;
  onReOcrPage: (pageNumber: number) => void;
}

export function ChunkEditorPane({
  activeDoc,
  chunks,
  activeChunkId,
  activeChunk,
  editContent,
  canReOcrActivePage,
  stageSelected,
  reprocessingDocId,
  isSavingChunk,
  isReOcring,
  statusMsg,
  onStageChange,
  onReprocessDoc,
  onSelectChunk,
  onEditContent,
  onSaveAndReembed,
  onReOcrPage,
}: ChunkEditorPaneProps) {
  const renderStageControl = (doc: ManageDocItem, labelPrefix: string, primary: boolean) => (
    <div className="flex flex-wrap items-center gap-1.5">
      <select
        aria-label={`${labelPrefix} stage for ${doc.fileName}`}
        value={stageSelected}
        onChange={(e) => onStageChange(doc.id, e.target.value as IngestionStageName)}
        className="dm-field h-8 min-w-0 flex-1 !py-0 text-[11px]"
      >
        {REPROCESS_STAGE_OPTIONS.map((opt) => (
          <option key={opt.value} value={opt.value}>{opt.label}</option>
        ))}
      </select>
      <button
        type="button"
        disabled={reprocessingDocId !== null}
        onClick={() => onReprocessDoc(doc)}
        className={primary ? "dm-button dm-primary h-8 px-3 text-[11px]" : "dm-button h-8 px-2.5 text-[11px]"}
      >
        <RotateCcw className={`size-3.5 ${reprocessingDocId === doc.id ? "animate-spin" : ""}`} />
        {doc.status === "Failed" ? "Resume" : "Reprocess"}
      </button>
    </div>
  );

  return (
    <aside aria-label="Chunks and OCR inspector" className="flex min-w-0 flex-col bg-ws-rail p-4 lg:overflow-y-auto">
      <h2 className="flex items-center gap-2 text-sm font-semibold">
        <FileText className="size-4 text-tone-indigo" /> Chunks &amp; OCR Inspector
      </h2>
      {activeDoc && (
        <div className="mt-1.5 flex flex-col gap-2 border-b border-ws-line pb-3">
          <p className="break-words text-xs text-ws-muted">{activeDoc.fileName}</p>
          {activeDoc.fileName.toLowerCase().endsWith(".pdf") && (
            <>
              <PipelineStagePills stages={activeDoc.stages} showTitles />
              {activeDoc.status !== "Processing" && renderStageControl(activeDoc, "Reprocess", false)}
            </>
          )}
        </div>
      )}

      {chunks.length > 0 && (
        <div aria-label="Document chunks" className="my-3 flex max-h-28 shrink-0 flex-wrap gap-1.5 overflow-y-auto">
          {chunks.map((chunk) => (
            <button
              key={chunk.id}
              type="button"
              aria-pressed={activeChunkId === chunk.id}
              onClick={() => onSelectChunk(chunk)}
              className={`dm-button min-h-7 px-2 text-[11px] ${
                activeChunkId === chunk.id
                  ? "border-indigo-500/60 bg-indigo-500/15 text-tone-indigo"
                  : chunk.needsReview
                    ? "border-amber-500/40 text-tone-amber"
                    : ""
              }`}
            >
              #{chunk.chunkIndex + 1} {chunk.needsReview || chunk.isOcr ? "OCR" : ""}
            </button>
          ))}
        </div>
      )}

      {activeChunk ? (
        <div className="flex flex-1 flex-col gap-3 text-xs">
          {activeChunk.isOcr && (
            <p className={`rounded-md border px-2.5 py-1.5 font-medium ${activeChunk.needsReview ? "border-amber-500/35 bg-amber-500/10 text-tone-amber" : "border-emerald-500/35 bg-emerald-500/10 text-tone-emerald"}`}>
              OCR{activeChunk.ocrConfidence == null ? "" : ` · ${Math.round(activeChunk.ocrConfidence * 100)}% confidence`} · {activeChunk.needsReview ? "Needs review" : "Reviewed"}
            </p>
          )}
          <div className="flex flex-wrap gap-x-3 gap-y-1 text-[11px] text-ws-muted">
            {activeChunk.pageNumber && <span>Page {activeChunk.pageNumber}</span>}
            {activeChunk.sectionTitle && <span className="break-words">{activeChunk.sectionTitle}</span>}
            <span className="tabular-nums">~{activeChunk.tokenEstimate} tokens</span>
          </div>
          <label className="flex flex-1 flex-col gap-2 text-foreground">
            Chunk text
            <textarea rows={10} value={editContent} onChange={(e) => onEditContent(e.target.value)} className="dm-field min-h-32 flex-1 resize-y p-3 font-mono text-xs leading-relaxed" />
          </label>
          {statusMsg && <p role="status" className="text-xs text-tone-emerald">{statusMsg}</p>}
          <div className="flex flex-wrap gap-2">
            <button type="button" disabled={isSavingChunk || isReOcring || !editContent.trim()} onClick={onSaveAndReembed} className="dm-button dm-primary grow">
              {isSavingChunk ? "Re-embedding..." : "Save & Re-embed Chunk"}
            </button>
            {canReOcrActivePage && activeChunk.pageNumber && (
              <button type="button" disabled={isReOcring || isSavingChunk} onClick={() => onReOcrPage(activeChunk.pageNumber!)} className="dm-button grow border-amber-500/40 bg-amber-500/10 text-tone-amber">
                <RefreshCw className={`size-3.5 ${isReOcring ? "animate-spin" : ""}`} />
                {isReOcring ? "Re-OCR..." : `Re-OCR Page ${activeChunk.pageNumber}`}
              </button>
            )}
          </div>
        </div>
      ) : activeDoc?.status === "Failed" ? (
        <div role="alert" className="mt-4 rounded-lg border border-rose-500/35 bg-rose-500/10 p-3 text-xs text-tone-rose">
          <div className="flex items-center justify-between gap-2 font-medium">
            <span className="truncate">{activeDoc.fileName}</span>
            <span className="shrink-0 tabular-nums">0 chunks</span>
          </div>
          <p className="mt-1.5 break-words leading-relaxed">{activeDoc.errorMessage || "Document ingestion failed."}</p>
          <div className="mt-3">{renderStageControl(activeDoc, "Inspector reprocess", true)}</div>
        </div>
      ) : (
        <p className="mt-4 rounded-lg border border-dashed border-ws-line p-4 text-center text-xs text-ws-muted">
          Select an indexed document to inspect or edit its OCR chunks.
        </p>
      )}
    </aside>
  );
}
