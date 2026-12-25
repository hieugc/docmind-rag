"use client";

import { useRef, useState } from "react";
import { ChevronDown, ChevronRight, FileText, Plus, Upload } from "lucide-react";
import { apiJson } from "./api";
import type { SourceDocument, SourceScope, SourceTree, TreeNode } from "./types";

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

export function TreeSourcesPanel({ documents, choices, onChoice, onUpload, onSeed, onFailure, uploading, uploadProgress, onPreview }: {
  documents: SourceDocument[];
  choices: TreeSelections;
  onChoice: (document: string, leaves: string[]) => void;
  onUpload: (files: File[]) => void;
  onSeed: () => void;
  onFailure: (error: unknown) => void;
  uploading: boolean;
  uploadProgress: string;
  onPreview: (document: SourceDocument) => void;
}) {
  const [trees, setTrees] = useState<Record<string, SourceTree>>({});
  const [expanded, setExpanded] = useState<Set<string>>(new Set());
  const [loading, setLoading] = useState<Set<string>>(new Set());
  const [dragging, setDragging] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);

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
            {node.nodeType === "Figure" && <span className="mt-1 block w-fit rounded bg-amber-500/15 px-1.5 text-[11px] text-amber-400">Figure OCR</span>}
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
        <button type="button" disabled={uploading} onClick={() => fileInput.current?.click()} className="ws-button ws-primary">
          <Plus size={14} /> Upload
        </button>
      </header>
      <input ref={fileInput} type="file" multiple aria-label="Upload sources"
        accept=".pdf,.doc,.docx,.xlsx,.csv,.xml,.md,.markdown,.txt,.png,.jpg,.jpeg,.webp" className="sr-only"
        onChange={(event) => {
          onUpload(Array.from(event.currentTarget.files ?? []));
          event.currentTarget.value = "";
        }} />
      <div className="min-h-0 flex-1 space-y-2 overflow-y-auto pb-2">
        {documents.length === 0 && <div className="rounded-xl border border-ws-line bg-ws-card p-3 text-xs text-ws-muted">
          <p>Upload a file or load the sample notebook sources.</p>
          <button type="button" className="mt-2 underline" disabled={uploading} onClick={onSeed}>Load sample documents</button>
        </div>}
        {documents.map((doc) => {
          const tree = trees[doc.id];
          const root = tree?.nodes.find((node) => node.parentId === null);
          const active = doc.isActive !== false && doc.status === "Indexed";
          const selection = choices[doc.id] ?? (doc.isSelected ? [doc.id] : []);
          const total = tree && root ? leafIds(tree, root).length : 1;
          const selected = active ? selection.includes(doc.id) ? total : selection.length : 0;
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
                  <button type="button" onClick={() => onPreview(doc)} disabled={doc.status !== "Indexed"}
                    title={doc.fileName} className="flex max-w-full items-center gap-1 truncate text-left text-xs hover:text-indigo-400">
                    <FileText size={12} className="shrink-0" /><span className="truncate">{doc.fileName}</span>
                  </button>
                  <div className="mt-1 flex flex-wrap gap-1 text-[11px]">
                    <span className={`rounded border px-1.5 ${active ? "border-indigo-500/50 bg-indigo-500/15 text-indigo-300" : "border-ws-line"}`}>
                      {doc.status === "Indexed" ? `v${doc.version ?? 1} ${active ? "Active" : "Archived"}` : doc.status}
                    </span>
                    <span className="rounded bg-ws-hover px-1.5 text-ws-muted">{doc.fileName.split(".").at(-1)?.toUpperCase()} · {doc.chunkCount} chunks</span>
                  </div>
                  {doc.errorMessage && <p className="mt-1 text-xs text-rose-400">{doc.errorMessage}</p>}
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
      <button type="button" disabled={uploading} onClick={() => fileInput.current?.click()}
        onDragOver={(event) => { event.preventDefault(); setDragging(true); }} onDragLeave={() => setDragging(false)}
        onDrop={(event) => { event.preventDefault(); setDragging(false); onUpload(Array.from(event.dataTransfer.files)); }}
        className={`mt-3 grid w-full shrink-0 justify-items-center gap-1 rounded-xl border border-dashed p-3 text-xs ${dragging ? "border-indigo-500 bg-indigo-500/10" : "border-ws-line bg-ws-card"}`}>
        <Upload size={17} className="text-indigo-400" />
        <span aria-live="polite" className="font-mono text-[11px] tabular-nums text-ws-muted">{uploading ? uploadProgress || "Processing sources…" : "Drop files or browse"}</span>
      </button>
    </aside>
  );
}
