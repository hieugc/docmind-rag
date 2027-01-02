"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { ShieldAlert } from "lucide-react";
import { apiJson, apiRequest, checkEngineReadiness, jsonBody, reprocessDocument } from "../workspace/api";
import { validateUploadFiles } from "../workspace/notebookUpload";
import type { EngineStatus, IngestionStageName } from "../workspace/types";
import { useGlobalUploadQueue } from "../workspace/useGlobalUploadQueue";
import { ConfirmDialog } from "../ui/ConfirmDialog";
import { ChunkEditorPane } from "./notebooks/ChunkEditorPane";
import { DocumentQueueList } from "./notebooks/DocumentQueueList";
import { NotebookSidebar } from "./notebooks/NotebookSidebar";
import type { ManageChunkItem, ManageDocItem, ManageNotebook } from "./notebooks/types";

interface NotebooksPanelProps {
  initialNotebookId?: string;
  onNotebookChange?: (notebook: { id: string; title: string }) => void;
}

export function NotebooksPanel({ initialNotebookId, onNotebookChange }: NotebooksPanelProps = {}) {
  const [notebooks, setNotebooks] = useState<ManageNotebook[]>([]);
  const [activeNotebookId, setActiveNotebookId] = useState("");
  const [showCreateNb, setShowCreateNb] = useState(false);
  const [newTitle, setNewTitle] = useState("");
  const [newDesc, setNewDesc] = useState("");

  const [docs, setDocs] = useState<ManageDocItem[]>([]);
  const [activeDocId, setActiveDocId] = useState("");
  const notebookIdRef = useRef("");
  const docAbortRef = useRef<AbortController | null>(null);
  const initialNotebookRef = useRef(initialNotebookId);
  const onNotebookChangeRef = useRef(onNotebookChange);

  const [chunks, setChunks] = useState<ManageChunkItem[]>([]);
  const [ocrPages, setOcrPages] = useState<number[]>([]);
  const [activeChunkId, setActiveChunkId] = useState("");
  const [editContent, setEditContent] = useState("");
  const [isSavingChunk, setIsSavingChunk] = useState(false);
  const [isReOcring, setIsReOcring] = useState(false);
  const [reprocessingDocId, setReprocessingDocId] = useState<string | null>(null);
  const [stageByDoc, setStageByDoc] = useState<Record<string, IngestionStageName>>({});
  const [statusMsg, setStatusMsg] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [agentPromptDraft, setAgentPromptDraft] = useState("");
  const [savingAgentPrompt, setSavingAgentPrompt] = useState(false);
  const [showAgentPrompt, setShowAgentPrompt] = useState(false);
  const [pendingDeleteNotebook, setPendingDeleteNotebook] = useState<{ id: string; title: string } | null>(null);
  const [engineStatus, setEngineStatus] = useState<EngineStatus>();
  const fileInputRef = useRef<HTMLInputElement>(null);

  const loadChunks = useCallback(async (docId: string, signal?: AbortSignal) => {
    if (!docId) {
      setChunks([]);
      setOcrPages([]);
      setActiveChunkId("");
      setEditContent("");
      return;
    }
    const [list, pData] = await Promise.all([
      apiJson<ManageChunkItem[]>(`/api/documents/${docId}/chunks`, { signal }),
      apiJson<{ pages?: number[] }>(`/api/documents/${docId}/ocr-pages`, { signal }).catch(() => ({ pages: [] as number[] })),
    ]);
    if (signal?.aborted) return;
    setOcrPages(pData.pages ?? []);
    setChunks(list);
    if (list.length > 0) {
      const target = list.find((c) => c.needsReview) ?? list[0];
      setActiveChunkId(target.id);
      setEditContent(target.content);
    } else {
      setActiveChunkId("");
      setEditContent("");
    }
  }, []);

  const refreshDocs = useCallback(async (nbId: string, signal?: AbortSignal) => {
    if (!nbId) return;
    const list = await apiJson<ManageDocItem[]>(`/api/documents?notebookId=${nbId}`, { signal });
    if (signal?.aborted || notebookIdRef.current !== nbId) return;
    setDocs(list);
  }, []);

  const loadDocs = useCallback(async (nbId: string, signal?: AbortSignal) => {
    if (!nbId) return;
    const list = await apiJson<ManageDocItem[]>(`/api/documents?notebookId=${nbId}`, { signal });
    if (signal?.aborted) return;
    setDocs(list);
    if (list.length > 0) {
      setActiveDocId(list[0].id);
      await loadChunks(list[0].id, signal);
    } else {
      setActiveDocId("");
      await loadChunks("", signal);
    }
  }, [loadChunks]);

  useEffect(() => {
    const controller = new AbortController();
    void checkEngineReadiness().then((status) => {
      if (!controller.signal.aborted) setEngineStatus(status);
    }).catch(() => {});

    void apiJson<ManageNotebook[]>("/api/notebooks", { signal: controller.signal })
      .then(async (list) => {
        if (controller.signal.aborted) return;
        setNotebooks(list);
        if (list.length > 0) {
          const preferredId = initialNotebookRef.current;
          const target = list.find((item) => item.id === preferredId) ?? list[0];
          notebookIdRef.current = target.id;
          setActiveNotebookId(target.id);
          setAgentPromptDraft(target.agentPrompt ?? "");
          onNotebookChangeRef.current?.({ id: target.id, title: target.title });
          await loadDocs(target.id, controller.signal);
        }
      })
      .catch((e: unknown) => {
        if (!controller.signal.aborted) {
          setError(e instanceof Error ? e.message : "Failed to load notebooks");
        }
      });

    return () => {
      controller.abort();
      docAbortRef.current?.abort();
    };
  }, [loadDocs]);

  useEffect(() => {
    onNotebookChangeRef.current = onNotebookChange;
  }, [onNotebookChange]);

  useEffect(() => {
    initialNotebookRef.current = initialNotebookId;
    if (!initialNotebookId || notebooks.length === 0) return;
    if (notebookIdRef.current === initialNotebookId) return;
    const target = notebooks.find((item) => item.id === initialNotebookId);
    if (!target) return;

    let cancelled = false;
    docAbortRef.current?.abort();
    const controller = new AbortController();
    docAbortRef.current = controller;
    notebookIdRef.current = target.id;

    void Promise.resolve().then(async () => {
      if (cancelled || controller.signal.aborted) return;
      setActiveNotebookId(target.id);
      setAgentPromptDraft(target.agentPrompt ?? "");
      setStatusMsg(null);
      setError(null);
      onNotebookChangeRef.current?.({ id: target.id, title: target.title });
      await loadDocs(target.id, controller.signal);
    }).catch((e: unknown) => {
      if (!cancelled && !controller.signal.aborted) {
        setError(e instanceof Error ? e.message : "Failed to load documents");
      }
    });

    return () => {
      cancelled = true;
      controller.abort();
    };
  }, [initialNotebookId, notebooks, loadDocs]);

  const handleSelectNotebook = async (nbId: string) => {
    docAbortRef.current?.abort();
    const controller = new AbortController();
    docAbortRef.current = controller;
    notebookIdRef.current = nbId;
    setActiveNotebookId(nbId);
    setStatusMsg(null);
    setError(null);
    const matched = notebooks.find((item) => item.id === nbId);
    setAgentPromptDraft(matched?.agentPrompt ?? "");
    if (matched) onNotebookChangeRef.current?.({ id: matched.id, title: matched.title });
    try {
      await loadDocs(nbId, controller.signal);
    } catch (e) {
      if (!controller.signal.aborted) {
        setError(e instanceof Error ? e.message : "Failed to load documents");
      }
    }
  };

  const handleCreateNotebook = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newTitle.trim()) return;
    setError(null);
    try {
      const created = await apiJson<ManageNotebook>("/api/notebooks", jsonBody({
        title: newTitle.trim(),
        description: newDesc.trim() || null,
      }));
      setNotebooks((prev) => [created, ...prev]);
      setNewTitle("");
      setNewDesc("");
      setShowCreateNb(false);
      onNotebookChangeRef.current?.({ id: created.id, title: created.title });
      await handleSelectNotebook(created.id);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to create notebook");
    }
  };

  const handleDeleteNotebook = async (id: string) => {
    setError(null);
    if (activeNotebookId === id) {
      for (const item of uploadQueue) dismissQueueItem(item.id);
    }
    try {
      await apiRequest(`/api/notebooks/${id}`, { method: "DELETE" });
      const remaining = notebooks.filter((n) => n.id !== id);
      setNotebooks(remaining);
      if (activeNotebookId === id) {
        if (remaining.length > 0) await handleSelectNotebook(remaining[0].id);
        else {
          notebookIdRef.current = "";
          setActiveNotebookId("");
          setDocs([]);
          setChunks([]);
          setActiveDocId("");
        }
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to delete notebook");
    }
  };

  const handleSettledUpload = useCallback(async (settledNotebookId: string) => {
    if (notebookIdRef.current !== settledNotebookId) return;
    await refreshDocs(settledNotebookId, docAbortRef.current?.signal).catch(() => {});
  }, [refreshDocs]);

  const activeNotebookTitle = notebooks.find((item) => item.id === activeNotebookId)?.title;

  const {
    uploadQueue,
    uploadProgress,
    enqueue: enqueueManageUpload,
    dismissQueueItem,
    clearSettledQueue,
  } = useGlobalUploadQueue(activeNotebookId, handleSettledUpload, activeNotebookTitle);

  const handleUpload = async (files: File[]) => {
    if (!activeNotebookId || !files.length) return;
    setStatusMsg(null);
    const { valid, rejected } = validateUploadFiles(files);
    if (rejected.length > 0) {
      setError(rejected.map((r) => `${r.fileName}: ${r.reason}`).join(" "));
    } else {
      setError(null);
    }
    if (valid.length > 0) {
      await enqueueManageUpload(valid, activeNotebookId, activeNotebookTitle);
    }
  };

  const handleToggleDoc = async (doc: ManageDocItem) => {
    const next = !doc.isSelected;
    setError(null);
    setDocs((prev) => prev.map((d) => (d.id === doc.id ? { ...d, isSelected: next } : d)));
    try {
      await apiRequest(`/api/documents/${doc.id}/toggle?isSelected=${next}`, { method: "PATCH" });
    } catch (e) {
      setDocs((prev) => prev.map((d) => (d.id === doc.id ? { ...d, isSelected: doc.isSelected } : d)));
      setError(e instanceof Error ? e.message : "Failed to update document selection");
    }
  };

  const handleDeleteDoc = async (docId: string) => {
    setError(null);
    try {
      await apiRequest(`/api/documents/${docId}?preserveLogs=true`, { method: "DELETE" });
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
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to delete document");
    }
  };

  const handleSaveAndReembedChunk = async () => {
    if (!activeChunkId || !editContent.trim()) return;
    setIsSavingChunk(true);
    setStatusMsg(null);
    setError(null);
    try {
      const updated = await apiJson<ManageChunkItem>(`/api/chunks/${activeChunkId}`, {
        method: "PATCH",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ content: editContent.trim(), markReviewed: true }),
      });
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
      const data = await apiJson<{ confidence: number; chunks: ManageChunkItem[] }>(
        `/api/documents/${activeDocId}/pages/${pageNumber}/re-ocr`,
        { method: "POST" },
      );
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
    const pollController = new AbortController();
    const pollNow = () => {
      if (notebookIdRef.current !== activeNotebookId || (typeof document !== "undefined" && document.hidden)) return;
      void apiJson<ManageDocItem[]>(`/api/documents?notebookId=${activeNotebookId}`, { signal: pollController.signal })
        .then((list) => {
          if (!pollController.signal.aborted && notebookIdRef.current === activeNotebookId) {
            setDocs(list);
          }
        })
        .catch(() => {});
    };
    const timer = window.setInterval(pollNow, 3000);
    const onVisibility = () => { if (!document.hidden) pollNow(); };
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      pollController.abort();
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [hasRunningJobs, activeNotebookId]);

  const handleReprocessDoc = async (doc: ManageDocItem) => {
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

  const handleSaveAgentPrompt = async () => {
    if (!activeNotebookId) return;
    setSavingAgentPrompt(true);
    setError(null);
    setStatusMsg(null);
    try {
      const updated = await apiJson<{ id: string; agentPrompt?: string | null; agentPromptHash?: string | null }>(
        `/api/notebooks/${activeNotebookId}/agent-prompt`,
        {
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ agentPrompt: agentPromptDraft.trim() || null }),
        },
      );
      setNotebooks((prev) =>
        prev.map((nb) =>
          nb.id === updated.id
            ? { ...nb, agentPrompt: updated.agentPrompt ?? null, agentPromptHash: updated.agentPromptHash ?? null }
            : nb,
        ),
      );
      setAgentPromptDraft(updated.agentPrompt ?? "");
      setStatusMsg("Saved notebook agent prompt.");
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to save agent prompt");
    } finally {
      setSavingAgentPrompt(false);
    }
  };

  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col">
      {engineStatus && !engineStatus.ready && engineStatus.code === "OCR_ENGINE_UNAVAILABLE" && (
        <div role="alert" className="flex flex-wrap items-center gap-2 border-b border-rose-500/40 bg-rose-500/10 px-4 py-2 text-xs text-tone-rose">
          <ShieldAlert className="size-4 shrink-0" />
          <span className="min-w-0 flex-1 break-words">
            <strong>OCR_ENGINE_UNAVAILABLE:</strong> Vision OCR Engine unavailable — configure AI Provider and <code className="font-mono">pdftoppm</code> (plus <code className="font-mono">doclayout_yolo.onnx</code> when running <code className="font-mono">layout_v1</code>) before uploading PDFs.
            {engineStatus.error ? ` (${engineStatus.error})` : ""}
          </span>
        </div>
      )}
      {error && (
        <div role="alert" className="border-b border-rose-500/35 bg-rose-500/10 px-4 py-2 text-xs text-tone-rose">{error}</div>
      )}
      {activeNotebookId && (
        <div className="border-b border-ws-line bg-ws-card px-4 py-2">
          <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
            <span className="text-ws-muted">
              Notebook Agent Prompt (Tier-2 subordinate persona — cannot override platform guardrails)
            </span>
            <button
              type="button"
              onClick={() => setShowAgentPrompt((v) => !v)}
              aria-expanded={showAgentPrompt}
              className="dm-button h-7 px-2.5 text-xs"
            >
              {showAgentPrompt ? "Hide Prompt" : "Edit Agent Prompt"}
            </button>
          </div>
          {showAgentPrompt && (
            <div className="mt-2 flex flex-col gap-2">
              <textarea
                rows={3}
                maxLength={4000}
                aria-label="Notebook agent prompt"
                value={agentPromptDraft}
                onChange={(e) => setAgentPromptDraft(e.target.value)}
                placeholder="e.g. Answer concisely in Vietnamese with bulleted summaries for internal support staff."
                className="dm-field w-full resize-y p-2 font-mono text-xs"
              />
              <div className="flex items-center justify-between gap-2 text-[11px] text-ws-muted">
                <span>{agentPromptDraft.length} / 4000 chars</span>
                <button
                  type="button"
                  disabled={savingAgentPrompt}
                  onClick={() => void handleSaveAgentPrompt()}
                  className="dm-button dm-primary h-7 px-3 text-xs"
                >
                  {savingAgentPrompt ? "Saving…" : "Save Prompt"}
                </button>
              </div>
            </div>
          )}
        </div>
      )}

      {showCreateNb && (
        <form onSubmit={(e) => void handleCreateNotebook(e)} className="flex flex-wrap gap-2 border-b border-ws-line bg-ws-card px-4 py-3">
          <input type="text" value={newTitle} onChange={(e) => setNewTitle(e.target.value)} placeholder="Notebook title…" aria-label="Notebook title" className="dm-field w-full sm:w-56" />
          <input type="text" value={newDesc} onChange={(e) => setNewDesc(e.target.value)} placeholder="Description (optional)" aria-label="Notebook description" className="dm-field w-full sm:flex-1" />
          <button type="submit" className="dm-button dm-primary">Create</button>
        </form>
      )}

      <div className="grid min-h-0 min-w-0 flex-1 grid-cols-1 lg:grid-cols-[13rem_minmax(0,1fr)_17rem] xl:grid-cols-[15rem_minmax(0,1fr)_21rem]">
        <NotebookSidebar
          notebooks={notebooks}
          activeNotebookId={activeNotebookId}
          showCreateNb={showCreateNb}
          onToggleCreate={() => setShowCreateNb((value) => !value)}
          onSelectNotebook={(id) => void handleSelectNotebook(id)}
          onDeleteNotebook={(id) => {
            const target = notebooks.find((n) => n.id === id);
            setPendingDeleteNotebook({ id, title: target?.title || "this notebook" });
          }}
        />

        <DocumentQueueList
          notebookTitle={notebooks.find((nb) => nb.id === activeNotebookId)?.title}
          activeNotebookId={activeNotebookId}
          docs={docs}
          activeDocId={activeDocId}
          uploadQueue={uploadQueue}
          uploadProgress={uploadProgress}
          queueBusy={queueBusy}
          reprocessingDocId={reprocessingDocId}
          fileInputRef={fileInputRef}
          onUploadFiles={(files) => void handleUpload(files)}
          onClearSettled={clearSettledQueue}
          onDismissQueueItem={dismissQueueItem}
          onSelectDoc={(id) => {
            setActiveDocId(id);
            setStatusMsg(null);
            void loadChunks(id);
          }}
          onToggleDoc={(doc) => void handleToggleDoc(doc)}
          onReprocessDoc={(doc) => void handleReprocessDoc(doc)}
          onDeleteDoc={(id) => void handleDeleteDoc(id)}
        />

        <ChunkEditorPane
          activeDoc={activeDoc}
          chunks={chunks}
          activeChunkId={activeChunkId}
          activeChunk={activeChunk}
          editContent={editContent}
          canReOcrActivePage={canReOcrActivePage}
          stageSelected={activeDoc ? (stageByDoc[activeDoc.id] ?? "auto") : "auto"}
          reprocessingDocId={reprocessingDocId}
          isSavingChunk={isSavingChunk}
          isReOcring={isReOcring}
          statusMsg={statusMsg}
          onStageChange={(docId, stage) => setStageByDoc((prev) => ({ ...prev, [docId]: stage }))}
          onReprocessDoc={(doc) => void handleReprocessDoc(doc)}
          onSelectChunk={(chunk) => {
            setActiveChunkId(chunk.id);
            setEditContent(chunk.content);
            setStatusMsg(null);
          }}
          onEditContent={setEditContent}
          onSaveAndReembed={() => void handleSaveAndReembedChunk()}
          onReOcrPage={(page) => void handleReOcrPage(page)}
        />
      </div>

      <ConfirmDialog
        open={pendingDeleteNotebook !== null}
        title="Delete notebook?"
        description={`Delete "${pendingDeleteNotebook?.title ?? ""}" and remove its workspace documents? This cannot be undone.`}
        confirmLabel="Delete notebook"
        onCancel={() => setPendingDeleteNotebook(null)}
        onConfirm={() => {
          const targetId = pendingDeleteNotebook?.id;
          setPendingDeleteNotebook(null);
          if (targetId) void handleDeleteNotebook(targetId);
        }}
      />
    </div>
  );
}
