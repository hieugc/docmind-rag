"use client";

import { useRef, useState } from "react";
import { ChevronDown, ChevronRight, FileText, Loader2, Plus, Trash2, Upload, X } from "lucide-react";
import { apiJson } from "./api";
import { ACCEPTED_UPLOAD_ACCEPT } from "./notebookUpload";
import type { PdfStageSummary, SourceDocument, SourceScope, SourceTree, TreeNode, UploadQueueItem } from "./types";
import { formatUploadQueueHeader } from "./uploadQueue";

const DOC_STAGE_LABEL: Record<string, string> = {
  Render: "S1 · Render",
  Layout: "S2 · Layout",
  Ocr: "S3 · OCR",
  Embed: "S4 · Embed",
};

function formatDocumentStagePill(doc: SourceDocument): string | null {
  if (doc.status !== "Processing" && doc.jobStatus !== "Processing" && doc.jobStatus !== "Queued") return null;
  if (!doc.currentStage) return doc.jobStatus ?? "Processing";
  const prefix = DOC_STAGE_LABEL[doc.currentStage] ?? doc.currentStage;
  const key = doc.currentStage.toLowerCase() as keyof PdfStageSummary;
  const metric = doc.stages?.[key];
  if (metric && metric.total > 0) return `${prefix} ${metric.completed}/${metric.total}`;
  return prefix;
}

export type TreeSelections = Record<string, string[] | undefined>;

export function sourceScope(documents: SourceDocument[], choices: TreeSelections): SourceScope {
  const active = documents.filter((doc) => doc.status === "Indexed" && doc.isActive !== false);
  const included = active.filter((doc) => choices[doc.id] === undefined ? doc.isSelected : choices[doc.id]!.length > 0);
  return {
    documentIds: included.map((doc) => doc.id),
    selectedNodeIds: included.some((doc) => choices[doc.id] !== undefined)
      ? included.flatMap((doc) => choices[doc.id] ?? [doc.id]) : undefined,
  };
}

function leafIds(tree: SourceTree, node: TreeNode): string[] {
  const descendants = tree.nodes.filter((entry) => entry.path === node.path || entry.path.startsWith(node.path + "."));
  const parents = new Set(descendants.map((entry) => entry.parentId));
  return descendants.filter((entry) => !parents.has(entry.id)).map((entry) => entry.id);
}

function Checkbox({ label, selected, total, disabled, onChange }: {
  label: string; selected: number; total: number; disabled?: boolean; onChange: () => void;
}) {
  const mixed = selected > 0 && selected < total;
  return <input ref={(control) => { if (control) control.indeterminate = mixed; }} type="checkbox"
    aria-label={label} aria-checked={mixed ? "mixed" : selected === total}
    className="mt-1 size-3.5 shrink-0 accent-indigo-500" checked={total > 0 && selected === total} disabled={disabled} onChange={onChange} />;
}

export function TreeSourcesPanel({ documents, choices, onChoice, onUpload, onSeed, onFailure, onDismissDocument, uploading, uploadQueue = [], onDismissQueueItem, onClearSettledQueue, maxDocuments, uploadProgress, onPreview, canSeedDemo = true }: {
  documents: SourceDocument[];
  choices: TreeSelections;
  onChoice: (document: string, leaves: string[]) => void;
  onUpload: (files: File[]) => void;
  onSeed: () => void;
  onFailure: (error: unknown) => void;
  onDismissDocument?: (document: SourceDocument) => Promise<void> | void;
  uploading: boolean;
  uploadQueue?: UploadQueueItem[];
  onDismissQueueItem?: (id: string) => void;
  onClearSettledQueue?: () => void;
  maxDocuments?: number;
  uploadProgress: string;
  onPreview: (document: SourceDocument) => void;
  canSeedDemo?: boolean;
}) {
  const [trees, setTrees] = useState<Record<string, SourceTree>>({});
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const [loading, setLoading] = useState<Set<string>>(new Set());
  const [removing, setRemoving] = useState<Set<string>>(new Set());
  const [dragging, setDragging] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);

  async function removeDocument(doc: SourceDocument) {
    if (!onDismissDocument || removing.has(doc.id)) return;
    setRemoving((current) => new Set(current).add(doc.id));
    try {
      await onDismissDocument(doc);
    } catch (error) {
      onFailure(error);
    } finally {
      setRemoving((current) => {
        const next = new Set(current);
        next.delete(doc.id);
        return next;
      });
    }
  }

  async function toggleDocument(id: string) {
    const open = expanded.has(id);
    setExpanded((current) => {
      const next = new Set(current);
      if (open) next.delete(id);
      else next.add(id);
      return next;
    });
    if (open || trees[id] || loading.has(id)) return;
    setLoading((current) => new Set(current).add(id));
    try {
      const tree = await apiJson<SourceTree>(`/api/documents/${id}/tree`);
      setTrees((current) => ({ ...current, [id]: tree }));
    } catch (error) {
      onFailure(error);
      setExpanded((current) => {
        const next = new Set(current);
        next.delete(id);
        return next;
      });
    } finally {
      setLoading((current) => {
        const next = new Set(current);
        next.delete(id);
        return next;
      });
    }
  }

  function nodeRow(document: SourceDocument, tree: SourceTree, node: TreeNode, selection: string[], depth = 0) {
    const children = tree.nodes.filter((entry) => entry.parentId === node.id);
    const childrenOpen = !expanded.has(`closed-${node.id}`);
    const leaves = leafIds(tree, node);
    const wholeDocument = selection.includes(document.id);
    const selected = wholeDocument ? leaves.length : leaves.filter((id) => selection.includes(id)).length;
    return (
      <li key={node.id} className="min-w-0">
        <div className="flex min-w-0 items-start gap-1.5 rounded-md px-1.5 py-1 hover:bg-ws-hover" style={{ paddingInlineStart: 6 + Math.min(depth, 8) * 9 }}>
          {children.length > 0 ? (
            <button type="button" aria-label={`${childrenOpen ? "Collapse" : "Expand"} ${node.title}`}
              aria-expanded={childrenOpen} className="mt-0.5 size-4 shrink-0 text-ws-muted"
              onClick={() => setExpanded((current) => {
                const next = new Set(current);
                if (childrenOpen) next.add(`closed-${node.id}`);
                else next.delete(`closed-${node.id}`);
                return next;
              })}>
              {childrenOpen ? <ChevronDown size={14} /> : <ChevronRight size={14} />}
            </button>
          ) : <span className="w-4 shrink-0" />}
          <Checkbox label={`Select ${node.nodeType === "Section" && node.title.startsWith("Page ") ? `text on ${node.title}` : node.title}`} selected={selected} total={leaves.length}
            disabled={document.isActive === false} onChange={() => {
              const root = tree.nodes.find((entry) => entry.parentId === null);
              const base = wholeDocument && root ? leafIds(tree, root) : selection;
              const next = selected === leaves.length ? base.filter((id) => !leaves.includes(id)) : [...new Set([...base, ...leaves])];
              onChoice(document.id, next);
            }} />
          <span className="min-w-0 break-words text-[13px]">
            {node.sourceMeta?.xpath ?? (node.nodeType === "Section" && node.title.startsWith("Page ") ? "Page text" : node.title)}
            {node.nodeType === "Figure" && <span className="mt-1 block w-fit rounded bg-amber-500/15 px-1.5 text-[11px] text-tone-amber">Figure OCR</span>}
          </span>
        </div>
        {childrenOpen && children.length > 0 && <ul>{children.map((entry) => nodeRow(document, tree, entry, selection, depth + 1))}</ul>}
      </li>
    );
  }

  return (
    <aside aria-label="Knowledge tree" className="flex h-full min-h-0 min-w-0 flex-col overflow-hidden border-r border-ws-line bg-ws-rail px-4 py-4">
      <header className="mb-3 flex items-start justify-between gap-2.5 text-sm font-medium">
        <h2 className="max-w-36">Knowledge Tree · {documents.length} sources</h2>
        <button type="button" onClick={() => fileInput.current?.click()} className="ws-button ws-primary">
          <Plus size={14} /> Upload
        </button>
      </header>
      <input ref={fileInput} type="file" multiple aria-label="Upload sources"
        accept={ACCEPTED_UPLOAD_ACCEPT} className="sr-only"
        onChange={(event) => {
          onUpload(Array.from(event.currentTarget.files ?? []));
          event.currentTarget.value = "";
        }} />
      <div className="min-h-0 flex-1 space-y-2 overflow-y-auto pb-2">
        {documents.length === 0 && <div className="rounded-xl border border-ws-line bg-ws-card p-3 text-xs text-ws-muted">
          <p>{canSeedDemo ? "Upload a file or load the sample notebook sources." : "Upload a file to start indexing sources."}</p>
          {canSeedDemo && (
            <button type="button" className="mt-2 underline" disabled={uploading} onClick={onSeed}>Load sample documents</button>
          )}
        </div>}
        {documents.map((doc) => {
          const tree = trees[doc.id];
          const root = tree?.nodes.find((node) => node.parentId === null);
          const active = doc.isActive !== false && doc.status === "Indexed";
          const selection = choices[doc.id] ?? (doc.isSelected ? [doc.id] : []);
          const total = tree && root ? leafIds(tree, root).length : 1;
          const selected = active ? selection.includes(doc.id) ? total : selection.length : 0;
          const stageLabel = formatDocumentStagePill(doc);
          return (
            <section key={doc.id} className={`rounded-xl border border-ws-line p-2.5 ${active ? "bg-ws-card" : "text-ws-muted"}`}>
              <div className="flex min-w-0 items-start gap-1.5">
                <button type="button" className="mt-0.5 size-4 shrink-0 text-ws-muted"
                  aria-label={`${expanded.has(doc.id) ? "Collapse" : "Expand"} ${doc.fileName}`} aria-expanded={expanded.has(doc.id)}
                  disabled={doc.status !== "Indexed"} onClick={() => void toggleDocument(doc.id)}>
                  {expanded.has(doc.id) ? <ChevronDown size={14} /> : <ChevronRight size={14} />}
                </button>
                <Checkbox label={`Select ${doc.fileName}`} selected={selected} total={total} disabled={!active}
                  onChange={() => onChoice(doc.id, selected === total ? [] : [doc.id])} />
                <div className="min-w-0 flex-1">
                  <div className="flex min-w-0 items-center justify-between gap-1">
                    <button type="button" onClick={() => onPreview(doc)} disabled={doc.status !== "Indexed"}
                      title={doc.fileName} className="flex min-w-0 flex-1 items-center gap-1 truncate text-left text-xs hover:text-tone-indigo">
                      <FileText size={12} className="shrink-0" /><span className="truncate">{doc.fileName}</span>
                    </button>
                    {onDismissDocument && (
                      <button
                        type="button"
                        disabled={removing.has(doc.id)}
                        title="Remove from workspace — keeps Admin logs"
                        aria-label={`Remove ${doc.fileName} from workspace`}
                        onClick={() => void removeDocument(doc)}
                        className="shrink-0 rounded p-0.5 text-ws-muted transition-colors hover:bg-rose-500/15 hover:text-tone-rose disabled:opacity-40"
                      >
                        <Trash2 size={12} />
                      </button>
                    )}
                  </div>
                  <div className="mt-1 flex flex-wrap gap-1 text-[11px]">
                    <span className={`rounded border px-1.5 ${active ? "border-indigo-500/50 bg-indigo-500/15 text-tone-indigo" : doc.status === "Failed" ? "border-rose-500/40 bg-rose-500/15 text-tone-rose" : "border-ws-line"}`}>
                      {doc.status === "Indexed" ? `v${doc.version ?? 1} ${active ? "Active" : "Archived"}` : doc.status}
                    </span>
                    {stageLabel && (
                      <span className="inline-flex items-center gap-1 rounded border border-indigo-500/40 bg-indigo-500/10 px-1.5 font-mono text-[10px] text-tone-indigo tabular-nums">
                        <Loader2 size={10} className="animate-spin" /> {stageLabel}
                      </span>
                    )}
                    {doc.originalPageCount != null && doc.indexedPageCount != null && doc.originalPageCount > doc.indexedPageCount && (
                      <span
                        title={`Demo limit: only pages 1–${doc.indexedPageCount} of ${doc.originalPageCount} were OCR-indexed.`}
                        className="rounded border border-amber-500/40 bg-amber-500/15 px-1.5 text-tone-amber tabular-nums"
                      >
                        1–{doc.indexedPageCount} / {doc.originalPageCount}p · demo limit
                      </span>
                    )}
                    <span className="rounded bg-ws-hover px-1.5 text-ws-muted">{doc.fileName.split(".").at(-1)?.toUpperCase()} · {doc.chunkCount} chunks</span>
                  </div>
                  {doc.errorMessage && <p className="mt-1 text-xs text-tone-rose">{doc.errorMessage}</p>}
                </div>
              </div>
              {loading.has(doc.id) && <p className="ml-6 mt-2 text-xs text-ws-muted">Loading tree…</p>}
              {expanded.has(doc.id) && tree && root && (
                <ul className="ml-2 mt-2 border-l border-ws-line pl-1">
                  {tree.nodes.filter((node) => node.parentId === root.id).map((node) => nodeRow(doc, tree, node, selection))}
                </ul>
              )}
            </section>
          );
        })}
      </div>
      {uploadQueue.length > 0 && (
        <section aria-label="Upload Queue" className="mt-3 flex shrink-0 flex-col gap-1.5 rounded-xl border border-ws-line bg-ws-card p-2.5">
          <div className="flex items-center justify-between gap-2 border-b border-ws-line pb-1.5">
            <span className="truncate text-[11px] font-medium tabular-nums">{formatUploadQueueHeader(uploadQueue)}</span>
            {onClearSettledQueue && uploadQueue.some((q) => q.status === "ready" || q.status === "failed") && (
              <button type="button" onClick={onClearSettledQueue} className="shrink-0 text-[11px] text-tone-indigo hover:underline">
                Clear done
              </button>
            )}
          </div>
          <div className="max-h-36 space-y-1.5 overflow-y-auto">
            {uploadQueue.map((item) => {
              const badgeClass =
                item.status === "ready"
                  ? "border-emerald-500/40 bg-emerald-500/15 text-tone-emerald"
                  : item.status === "failed"
                    ? "border-rose-500/40 bg-rose-500/15 text-tone-rose"
                    : item.status === "processing"
                      ? "border-indigo-500/40 bg-indigo-500/15 text-tone-indigo"
                      : item.status === "uploading"
                        ? "border-indigo-400/30 bg-ws-hover text-tone-indigo"
                        : "border-ws-line bg-ws-rail text-ws-muted";
              const statusLabel =
                item.status === "ready"
                  ? "Ready"
                  : item.status === "failed"
                    ? `Failed${item.statusCode ? ` ${item.statusCode}` : ""}`
                    : item.status === "queued"
                      ? "Queued"
                      : item.status === "uploading"
                        ? "Uploading"
                        : item.detail;
              const canRemove = item.status === "queued" || item.status === "ready" || item.status === "failed";
              return (
                <div key={item.id} className={`rounded-md border px-2 py-1.5 text-[11px] ${item.status === "failed" ? "border-rose-500/35 bg-rose-500/10" : "border-ws-line bg-ws-rail"}`}>
                  <div className="flex items-center justify-between gap-1.5">
                    <span className="min-w-0 flex-1 truncate font-mono text-[11px]" title={item.fileName}>{item.fileName}</span>
                    <span className={`inline-flex shrink-0 items-center gap-1 rounded border px-1.5 py-0.5 text-[10px] font-medium tabular-nums ${badgeClass}`}>
                      {(item.status === "uploading" || item.status === "processing") && <Loader2 size={10} className="animate-spin" />}
                      <span className="max-w-32 truncate">{statusLabel}</span>
                    </span>
                    {onDismissQueueItem && canRemove && (
                      <button
                        type="button"
                        onClick={() => onDismissQueueItem(item.id)}
                        aria-label={item.status === "queued" ? `Cancel ${item.fileName}` : `Dismiss ${item.fileName}`}
                        className="text-ws-muted hover:text-foreground"
                      >
                        <X size={12} />
                      </button>
                    )}
                  </div>
                  {item.status === "failed" && item.error && (
                    <p className="mt-0.5 break-words text-[10px] text-tone-rose">{item.error}</p>
                  )}
                </div>
              );
            })}
          </div>
        </section>
      )}
      <button type="button" onClick={() => fileInput.current?.click()}
        onDragOver={(event) => { event.preventDefault(); setDragging(true); }} onDragLeave={() => setDragging(false)}
        onDrop={(event) => { event.preventDefault(); setDragging(false); onUpload(Array.from(event.dataTransfer.files)); }}
        className={`mt-2.5 grid w-full shrink-0 justify-items-center gap-1 rounded-xl border border-dashed p-3 text-xs ${dragging ? "border-indigo-500 bg-indigo-500/10" : "border-ws-line bg-ws-card hover:border-indigo-500/60"}`}>
        <Upload size={17} className="text-tone-indigo" />
        <span aria-live="polite" className="font-mono text-[11px] tabular-nums text-ws-muted">
          {uploading ? uploadProgress || "Processing queued files…" : `Drop files or browse${maxDocuments ? ` (max ${maxDocuments})` : ""}`}
        </span>
      </button>
    </aside>
  );
}
