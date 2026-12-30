"use client";

import type { RefObject } from "react";
import Link from "next/link";
import { FileText, Loader2, RotateCcw, ScanSearch, Trash2, Upload, X } from "lucide-react";
import { ACCEPTED_UPLOAD_ACCEPT } from "../../workspace/notebookUpload";
import type { UploadQueueItem } from "../../workspace/types";
import { formatUploadQueueHeader } from "../../workspace/uploadQueue";
import { PipelineStagePills } from "../PipelineStagePills";
import type { ManageDocItem } from "./types";

interface DocumentQueueListProps {
  notebookTitle?: string;
  activeNotebookId: string;
  docs: ManageDocItem[];
  activeDocId: string;
  uploadQueue: UploadQueueItem[];
  uploadProgress: string;
  queueBusy: boolean;
  reprocessingDocId: string | null;
  fileInputRef: RefObject<HTMLInputElement | null>;
  onUploadFiles: (files: File[]) => void;
  onClearSettled: () => void;
  onDismissQueueItem: (id: string) => void;
  onSelectDoc: (docId: string) => void;
  onToggleDoc: (doc: ManageDocItem) => void;
  onReprocessDoc: (doc: ManageDocItem) => void;
  onDeleteDoc: (docId: string) => void;
}

export function DocumentQueueList({
  notebookTitle,
  activeNotebookId,
  docs,
  activeDocId,
  uploadQueue,
  uploadProgress,
  queueBusy,
  reprocessingDocId,
  fileInputRef,
  onUploadFiles,
  onClearSettled,
  onDismissQueueItem,
  onSelectDoc,
  onToggleDoc,
  onReprocessDoc,
  onDeleteDoc,
}: DocumentQueueListProps) {
  return (
    <section className="min-w-0 border-b border-ws-line p-4 sm:p-5 lg:overflow-y-auto lg:border-r lg:border-b-0">
      <header className="mb-4 flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0">
          <h2 className="text-lg font-semibold tracking-tight">Documents &amp; Ingestion Pipeline</h2>
          <p className="mt-1 break-words text-xs text-ws-muted">{notebookTitle ?? "Select a notebook"}</p>
        </div>
        <div>
          <input
            ref={fileInputRef}
            type="file"
            multiple
            accept={ACCEPTED_UPLOAD_ACCEPT}
            className="hidden"
            onChange={(e) => {
              const selected = Array.from(e.target.files ?? []);
              if (selected.length) onUploadFiles(selected);
              e.target.value = "";
            }}
          />
          <button type="button" disabled={!activeNotebookId} onClick={() => fileInputRef.current?.click()} className="dm-button">
            {queueBusy ? <Loader2 className="size-3.5 animate-spin" /> : <Upload className="size-3.5" />}
            <span aria-live="polite" className="font-mono tabular-nums">{queueBusy ? uploadProgress || "Queueing…" : "Upload Files"}</span>
          </button>
        </div>
      </header>

      {uploadQueue.length > 0 && (
        <div aria-label="Notebook upload queue" className="mb-4 rounded-lg border border-ws-line bg-ws-rail p-3 text-xs">
          <div className="mb-2 flex items-center justify-between gap-2">
            <span className="font-medium text-foreground tabular-nums">{formatUploadQueueHeader(uploadQueue)}</span>
            {uploadQueue.some((q) => q.status === "ready" || q.status === "failed") && (
              <button type="button" onClick={onClearSettled} className="text-[11px] text-tone-indigo hover:opacity-80">
                Clear finished
              </button>
            )}
          </div>
          <div className="max-h-36 space-y-1.5 overflow-y-auto">
            {uploadQueue.map((item) => {
              const canRemove = item.status === "queued" || item.status === "ready" || item.status === "failed";
              return (
                <div key={item.id} className={`flex items-center justify-between gap-2 rounded border px-2.5 py-1.5 ${item.status === "failed" ? "border-rose-500/40 bg-rose-500/10" : "border-ws-line bg-background"}`}>
                  <div className="min-w-0 flex-1">
                    <p className="truncate font-mono text-[11px] text-foreground">{item.fileName}</p>
                    <p className={`truncate text-[11px] ${item.status === "failed" ? "text-tone-rose" : "text-ws-muted"}`}>{item.detail}</p>
                  </div>
                  <div className="flex shrink-0 items-center gap-1.5">
                    <span className={`rounded px-1.5 py-0.5 text-[10px] font-medium ${item.status === "ready" ? "bg-emerald-500/15 text-tone-emerald" : item.status === "failed" ? "bg-rose-500/15 text-tone-rose" : item.status === "queued" ? "bg-ws-hover text-ws-muted" : "bg-indigo-500/15 text-tone-indigo"}`}>
                      {item.status === "ready" ? "Ready" : item.status === "failed" ? "Failed" : item.status === "uploading" ? "Uploading" : item.status === "queued" ? "Queued" : "Processing"}
                    </span>
                    {canRemove && (
                      <button
                        type="button"
                        aria-label={item.status === "queued" ? `Cancel ${item.fileName}` : `Dismiss ${item.fileName}`}
                        onClick={() => onDismissQueueItem(item.id)}
                        className="text-ws-muted hover:text-foreground"
                      >
                        <X className="size-3.5" />
                      </button>
                    )}
                  </div>
                </div>
              );
            })}
          </div>
        </div>
      )}

      {docs.length > 0 ? (
        <div className="dm-card relative overflow-x-auto" tabIndex={0} role="region" aria-label="Documents table">
          <table className="w-full min-w-[27rem] border-collapse text-left text-xs">
            <thead className="border-b border-ws-line bg-ws-rail text-ws-muted">
              <tr>
                <th scope="col" className="p-3 font-medium">Filename</th>
                <th scope="col" className="px-2 font-medium">Chunks</th>
                <th scope="col" className="px-2 font-medium">Status</th>
                <th scope="col" className="px-2 font-medium">Active</th>
                <th scope="col" className="px-2 font-medium">Inspect</th>
                <th scope="col" aria-label="Delete" className="px-2 font-medium" />
              </tr>
            </thead>
            <tbody className="divide-y divide-ws-line">
              {docs.map((doc) => (
                <tr key={doc.id} className={activeDocId === doc.id ? "bg-indigo-500/10" : "hover:bg-ws-hover"}>
                  <td className="px-3 py-2">
                    <button type="button" aria-pressed={activeDocId === doc.id} onClick={() => onSelectDoc(doc.id)} className="flex w-full min-w-0 items-start gap-2 text-left">
                      <FileText className="mt-0.5 size-4 shrink-0 text-tone-indigo" />
                      <span className="min-w-0">
                        <span className="block max-w-[16rem] truncate font-medium text-foreground" title={doc.fileName}>{doc.fileName}</span>
                        <span className="mt-0.5 block text-[11px] text-ws-muted">{(doc.fileSizeBytes / 1024).toFixed(1)} KB</span>
                        {doc.status === "Failed" && doc.errorMessage && (
                          <span className="mt-1 block max-w-[16rem] break-words text-[11px] text-tone-rose">{doc.errorMessage}</span>
                        )}
                      </span>
                    </button>
                  </td>
                  <td className="px-2 tabular-nums text-foreground">{doc.chunkCount}</td>
                  <td className="px-2 py-2">
                    <div className="flex flex-col gap-1">
                      <span className={`inline-flex w-fit rounded px-2 py-0.5 text-[11px] font-medium ${doc.status === "Indexed" ? "bg-emerald-500/15 text-tone-emerald" : doc.status === "Failed" ? "bg-rose-500/15 text-tone-rose" : "bg-indigo-500/15 text-tone-indigo"}`}>
                        {doc.status}
                      </span>
                      {doc.fileName.toLowerCase().endsWith(".pdf") && <PipelineStagePills stages={doc.stages} />}
                    </div>
                  </td>
                  <td className="px-2">
                    <input type="checkbox" checked={doc.isSelected} onChange={() => onToggleDoc(doc)} aria-label={`Use ${doc.fileName} as a source`} className="size-4 accent-indigo-500" />
                  </td>
                  <td className="px-2">
                    <div className="flex items-center gap-1">
                      <Link href={`/manage?tab=ocr&documentId=${doc.id}&page=1`} aria-label={`Inspect OCR layout for ${doc.fileName}`} className="dm-icon size-7 text-tone-indigo hover:opacity-80">
                        <ScanSearch className="size-3.5" />
                      </Link>
                      {doc.status === "Failed" && (
                        <button
                          type="button"
                          disabled={reprocessingDocId !== null}
                          onClick={() => onReprocessDoc(doc)}
                          aria-label={`Resume ${doc.fileName}`}
                          title="Resume from saved stages"
                          className="dm-icon size-7 text-tone-amber hover:opacity-80"
                        >
                          <RotateCcw className={`size-3.5 ${reprocessingDocId === doc.id ? "animate-spin" : ""}`} />
                        </button>
                      )}
                    </div>
                  </td>
                  <td className="px-2">
                    <button type="button" onClick={() => onDeleteDoc(doc.id)} aria-label={`Delete ${doc.fileName}`} className="dm-icon size-7 hover:text-tone-rose">
                      <Trash2 className="size-3.5" />
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <p className="rounded-lg border border-dashed border-ws-line p-8 text-center text-sm text-ws-muted">
          No documents in this notebook. Upload a PDF, image, DOCX, XLSX, CSV, or text file.
        </p>
      )}
    </section>
  );
}
