"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import Link from "next/link";
import { ArrowLeft, BookOpen, FileText, FolderPlus, Loader2, Trash2, Upload } from "lucide-react";

const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

interface Notebook {
  id: string;
  title: string;
  description?: string | null;
}

interface DocItem {
  id: string;
  notebookId: string;
  fileName: string;
  fileSizeBytes: number;
  status: string;
  isSelected: boolean;
  chunkCount: number;
  errorMessage?: string | null;
  createdAtUtc: string;
}

interface ChunkItem {
  id: string;
  documentId: string;
  chunkIndex: number;
  content: string;
  sectionTitle?: string | null;
  pageNumber?: number | null;
  tokenEstimate: number;
  isOcr: boolean;
  ocrConfidence?: number | null;
  needsReview: boolean;
}

export default function NotebooksManagerPage() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [activeNotebookId, setActiveNotebookId] = useState("");
  const [showCreateNb, setShowCreateNb] = useState(false);
  const [newTitle, setNewTitle] = useState("");
  const [newDesc, setNewDesc] = useState("");

  const [docs, setDocs] = useState<DocItem[]>([]);
  const [activeDocId, setActiveDocId] = useState("");
  const [isUploading, setIsUploading] = useState(false);

  const [chunks, setChunks] = useState<ChunkItem[]>([]);
  const [activeChunkId, setActiveChunkId] = useState("");
  const [editContent, setEditContent] = useState("");
  const [isSavingChunk, setIsSavingChunk] = useState(false);
  const [statusMsg, setStatusMsg] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);

  const loadChunks = useCallback(async (docId: string) => {
    if (!docId) {
      setChunks([]);
      setActiveChunkId("");
      setEditContent("");
      return;
    }
    const res = await fetch(`${API_URL}/api/documents/${docId}/chunks`, { credentials: "include" });
    if (res.ok) {
      const list: ChunkItem[] = await res.json();
      setChunks(list);
      if (list.length > 0) {
        const firstNeedsReview = list.find((c) => c.needsReview) ?? list[0];
        setActiveChunkId(firstNeedsReview.id);
        setEditContent(firstNeedsReview.content);
      } else {
        setActiveChunkId("");
        setEditContent("");
      }
    }
  }, []);

  const loadDocs = useCallback(async (nbId: string) => {
    if (!nbId) return;
    const res = await fetch(`${API_URL}/api/documents?notebookId=${nbId}`, { credentials: "include" });
    if (res.ok) {
      const list: DocItem[] = await res.json();
      setDocs(list);
      if (list.length > 0) {
        setActiveDocId(list[0].id);
        await loadChunks(list[0].id);
      } else {
        setActiveDocId("");
        setChunks([]);
        setActiveChunkId("");
        setEditContent("");
      }
    }
  }, [loadChunks]);

  useEffect(() => {
    let active = true;
    fetch(`${API_URL}/api/notebooks`, { credentials: "include" })
      .then(async (res) => {
        if (!active || !res.ok) return;
        const list: Notebook[] = await res.json();
        setNotebooks(list);
        if (list.length > 0) {
          setActiveNotebookId(list[0].id);
          const dRes = await fetch(`${API_URL}/api/documents?notebookId=${list[0].id}`, { credentials: "include" });
          if (active && dRes.ok) {
            const docList: DocItem[] = await dRes.json();
            setDocs(docList);
            if (docList.length > 0) {
              setActiveDocId(docList[0].id);
              const cRes = await fetch(`${API_URL}/api/documents/${docList[0].id}/chunks`, { credentials: "include" });
              if (active && cRes.ok) {
                const chunkList: ChunkItem[] = await cRes.json();
                setChunks(chunkList);
                if (chunkList.length > 0) {
                  const target = chunkList.find((c) => c.needsReview) ?? chunkList[0];
                  setActiveChunkId(target.id);
                  setEditContent(target.content);
                }
              }
            }
          }
        }
      })
      .catch((e: unknown) => {
        if (active) setError(e instanceof Error ? e.message : "Failed to load notebooks");
      });
    return () => {
      active = false;
    };
  }, []);

  const handleSelectNotebook = async (nbId: string) => {
    setActiveNotebookId(nbId);
    setStatusMsg(null);
    await loadDocs(nbId);
  };

  const handleCreateNotebook = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newTitle.trim()) return;
    setError(null);
    const res = await fetch(`${API_URL}/api/notebooks`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      credentials: "include",
      body: JSON.stringify({ title: newTitle.trim(), description: newDesc.trim() || null }),
    });
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      setError(body.error ?? "Failed to create notebook");
      return;
    }
    const created: Notebook = await res.json();
    setNotebooks((prev) => [created, ...prev]);
    setNewTitle("");
    setNewDesc("");
    setShowCreateNb(false);
    await handleSelectNotebook(created.id);
  };

  const handleDeleteNotebook = async (id: string) => {
    const res = await fetch(`${API_URL}/api/notebooks/${id}`, {
      method: "DELETE",
      credentials: "include",
    });
    if (res.ok) {
      const remaining = notebooks.filter((n) => n.id !== id);
      setNotebooks(remaining);
      if (activeNotebookId === id) {
        if (remaining.length > 0) await handleSelectNotebook(remaining[0].id);
        else {
          setActiveNotebookId("");
          setDocs([]);
          setChunks([]);
        }
      }
    }
  };

  const handleUpload = async (file: File) => {
    if (!activeNotebookId) return;
    setError(null);
    setIsUploading(true);
    try {
      const form = new FormData();
      form.append("file", file);
      const res = await fetch(`${API_URL}/api/documents?notebookId=${activeNotebookId}`, {
        method: "POST",
        credentials: "include",
        body: form,
      });
      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        throw new Error(body.error ?? "Upload failed");
      }
      const uploadJson = await res.json();
      await loadDocs(activeNotebookId);

      if (res.status === 202 && uploadJson.jobId) {
        for (let i = 0; i < 60; i++) {
          await new Promise((r) => setTimeout(r, 400));
          const jobRes = await fetch(`${API_URL}/api/jobs/${uploadJson.jobId}`, { credentials: "include" });
          if (!jobRes.ok) break;
          const jobJson = await jobRes.json();
          if (jobJson.status === "Ready") break;
          if (jobJson.status === "Failed") {
            throw new Error(jobJson.errorMessage ?? "Background ingestion failed");
          }
        }
        await loadDocs(activeNotebookId);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : "Upload failed");
    } finally {
      setIsUploading(false);
    }
  };

  const handleToggleDoc = async (doc: DocItem) => {
    const next = !doc.isSelected;
    setDocs((prev) => prev.map((d) => (d.id === doc.id ? { ...d, isSelected: next } : d)));
    await fetch(`${API_URL}/api/documents/${doc.id}/toggle?isSelected=${next}`, {
      method: "PATCH",
      credentials: "include",
    });
  };

  const handleDeleteDoc = async (docId: string) => {
    const res = await fetch(`${API_URL}/api/documents/${docId}`, {
      method: "DELETE",
      credentials: "include",
    });
    if (res.ok) {
      const remaining = docs.filter((d) => d.id !== docId);
      setDocs(remaining);
      if (activeDocId === docId) {
        if (remaining.length > 0) {
          setActiveDocId(remaining[0].id);
          await loadChunks(remaining[0].id);
        } else {
          setActiveDocId("");
          await loadChunks("");
        }
      }
    }
  };

  const handleSaveAndReembedChunk = async () => {
    if (!activeChunkId || !editContent.trim()) return;
    setIsSavingChunk(true);
    setStatusMsg(null);
    setError(null);
    try {
      const res = await fetch(`${API_URL}/api/chunks/${activeChunkId}`, {
        method: "PATCH",
        headers: { "Content-Type": "application/json" },
        credentials: "include",
        body: JSON.stringify({ content: editContent.trim(), markReviewed: true }),
      });
      if (!res.ok) throw new Error("Failed to re-embed chunk");
      const updated: ChunkItem = await res.json();
      setChunks((prev) => prev.map((c) => (c.id === updated.id ? updated : c)));
      setStatusMsg("Saved & re-embedded chunk.");
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to save chunk");
    } finally {
      setIsSavingChunk(false);
    }
  };

  const activeChunk = chunks.find((c) => c.id === activeChunkId) ?? null;

  return (
    <div className="flex h-screen flex-col bg-zinc-950 text-zinc-100">
      <header className="flex items-center justify-between border-b border-zinc-800 bg-zinc-900/70 px-6 py-3">
        <div className="flex items-center gap-4">
          <Link
            href="/"
            className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-700 bg-zinc-800/70 px-3 py-1.5 text-xs font-medium text-zinc-200 hover:bg-zinc-800"
          >
            <ArrowLeft className="h-3.5 w-3.5" />
            Back to Workspace
          </Link>
          <div className="flex items-center gap-2">
            <BookOpen className="h-4 w-4 text-indigo-400" />
            <span className="text-sm font-semibold">Notebooks, Pipeline &amp; OCR Chunks</span>
          </div>
        </div>

        <button
          type="button"
          onClick={() => setShowCreateNb((v) => !v)}
          className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-xs font-medium text-white hover:bg-indigo-500"
        >
          <FolderPlus className="h-3.5 w-3.5" />
          New Notebook
        </button>
      </header>

      {error && (
        <div className="border-b border-rose-500/30 bg-rose-500/10 px-6 py-2 text-xs text-rose-300">
          {error}
        </div>
      )}

      {showCreateNb && (
        <form onSubmit={(e) => void handleCreateNotebook(e)} className="flex items-center gap-3 border-b border-zinc-800 bg-zinc-900 px-6 py-3">
          <input
            type="text"
            value={newTitle}
            onChange={(e) => setNewTitle(e.target.value)}
            placeholder="Notebook title..."
            className="w-64 rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-1.5 text-xs text-zinc-100 focus:border-indigo-500 focus:outline-none"
          />
          <input
            type="text"
            value={newDesc}
            onChange={(e) => setNewDesc(e.target.value)}
            placeholder="Description (optional)"
            className="flex-1 rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-1.5 text-xs text-zinc-100 focus:border-indigo-500 focus:outline-none"
          />
          <button type="submit" className="rounded-lg bg-indigo-600 px-3.5 py-1.5 text-xs font-medium text-white hover:bg-indigo-500">
            Create
          </button>
        </form>
      )}

      <div className="flex flex-1 overflow-hidden">
        {/* Column 1: Notebooks */}
        <aside className="flex w-72 flex-col border-r border-zinc-800 bg-zinc-900/40 p-3">
          <p className="mb-2 text-[11px] font-medium uppercase tracking-wider text-zinc-500">
            Notebooks ({notebooks.length})
          </p>
          <div className="flex-1 space-y-1.5 overflow-y-auto">
            {notebooks.map((nb) => (
              <div
                key={nb.id}
                className={`group flex items-center justify-between rounded-lg border px-3 py-2 text-xs ${
                  activeNotebookId === nb.id
                    ? "border-indigo-500/40 bg-zinc-900 text-zinc-100"
                    : "border-zinc-800 bg-zinc-950/50 text-zinc-400 hover:bg-zinc-900/60"
                }`}
              >
                <button
                  type="button"
                  onClick={() => void handleSelectNotebook(nb.id)}
                  className="min-w-0 flex-1 text-left"
                >
                  <p className="truncate font-medium">{nb.title}</p>
                  {nb.description && <p className="truncate text-[11px] text-zinc-500">{nb.description}</p>}
                </button>
                <button
                  type="button"
                  onClick={() => void handleDeleteNotebook(nb.id)}
                  className="ml-2 rounded p-1 text-zinc-500 opacity-0 hover:text-rose-400 group-hover:opacity-100"
                  aria-label={`Delete notebook ${nb.title}`}
                >
                  <Trash2 className="h-3.5 w-3.5" />
                </button>
              </div>
            ))}
          </div>
        </aside>

        {/* Column 2: Documents & Pipeline */}
        <section className="flex flex-1 flex-col border-r border-zinc-800 p-4 overflow-hidden">
          <div className="mb-3 flex items-center justify-between">
            <h2 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">
              Documents &amp; Ingestion Pipeline ({docs.length})
            </h2>
            <div>
              <input
                ref={fileInputRef}
                type="file"
                accept=".pdf,.docx,.xlsx,.csv,.md,.markdown,.txt,.png,.jpg,.jpeg,.webp"
                className="hidden"
                onChange={(e) => {
                  const file = e.target.files?.[0];
                  if (file) void handleUpload(file);
                  e.target.value = "";
                }}
              />
              <button
                type="button"
                disabled={isUploading || !activeNotebookId}
                onClick={() => fileInputRef.current?.click()}
                className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-indigo-500 disabled:opacity-50"
              >
                {isUploading ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Upload className="h-3.5 w-3.5" />}
                Upload File
              </button>
            </div>
          </div>

          <div className="flex-1 space-y-2 overflow-y-auto">
            {docs.map((doc) => (
              <div
                key={doc.id}
                onClick={() => {
                  setActiveDocId(doc.id);
                  setStatusMsg(null);
                  void loadChunks(doc.id);
                }}
                className={`flex cursor-pointer items-center justify-between rounded-xl border px-3.5 py-2.5 text-xs ${
                  activeDocId === doc.id
                    ? "border-indigo-500/50 bg-zinc-900"
                    : "border-zinc-800 bg-zinc-900/40 hover:bg-zinc-900/70"
                }`}
              >
                <div className="flex min-w-0 items-center gap-3">
                  <input
                    type="checkbox"
                    checked={doc.isSelected}
                    onClick={(e) => e.stopPropagation()}
                    onChange={() => void handleToggleDoc(doc)}
                    className="h-3.5 w-3.5 accent-indigo-500"
                  />
                  <FileText className="h-4 w-4 shrink-0 text-indigo-400" />
                  <div className="min-w-0">
                    <p className="truncate font-medium text-zinc-100">{doc.fileName}</p>
                    <p className="text-[11px] text-zinc-500">
                      {doc.chunkCount} chunks · {(doc.fileSizeBytes / 1024).toFixed(1)} KB
                    </p>
                  </div>
                </div>

                <div className="flex items-center gap-2">
                  <span
                    className={`rounded px-2 py-0.5 text-[11px] font-medium ${
                      doc.status === "Indexed"
                        ? "bg-emerald-500/15 text-emerald-300"
                        : doc.status === "Failed"
                          ? "bg-rose-500/15 text-rose-300"
                          : "bg-indigo-500/15 text-indigo-300"
                    }`}
                  >
                    {doc.status}
                  </span>
                  <button
                    type="button"
                    onClick={(e) => {
                      e.stopPropagation();
                      void handleDeleteDoc(doc.id);
                    }}
                    className="rounded p-1 text-zinc-500 hover:bg-zinc-800 hover:text-rose-400"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                  </button>
                </div>
              </div>
            ))}
            {docs.length === 0 && (
              <div className="rounded-xl border border-dashed border-zinc-800 p-8 text-center text-xs text-zinc-500">
                No documents in this notebook. Upload a PDF, Image, DOCX, XLSX, CSV, or MD file.
              </div>
            )}
          </div>
        </section>

        {/* Column 3: Chunks & OCR Inspector */}
        <aside className="flex w-[420px] flex-col bg-zinc-900/40 p-4 overflow-hidden">
          <h2 className="mb-3 text-xs font-semibold uppercase tracking-wider text-zinc-400">
            Chunks &amp; OCR Review ({chunks.length})
          </h2>

          {chunks.length > 0 && (
            <div className="mb-3 flex flex-wrap gap-1.5 max-h-28 overflow-y-auto">
              {chunks.map((c) => (
                <button
                  key={c.id}
                  type="button"
                  onClick={() => {
                    setActiveChunkId(c.id);
                    setEditContent(c.content);
                    setStatusMsg(null);
                  }}
                  className={`rounded-md border px-2 py-1 text-[11px] font-medium ${
                    activeChunkId === c.id
                      ? "border-indigo-500 bg-indigo-500/20 text-indigo-200"
                      : c.needsReview
                        ? "border-amber-500/40 bg-amber-500/10 text-amber-300"
                        : "border-zinc-800 bg-zinc-900 text-zinc-400"
                  }`}
                >
                  #{c.chunkIndex + 1} {c.needsReview ? "⚠ OCR" : c.isOcr ? "OCR" : ""}
                </button>
              ))}
            </div>
          )}

          {activeChunk ? (
            <div className="flex flex-1 flex-col gap-3 overflow-y-auto text-xs">
              {activeChunk.isOcr && (
                <div
                  className={`rounded-lg border px-3 py-1.5 text-[11px] font-medium ${
                    activeChunk.needsReview
                      ? "border-amber-500/40 bg-amber-500/10 text-amber-300"
                      : "border-emerald-500/30 bg-emerald-500/10 text-emerald-300"
                  }`}
                >
                  OCR · {Math.round((activeChunk.ocrConfidence ?? 1) * 100)}% Confidence ·{" "}
                  {activeChunk.needsReview ? "Needs Review" : "Reviewed"}
                </div>
              )}
              <div className="flex gap-4 text-[11px] text-zinc-400">
                {activeChunk.pageNumber && <span>Page {activeChunk.pageNumber}</span>}
                {activeChunk.sectionTitle && <span>{activeChunk.sectionTitle}</span>}
                <span>~{activeChunk.tokenEstimate} tokens</span>
              </div>
              <textarea
                rows={10}
                value={editContent}
                onChange={(e) => setEditContent(e.target.value)}
                className="flex-1 rounded-lg border border-zinc-800 bg-zinc-950 p-3 font-mono text-xs leading-relaxed text-zinc-200 focus:border-indigo-500 focus:outline-none"
              />
              {statusMsg && <p className="text-[11px] text-emerald-400">{statusMsg}</p>}
              <button
                type="button"
                disabled={isSavingChunk || !editContent.trim()}
                onClick={() => void handleSaveAndReembedChunk()}
                className="w-full rounded-lg bg-indigo-600 px-3 py-2 text-xs font-medium text-white hover:bg-indigo-500 disabled:opacity-50"
              >
                {isSavingChunk ? "Re-embedding..." : "Save & Re-embed Chunk"}
              </button>
            </div>
          ) : (
            <div className="rounded-xl border border-dashed border-zinc-800 p-6 text-center text-xs text-zinc-500">
              Select an indexed document to inspect or edit its OCR chunks.
            </div>
          )}
        </aside>
      </div>
    </div>
  );
}
