"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import Link from "next/link";
import { FileText, FolderPlus, Loader2, RefreshCw, RotateCcw, ScanSearch, ShieldAlert, Trash2, Upload, X } from "lucide-react";

import { API_URL, checkEngineReadiness, reprocessDocument } from "../workspace/api";
import type { EngineStatus, IngestionStageName, PdfStageSummary, UploadQueueItem } from "../workspace/types";
import { createNotebookUploadController } from "../workspace/notebookUpload";
import { formatUploadQueueHeader, type UploadQueueController } from "../workspace/uploadQueue";
import { PipelineStagePills, REPROCESS_STAGE_OPTIONS } from "./PipelineStagePills";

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
  jobId?: string | null;
  jobStatus?: string | null;
  processedPages?: number | null;
  totalPages?: number | null;
  startStage?: string | null;
  currentStage?: string | null;
  stages?: PdfStageSummary | null;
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

export function NotebooksPanel() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [activeNotebookId, setActiveNotebookId] = useState("");
  const [showCreateNb, setShowCreateNb] = useState(false);
  const [newTitle, setNewTitle] = useState("");
  const [newDesc, setNewDesc] = useState("");

  const [docs, setDocs] = useState<DocItem[]>([]);
  const [activeDocId, setActiveDocId] = useState("");
  const uploadController = useRef<UploadQueueController | null>(null);
  const notebookIdRef = useRef("");
  const [uploadQueue, setUploadQueue] = useState<UploadQueueItem[]>([]);
  const [uploadProgress, setUploadProgress] = useState("");

  const [chunks, setChunks] = useState<ChunkItem[]>([]);
  const [ocrPages, setOcrPages] = useState<number[]>([]);
  const [activeChunkId, setActiveChunkId] = useState("");
  const [editContent, setEditContent] = useState("");
  const [isSavingChunk, setIsSavingChunk] = useState(false);
  const [isReOcring, setIsReOcring] = useState(false);
  const [reprocessingDocId, setReprocessingDocId] = useState<string | null>(null);
  const [stageByDoc, setStageByDoc] = useState<Record<string, IngestionStageName>>({});
  const [statusMsg, setStatusMsg] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [engineStatus, setEngineStatus] = useState<EngineStatus>();
  const fileInputRef = useRef<HTMLInputElement>(null);

  const loadChunks = useCallback(async (docId: string) => {
    if (!docId) {
      setChunks([]);
      setOcrPages([]);
      setActiveChunkId("");
      setEditContent("");
      return;
    }
    const [res, pagesRes] = await Promise.all([
      fetch(`${API_URL}/api/documents/${docId}/chunks`, { credentials: "include" }),
      fetch(`${API_URL}/api/documents/${docId}/ocr-pages`, { credentials: "include" }),
    ]);
    if (pagesRes.ok) {
      const pData: { pages?: number[] } = await pagesRes.json();
      setOcrPages(pData.pages ?? []);
    } else {
      setOcrPages([]);
    }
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
    void checkEngineReadiness().then((status) => {
      if (active) setEngineStatus(status);
    }).catch(() => {});
    fetch(`${API_URL}/api/notebooks`, { credentials: "include" })
      .then(async (res) => {
        if (!active || !res.ok) return;
        const list: Notebook[] = await res.json();
        setNotebooks(list);
        if (list.length > 0) {
          notebookIdRef.current = list[0].id;
          setActiveNotebookId(list[0].id);
          const dRes = await fetch(`${API_URL}/api/documents?notebookId=${list[0].id}`, { credentials: "include" });
          if (active && dRes.ok) {
            const docList: DocItem[] = await dRes.json();
            setDocs(docList);
            if (docList.length > 0) {
              setActiveDocId(docList[0].id);
              const [cRes, pRes] = await Promise.all([
                fetch(`${API_URL}/api/documents/${docList[0].id}/chunks`, { credentials: "include" }),
                fetch(`${API_URL}/api/documents/${docList[0].id}/ocr-pages`, { credentials: "include" }),
              ]);
              if (active && pRes.ok) {
                const pData: { pages?: number[] } = await pRes.json();
                setOcrPages(pData.pages ?? []);
              }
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
      uploadController.current?.dispose();
      uploadController.current = null;
    };
  }, []);

  const handleSelectNotebook = async (nbId: string) => {
    uploadController.current?.dispose();
    uploadController.current = null;
    notebookIdRef.current = nbId;
    setUploadQueue([]);
    setUploadProgress("");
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

  const handleUpload = async (files: File[]) => {
    if (!activeNotebookId || !files.length) return;
    setError(null);
    setStatusMsg(null);
    const targetNotebookId = activeNotebookId;

    if (!uploadController.current) {
      uploadController.current = createNotebookUploadController({
        onChange: (items) => {
          if (notebookIdRef.current !== targetNotebookId) return;
          setUploadQueue(items);
          const active = items.find((item) => item.status === "processing" || item.status === "uploading");
          setUploadProgress(active ? `${active.fileName}: ${active.detail}` : "");
        },
        onFileSettled: async () => {
          if (notebookIdRef.current !== targetNotebookId) return;
          await loadDocs(targetNotebookId).catch(() => {});
        },
      });
    }

    await uploadController.current.enqueue(files, targetNotebookId);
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

  const handleReOcrPage = async (pageNumber: number) => {
    if (!activeDocId) return;
    setIsReOcring(true);
    setStatusMsg(null);
    setError(null);
    try {
      const res = await fetch(`${API_URL}/api/documents/${activeDocId}/pages/${pageNumber}/re-ocr`, {
        method: "POST",
        credentials: "include",
      });
      if (!res.ok) {
        const errJson = await res.json().catch(() => ({}));
        throw new Error(errJson.error ?? "Failed to Re-OCR page");
      }
      const data: { confidence: number; chunks: ChunkItem[] } = await res.json();
      await loadChunks(activeDocId);
      if (data.chunks.length > 0) {
        setActiveChunkId(data.chunks[0].id);
        setEditContent(data.chunks[0].content);
      }
      setStatusMsg(`Re-OCR Page ${pageNumber} completed (${Math.round(data.confidence * 100)}% confidence).`);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to Re-OCR page");
    } finally {
      setIsReOcring(false);
    }
  };

  const activeDoc = docs.find((d) => d.id === activeDocId) ?? null;
  const activeChunk = chunks.find((c) => c.id === activeChunkId) ?? null;
  const canReOcrActivePage = activeChunk?.pageNumber != null && ocrPages.includes(activeChunk.pageNumber);
  const queueBusy = uploadQueue.some((item) => item.status === "queued" || item.status === "uploading" || item.status === "processing");
  const hasRunningJobs = docs.some(
    (doc) => doc.status === "Processing" || doc.jobStatus === "Queued" || doc.jobStatus === "Processing",
  );

  useEffect(() => {
    if (!hasRunningJobs || !activeNotebookId) return;
    const timer = window.setInterval(() => {
      if (notebookIdRef.current !== activeNotebookId) return;
      void fetch(`${API_URL}/api/documents?notebookId=${activeNotebookId}`, { credentials: "include" })
        .then(async (res) => {
          if (res.ok && notebookIdRef.current === activeNotebookId) {
            const list: DocItem[] = await res.json();
            setDocs(list);
          }
        })
        .catch(() => {});
    }, 3000);
    return () => window.clearInterval(timer);
  }, [hasRunningJobs, activeNotebookId]);

  const handleReprocessDoc = async (doc: DocItem) => {
    const selectedStage = stageByDoc[doc.id] ?? "auto";
    setReprocessingDocId(doc.id);
    setError(null);
    setStatusMsg(null);
    try {
      const queued = await reprocessDocument(doc.id, selectedStage);
      setStatusMsg(`Queued ${doc.fileName} v${queued.version} (${selectedStage}).`);
      await loadDocs(doc.notebookId);
      setActiveDocId(queued.id);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to reprocess document");
    } finally {
      setReprocessingDocId(null);
    }
  };

  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col">
      {engineStatus && !engineStatus.ready && engineStatus.code === "OCR_ENGINE_UNAVAILABLE" && (
        <div role="alert" className="flex flex-wrap items-center gap-2 border-b border-rose-500/40 bg-rose-500/10 px-4 py-2 text-xs text-rose-300">
          <ShieldAlert className="size-4 shrink-0" />
          <span className="min-w-0 flex-1 break-words">
            <strong>OCR_ENGINE_UNAVAILABLE:</strong> Vision OCR Engine unavailable — configure AI Provider, <code className="font-mono">doclayout_yolo.onnx</code>, and <code className="font-mono">pdftoppm</code> before uploading PDFs.
            {engineStatus.error ? ` (${engineStatus.error})` : ""}
          </span>
        </div>
      )}
      {error && (
        <div role="alert" className="border-b border-rose-500/30 bg-rose-500/10 px-4 py-2 text-xs text-rose-300">{error}</div>
      )}

      {showCreateNb && (
        <form onSubmit={(e) => void handleCreateNotebook(e)} className="flex flex-wrap gap-2 border-b border-zinc-800 bg-panel px-4 py-3">
          <input type="text" value={newTitle} onChange={(e) => setNewTitle(e.target.value)} placeholder="Notebook title…" aria-label="Notebook title" className="dm-field w-full sm:w-56" />
          <input type="text" value={newDesc} onChange={(e) => setNewDesc(e.target.value)} placeholder="Description (optional)" aria-label="Notebook description" className="dm-field w-full sm:flex-1" />
          <button type="submit" className="dm-button dm-primary">Create</button>
        </form>
      )}

      <div className="grid min-h-0 min-w-0 flex-1 grid-cols-1 lg:grid-cols-[13rem_minmax(0,1fr)_17rem] xl:grid-cols-[15rem_minmax(0,1fr)_21rem]">
        <aside aria-label="Notebooks" className="min-w-0 border-b border-zinc-800 bg-panel-low p-4 lg:overflow-y-auto lg:border-r lg:border-b-0">
          <div className="mb-3 flex items-center justify-between gap-2">
            <h2 className="text-sm font-semibold">Notebooks <span className="ml-1 text-xs font-normal text-zinc-400">{notebooks.length}</span></h2>
            <button type="button" onClick={() => setShowCreateNb((value) => !value)} aria-expanded={showCreateNb} className="dm-button px-2">
              <FolderPlus className="size-3.5" /> New
            </button>
          </div>
          <div className="grid grid-cols-2 gap-2 lg:grid-cols-1">
            {notebooks.map((nb) => (
              <div key={nb.id} className={`flex min-w-0 items-start gap-1 rounded-md border px-2.5 py-2 text-xs ${activeNotebookId === nb.id ? "border-indigo-500/45 bg-panel text-zinc-100" : "border-zinc-800 bg-zinc-950/60 text-zinc-300"}`}>
                <button type="button" aria-pressed={activeNotebookId === nb.id} onClick={() => void handleSelectNotebook(nb.id)} className="min-w-0 flex-1 text-left">
                  <span className="block truncate font-medium" title={nb.title}>{nb.title}</span>
                  {nb.description && <span className="mt-1 line-clamp-2 block text-[11px] text-zinc-400">{nb.description}</span>}
                </button>
                <button type="button" onClick={() => void handleDeleteNotebook(nb.id)} className="dm-icon size-7 hover:text-rose-400" aria-label={`Delete notebook ${nb.title}`}>
                  <Trash2 className="size-3.5" />
                </button>
              </div>
            ))}
          </div>
        </aside>

        <section className="min-w-0 border-b border-zinc-800 p-4 sm:p-5 lg:overflow-y-auto lg:border-r lg:border-b-0">
          <header className="mb-4 flex flex-wrap items-start justify-between gap-2">
            <div className="min-w-0">
              <h2 className="text-lg font-semibold tracking-tight">Documents &amp; Ingestion Pipeline</h2>
              <p className="mt-1 break-words text-xs text-zinc-400">{notebooks.find((nb) => nb.id === activeNotebookId)?.title ?? "Select a notebook"}</p>
            </div>
            <div>
              <input
                ref={fileInputRef}
                type="file"
                multiple
                accept=".pdf,.docx,.xlsx,.csv,.md,.markdown,.txt,.png,.jpg,.jpeg,.webp"
                className="hidden"
                onChange={(e) => {
                  const selected = Array.from(e.target.files ?? []);
                  if (selected.length) void handleUpload(selected);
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
            <div aria-label="Notebook upload queue" className="mb-4 rounded-lg border border-zinc-800 bg-panel-low p-3 text-xs">
              <div className="mb-2 flex items-center justify-between gap-2">
                <span className="font-medium text-zinc-200 tabular-nums">{formatUploadQueueHeader(uploadQueue)}</span>
                {uploadQueue.some((q) => q.status === "ready" || q.status === "failed") && (
                  <button
                    type="button"
                    onClick={() => uploadController.current?.clearSettled()}
                    className="text-[11px] text-indigo-300 hover:text-indigo-200"
                  >
                    Clear finished
                  </button>
                )}
              </div>
              <div className="max-h-36 space-y-1.5 overflow-y-auto">
                {uploadQueue.map((item) => {
                  const canRemove = item.status === "queued" || item.status === "ready" || item.status === "failed";
                  return (
                    <div key={item.id} className={`flex items-center justify-between gap-2 rounded border px-2.5 py-1.5 ${item.status === "failed" ? "border-rose-500/40 bg-rose-500/10" : "border-zinc-800 bg-zinc-950/70"}`}>
                      <div className="min-w-0 flex-1">
                        <p className="truncate font-mono text-[11px] text-zinc-100">{item.fileName}</p>
                        <p className={`truncate text-[11px] ${item.status === "failed" ? "text-rose-300" : "text-zinc-400"}`}>{item.detail}</p>
                      </div>
                      <div className="flex shrink-0 items-center gap-1.5">
                        <span className={`rounded px-1.5 py-0.5 text-[10px] font-medium ${item.status === "ready" ? "bg-emerald-500/15 text-emerald-300" : item.status === "failed" ? "bg-rose-500/15 text-rose-300" : item.status === "queued" ? "bg-zinc-800 text-zinc-400" : "bg-indigo-500/15 text-indigo-200"}`}>
                          {item.status === "ready" ? "Ready" : item.status === "failed" ? "Failed" : item.status === "uploading" ? "Uploading" : item.status === "queued" ? "Queued" : "Processing"}
                        </span>
                        {canRemove && (
                          <button
                            type="button"
                            aria-label={item.status === "queued" ? `Cancel ${item.fileName}` : `Dismiss ${item.fileName}`}
                            onClick={() => uploadController.current?.dismissOrCancel(item.id)}
                            className="text-zinc-500 hover:text-zinc-200"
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
                <thead className="border-b border-zinc-800 bg-panel-low text-zinc-400">
                  <tr>
                    <th scope="col" className="p-3 font-medium">Filename</th>
                    <th scope="col" className="px-2 font-medium">Chunks</th>
                    <th scope="col" className="px-2 font-medium">Status</th>
                    <th scope="col" className="px-2 font-medium">Active</th>
                    <th scope="col" className="px-2 font-medium">Inspect</th>
                    <th scope="col" aria-label="Delete" className="px-2 font-medium" />
                  </tr>
                </thead>
                <tbody className="divide-y divide-zinc-800">
                  {docs.map((doc) => (
                    <tr key={doc.id} className={activeDocId === doc.id ? "bg-indigo-500/10" : "hover:bg-panel-high"}>
                      <td className="px-3 py-2">
                        <button
                          type="button"
                          aria-pressed={activeDocId === doc.id}
                          onClick={() => {
                            setActiveDocId(doc.id);
                            setStatusMsg(null);
                            void loadChunks(doc.id);
                          }}
                          className="flex w-full min-w-0 items-start gap-2 text-left"
                        >
                          <FileText className="mt-0.5 size-4 shrink-0 text-indigo-300" />
                          <span className="min-w-0">
                            <span className="block max-w-[16rem] truncate font-medium text-zinc-100" title={doc.fileName}>{doc.fileName}</span>
                            <span className="mt-0.5 block text-[11px] text-zinc-400">{(doc.fileSizeBytes / 1024).toFixed(1)} KB</span>
                            {doc.status === "Failed" && doc.errorMessage && (
                              <span className="mt-1 block max-w-[16rem] break-words text-[11px] text-rose-400">{doc.errorMessage}</span>
                            )}
                          </span>
                        </button>
                      </td>
                      <td className="px-2 tabular-nums text-zinc-300">{doc.chunkCount}</td>
                      <td className="px-2 py-2">
                        <div className="flex flex-col gap-1">
                          <span className={`inline-flex w-fit rounded px-2 py-0.5 text-[11px] font-medium ${doc.status === "Indexed" ? "bg-emerald-500/15 text-emerald-300" : doc.status === "Failed" ? "bg-rose-500/15 text-rose-300" : "bg-indigo-500/15 text-indigo-200"}`}>
                            {doc.status}
                          </span>
                          {doc.fileName.toLowerCase().endsWith(".pdf") && <PipelineStagePills stages={doc.stages} />}
                        </div>
                      </td>
                      <td className="px-2">
                        <input type="checkbox" checked={doc.isSelected} onChange={() => void handleToggleDoc(doc)} aria-label={`Use ${doc.fileName} as a source`} className="size-4 accent-indigo-500" />
                      </td>
                      <td className="px-2">
                        <div className="flex items-center gap-1">
                          <Link
                            href={`/manage?tab=ocr&documentId=${doc.id}&page=1`}
                            aria-label={`Inspect OCR layout for ${doc.fileName}`}
                            className="dm-icon size-7 text-indigo-300 hover:text-indigo-200"
                          >
                            <ScanSearch className="size-3.5" />
                          </Link>
                          {doc.status === "Failed" && (
                            <button
                              type="button"
                              disabled={reprocessingDocId !== null}
                              onClick={() => void handleReprocessDoc(doc)}
                              aria-label={`Resume ${doc.fileName}`}
                              title="Resume from saved stages"
                              className="dm-icon size-7 text-amber-300 hover:text-amber-200"
                            >
                              <RotateCcw className={`size-3.5 ${reprocessingDocId === doc.id ? "animate-spin" : ""}`} />
                            </button>
                          )}
                        </div>
                      </td>
                      <td className="px-2">
                        <button type="button" onClick={() => void handleDeleteDoc(doc.id)} aria-label={`Delete ${doc.fileName}`} className="dm-icon size-7 hover:text-rose-400">
                          <Trash2 className="size-3.5" />
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          ) : (
            <p className="rounded-lg border border-dashed border-zinc-800 p-8 text-center text-sm text-zinc-400">
              No documents in this notebook. Upload a PDF, image, DOCX, XLSX, CSV, or text file.
            </p>
          )}
        </section>

        <aside aria-label="Chunks and OCR inspector" className="flex min-w-0 flex-col bg-panel-low p-4 lg:overflow-y-auto">
          <h2 className="flex items-center gap-2 text-sm font-semibold"><FileText className="size-4 text-indigo-300" /> Chunks &amp; OCR Inspector</h2>
          {activeDoc && (
            <div className="mt-1.5 flex flex-col gap-2 border-b border-zinc-800 pb-3">
              <p className="break-words text-xs text-zinc-400">{activeDoc.fileName}</p>
              {activeDoc.fileName.toLowerCase().endsWith(".pdf") && (
                <>
                  <PipelineStagePills stages={activeDoc.stages} showTitles />
                  {activeDoc.status !== "Processing" && (
                    <div className="flex flex-wrap items-center gap-1.5">
                      <select
                        aria-label={`Reprocess stage for ${activeDoc.fileName}`}
                        value={stageByDoc[activeDoc.id] ?? "auto"}
                        onChange={(e) =>
                          setStageByDoc((prev) => ({
                            ...prev,
                            [activeDoc.id]: e.target.value as IngestionStageName,
                          }))
                        }
                        className="dm-field h-8 min-w-0 flex-1 !py-0 text-[11px]"
                      >
                        {REPROCESS_STAGE_OPTIONS.map((opt) => (
                          <option key={opt.value} value={opt.value}>
                            {opt.label}
                          </option>
                        ))}
                      </select>
                      <button
                        type="button"
                        disabled={reprocessingDocId !== null}
                        onClick={() => void handleReprocessDoc(activeDoc)}
                        className="dm-button h-8 px-2.5 text-[11px]"
                      >
                        <RotateCcw className={`size-3.5 ${reprocessingDocId === activeDoc.id ? "animate-spin" : ""}`} />
                        {activeDoc.status === "Failed" ? "Resume" : "Reprocess"}
                      </button>
                    </div>
                  )}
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
                  onClick={() => {
                    setActiveChunkId(chunk.id);
                    setEditContent(chunk.content);
                    setStatusMsg(null);
                  }}
                  className={`dm-button min-h-7 px-2 text-[11px] ${activeChunkId === chunk.id ? "border-indigo-500/60 bg-indigo-500/15 text-indigo-200" : chunk.needsReview ? "border-amber-500/30 text-amber-300" : ""}`}
                >
                  #{chunk.chunkIndex + 1} {chunk.needsReview || chunk.isOcr ? "OCR" : ""}
                </button>
              ))}
            </div>
          )}

          {activeChunk ? (
            <div className="flex flex-1 flex-col gap-3 text-xs">
              {activeChunk.isOcr && (
                <p className={`rounded-md border px-2.5 py-1.5 font-medium ${activeChunk.needsReview ? "border-amber-500/30 bg-amber-500/10 text-amber-200" : "border-emerald-500/30 bg-emerald-500/10 text-emerald-200"}`}>
                  OCR{activeChunk.ocrConfidence == null ? "" : ` · ${Math.round(activeChunk.ocrConfidence * 100)}% confidence`} · {activeChunk.needsReview ? "Needs review" : "Reviewed"}
                </p>
              )}
              <div className="flex flex-wrap gap-x-3 gap-y-1 text-[11px] text-zinc-400">
                {activeChunk.pageNumber && <span>Page {activeChunk.pageNumber}</span>}
                {activeChunk.sectionTitle && <span className="break-words">{activeChunk.sectionTitle}</span>}
                <span className="tabular-nums">~{activeChunk.tokenEstimate} tokens</span>
              </div>
              <label className="flex flex-1 flex-col gap-2 text-zinc-300">
                Chunk text
                <textarea rows={10} value={editContent} onChange={(e) => setEditContent(e.target.value)} className="dm-field min-h-32 flex-1 resize-y p-3 font-mono text-xs leading-relaxed" />
              </label>
              {statusMsg && <p role="status" className="text-xs text-emerald-300">{statusMsg}</p>}
              <div className="flex flex-wrap gap-2">
                <button type="button" disabled={isSavingChunk || isReOcring || !editContent.trim()} onClick={() => void handleSaveAndReembedChunk()} className="dm-button dm-primary grow">
                  {isSavingChunk ? "Re-embedding..." : "Save & Re-embed Chunk"}
                </button>
                {canReOcrActivePage && activeChunk.pageNumber && (
                  <button type="button" disabled={isReOcring || isSavingChunk} onClick={() => void handleReOcrPage(activeChunk.pageNumber!)} className="dm-button grow border-amber-500/40 bg-amber-500/10 text-amber-200">
                    <RefreshCw className={`size-3.5 ${isReOcring ? "animate-spin" : ""}`} />
                    {isReOcring ? "Re-OCR..." : `Re-OCR Page ${activeChunk.pageNumber}`}
                  </button>
                )}
              </div>
            </div>
          ) : activeDoc?.status === "Failed" ? (
            <div role="alert" className="mt-4 rounded-lg border border-rose-500/30 bg-rose-500/10 p-3 text-xs text-rose-200">
              <div className="flex items-center justify-between gap-2 font-medium text-rose-300">
                <span className="truncate">{activeDoc.fileName}</span>
                <span className="shrink-0 tabular-nums">0 chunks</span>
              </div>
              <p className="mt-1.5 break-words leading-relaxed">
                {activeDoc.errorMessage || "Document ingestion failed."}
              </p>
              <div className="mt-3 flex flex-wrap items-center gap-1.5">
                <select
                  aria-label={`Inspector reprocess stage for ${activeDoc.fileName}`}
                  value={stageByDoc[activeDoc.id] ?? "auto"}
                  onChange={(e) =>
                    setStageByDoc((prev) => ({
                      ...prev,
                      [activeDoc.id]: e.target.value as IngestionStageName,
                    }))
                  }
                  className="dm-field h-8 min-w-0 flex-1 !py-0 text-[11px]"
                >
                  {REPROCESS_STAGE_OPTIONS.map((opt) => (
                    <option key={opt.value} value={opt.value}>
                      {opt.label}
                    </option>
                  ))}
                </select>
                <button
                  type="button"
                  disabled={reprocessingDocId !== null}
                  onClick={() => void handleReprocessDoc(activeDoc)}
                  className="dm-button dm-primary h-8 px-3 text-[11px]"
                >
                  <RotateCcw className={`size-3.5 ${reprocessingDocId === activeDoc.id ? "animate-spin" : ""}`} />
                  Resume
                </button>
              </div>
            </div>
          ) : (
            <p className="mt-4 rounded-lg border border-dashed border-zinc-800 p-4 text-center text-xs text-zinc-400">
              Select an indexed document to inspect or edit its OCR chunks.
            </p>
          )}
        </aside>
      </div>
    </div>
  );
}
