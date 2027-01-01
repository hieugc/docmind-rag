"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { apiJson, apiRequest, checkEngineReadiness, dismissWorkspaceDocument, failureFrom, formatCitation, jsonBody, messagesAfterChatError } from "./api";
import { readChatStream, type ChatEvent } from "./chatStream";
import { validateUploadFiles } from "./notebookUpload";
import {
  readSavedWorkspaceState,
  resolveRestoredSessionId,
  writeSavedWorkspaceState,
} from "./sessionRestore";
import type { ChatSession, Citation, EngineStatus, Message, Notebook, Quota, RetrievalMode, SourceDocument, SourceScope, WorkspaceFailure } from "./types";
import { useGlobalUploadQueue } from "./useGlobalUploadQueue";
import { globalUploadStore } from "./uploadQueueStore";

export function useWorkspace() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [notebookId, setNotebookId] = useState("");
  const [sessionId, setSessionId] = useState("");
  const [sessions, setSessions] = useState<ChatSession[]>([]);
  const [docs, setDocs] = useState<SourceDocument[]>([]);
  const [messages, setMessages] = useState<Message[]>([]);
  const [quota, setQuota] = useState<Quota>();
  const [engineStatus, setEngineStatus] = useState<EngineStatus>();
  const [failure, setFailure] = useState<WorkspaceFailure>();
  const [busy, setBusy] = useState<"upload" | "chat" | null>(null);
  const [loading, setLoading] = useState(true);
  const [retrievalMode, setRetrievalMode] = useState<RetrievalMode>("Fast");
  const notebookRef = useRef("");
  const tenantIdRef = useRef<string | null>(null);
  const sessionRequests = useRef<AbortController | null>(null);
  const scopeRequests = useRef<AbortController | null>(null);
  const stream = useRef<AbortController | null>(null);

  const report = useCallback((error: unknown) => {
    if (error instanceof DOMException && error.name === "AbortError") return;
    setFailure(failureFrom(error));
  }, []);

  const refreshQuota = useCallback(async () => {
    try {
      const nextQuota = (await apiJson<{ quota: Quota }>("/api/auth/me")).quota;
      tenantIdRef.current = nextQuota.tenantId ?? null;
      setQuota(nextQuota);
      return nextQuota;
    } catch {
      // Keep the last known quota when a refresh is unavailable.
      return undefined;
    }
  }, []);

  const reload = useCallback(async (id: string, signal?: AbortSignal) => {
    const [documents, chats] = await Promise.all([
      apiJson<SourceDocument[]>(`/api/documents?notebookId=${id}`, { signal }),
      apiJson<ChatSession[]>(`/api/notebooks/${id}/sessions`, { signal }),
    ]);
    if (notebookRef.current !== id || signal?.aborted) return null;
    setDocs(documents);
    setSessions(chats);
    return { documents, chats };
  }, []);

  const hasRunningJobs = docs.some(
    (doc) => doc.status === "Processing" || doc.jobStatus === "Queued" || doc.jobStatus === "Processing",
  );

  useEffect(() => {
    if (!hasRunningJobs || !notebookId) return;
    const pollNow = () => {
      if (notebookRef.current !== notebookId || (typeof document !== "undefined" && document.hidden)) return;
      void apiJson<SourceDocument[]>(`/api/documents?notebookId=${notebookId}`, {
        signal: scopeRequests.current?.signal,
      }).then((documents) => {
        if (notebookRef.current !== notebookId) return;
        setDocs(documents);
        if (!documents.some((d) => d.status === "Processing" || d.jobStatus === "Queued" || d.jobStatus === "Processing")) {
          void refreshQuota();
        }
      }).catch(() => {});
    };
    const timer = window.setInterval(pollNow, 3000);
    const onVisibility = () => { if (!document.hidden) pollNow(); };
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [hasRunningJobs, notebookId, refreshQuota]);

  const selectNotebook = useCallback(async (id: string, options?: { restoreSession?: boolean; tenantId?: string | null }) => {
    scopeRequests.current?.abort();
    sessionRequests.current?.abort();
    stream.current?.abort();
    stream.current = null;
    const request = new AbortController();
    scopeRequests.current = request;
    notebookRef.current = id;
    setNotebookId(id);
    setDocs([]);
    setSessions([]);
    setSessionId("");
    setMessages([]);
    setBusy(null);
    setFailure(undefined);
    const activeTenant = options?.tenantId ?? tenantIdRef.current;
    if (id && !options?.restoreSession && typeof window !== "undefined") {
      writeSavedWorkspaceState(window.sessionStorage, activeTenant, id, null);
    }
    try {
      if (id) {
        const loaded = await reload(id, request.signal);
        if (options?.restoreSession && loaded && !request.signal.aborted && typeof window !== "undefined") {
          const saved = readSavedWorkspaceState(window.sessionStorage, activeTenant);
          const restoredId = resolveRestoredSessionId(saved, id, loaded.chats.map((c) => c.id));
          if (restoredId) {
            const restoredMessages = await apiJson<Message[]>(`/api/sessions/${restoredId}/messages`, { signal: request.signal });
            if (!request.signal.aborted && notebookRef.current === id) {
              setSessionId(restoredId);
              setMessages(restoredMessages);
            }
          }
        }
      }
    } catch (error) {
      report(error);
    }
  }, [reload, report]);

  useEffect(() => {
    const init = new AbortController();
    void checkEngineReadiness(init.signal).then((status) => {
      if (!init.signal.aborted) setEngineStatus(status);
    }).catch(() => {});
    void Promise.all([
      apiJson<Notebook[]>("/api/notebooks", { signal: init.signal }),
      refreshQuota(),
    ]).then(async ([items, currentQuota]) => {
      if (init.signal.aborted) return;
      setNotebooks(items);
      if (items.length) {
        const requestedId = typeof window !== "undefined"
          ? new URLSearchParams(window.location.search).get("notebookId")
          : null;
        const activeTenant = currentQuota?.tenantId ?? tenantIdRef.current;
        const saved = typeof window !== "undefined"
          ? readSavedWorkspaceState(window.sessionStorage, activeTenant)
          : null;
        const initial = items.find((item) => item.id === requestedId)
          ?? items.find((item) => item.id === saved?.notebookId)
          ?? items[0];
        await selectNotebook(initial.id, { restoreSession: true, tenantId: activeTenant });
      }
    }).catch(report).finally(() => {
      if (!init.signal.aborted) setLoading(false);
    });

    return () => {
      init.abort();
      scopeRequests.current?.abort();
      sessionRequests.current?.abort();
      stream.current?.abort();
    };
  }, [refreshQuota, report, selectNotebook]);

  async function createNotebook(title: string) {
    if (!title.trim()) return;
    const notebook = await apiJson<Notebook>("/api/notebooks", jsonBody({ title: title.trim() }));
    setNotebooks((current) => [notebook, ...current]);
    await selectNotebook(notebook.id);
  }

  function newChat() {
    sessionRequests.current?.abort();
    stream.current?.abort();
    stream.current = null;
    setSessionId("");
    setMessages([]);
    setBusy((current) => current === "upload" ? current : null);
    if (typeof window !== "undefined" && notebookRef.current) {
      writeSavedWorkspaceState(window.sessionStorage, tenantIdRef.current, notebookRef.current, null);
    }
  }

  async function selectSession(id: string) {
    newChat();
    const request = new AbortController();
    sessionRequests.current = request;
    try {
      const saved = await apiJson<Message[]>(`/api/sessions/${id}/messages`, { signal: request.signal });
      if (request.signal.aborted) return;
      setSessionId(id);
      setMessages(saved);
      if (typeof window !== "undefined" && notebookRef.current) {
        writeSavedWorkspaceState(window.sessionStorage, tenantIdRef.current, notebookRef.current, id);
      }
    } catch (error) {
      report(error);
    }
  }

  async function deleteSession(id: string) {
    await apiRequest(`/api/sessions/${id}`, { method: "DELETE" });
    if (id === sessionId) newChat();
    setSessions((current) => current.filter((session) => session.id !== id));
  }

  async function dismissDocument(documentId: string) {
    await dismissWorkspaceDocument(documentId);
    setDocs((current) => current.filter((doc) => doc.id !== documentId));
    void reload(notebookId, scopeRequests.current?.signal).catch(() => {});
    void refreshQuota();
  }

  const handleFileSettled = useCallback(async (settledNotebookId: string, item: { status: string; statusCode?: number; error?: string }) => {
    if (notebookRef.current !== settledNotebookId) return;
    if (item.status === "failed" && item.statusCode === 401) {
      globalUploadStore.stopAll();
      setFailure({ status: 401, message: item.error ?? "Authentication required." });
      setQuota(undefined);
      return;
    }
    await reload(settledNotebookId, scopeRequests.current?.signal).catch(() => {});
    void refreshQuota();
  }, [refreshQuota, reload]);

  const activeNotebookTitle = notebooks.find((item) => item.id === notebookId)?.title;

  const {
    uploadQueue,
    uploadProgress,
    enqueue: enqueueUpload,
    dismissQueueItem,
    clearSettledQueue,
  } = useGlobalUploadQueue(notebookId, handleFileSettled, activeNotebookTitle);

  async function upload(files: File[]) {
    if (!notebookId || !files.length) return;
    const { valid, rejected } = validateUploadFiles(files, quota?.maxFileSizeBytes);
    if (rejected.length > 0) {
      setFailure({
        message: rejected.map((r) => `${r.fileName}: ${r.reason}`).join(" "),
      });
    } else {
      setFailure(undefined);
    }
    if (valid.length > 0) {
      await enqueueUpload(valid, notebookId, activeNotebookTitle);
    }
  }

  async function seedDemo() {
    if (!notebookId || busy) return;
    const id = notebookId;
    const signal = scopeRequests.current?.signal;
    setBusy("upload");
    setFailure(undefined);
    try {
      await apiRequest(`/api/demo/seed?notebookId=${id}`, { method: "POST", signal });
      await reload(id, signal);
    } catch (error) {
      report(error);
    } finally {
      if (notebookRef.current === id) setBusy(null);
      void refreshQuota();
    }
  }

  const stop = useCallback(() => {
    const active = Boolean(stream.current);
    console.debug("[DocMind] onStop", { active });
    stream.current?.abort();
    stream.current = null;
    setBusy(null);
  }, []);

  async function send(text: string, selection: SourceScope): Promise<boolean> {
    const query = text.trim();
    if (!query || !notebookId || busy || stream.current || !selection.documentIds.length) return false;
    const request = new AbortController();
    stream.current = request;
    const id = notebookId;
    setFailure(undefined);
    setBusy("chat");
    const userId = crypto.randomUUID();
    const assistantId = crypto.randomUUID();
    let receivedToken = false;
    setMessages((current) => [
      ...current,
      { id: userId, role: "user", content: query },
      { id: assistantId, role: "assistant", content: "" },
    ]);

    function applyEvent(event: ChatEvent) {
      if (request.signal.aborted || notebookRef.current !== id) return;
      if (event.sessionId) {
        setSessionId(event.sessionId);
        if (typeof window !== "undefined") {
          writeSavedWorkspaceState(window.sessionStorage, tenantIdRef.current, id, event.sessionId);
        }
      }
      if (event.type === "error") throw new Error(event.error ?? "The response was interrupted.");
      if (event.type === "token" && event.delta) receivedToken = true;
      if (event.type === "done" && (event.messageId || event.metrics)) {
        const persistedId = event.messageId;
        setMessages((current) => current.map((m) => m.id === assistantId
          ? { ...m, id: persistedId ?? m.id, metrics: event.metrics ?? m.metrics }
          : m));
      }
      if (event.type === "token" || event.type === "citations") {
        setMessages((current) => current.map((message) => message.id !== assistantId ? message
          : event.type === "token" ? { ...message, content: message.content + (event.delta ?? "") }
          : { ...message, citations: event.citations, metrics: event.metrics }));
      }
    }

    try {
      const response = await apiRequest("/api/chat/stream", {
        ...jsonBody({
          query, notebookId: id, sessionId: sessionId || undefined, topK: 5, retrievalMode, ...selection,
          history: messages.slice(-6).map(({ role, content }) => ({ role, content })),
        }), signal: request.signal,
      });
      await readChatStream(response, applyEvent);
    } catch (error) {
      if (!request.signal.aborted) {
        setMessages((current) => messagesAfterChatError(current, userId, assistantId, error));
        report(error);
        return !receivedToken;
      }
      return false;
    } finally {
      if (stream.current === request) {
        stream.current = null;
        setBusy(null);
      }
      void refreshQuota();
    }
    await reload(id, request.signal).catch(() => {});
    return false;
  }

  async function voteFeedback(messageId: string, vote: "up" | "down") {
    try {
      const updated = await apiJson<{ id: string }>(
        `/api/chat/messages/${messageId}/feedback`,
        jsonBody({ vote }, "PUT"),
      );
      setMessages((current) => current.map((m) => m.id === messageId
        ? { ...m, feedback: { id: updated.id, vote, comment: m.feedback?.comment ?? null } }
        : m));
    } catch (error) {
      report(error);
    }
  }

  async function noteFromAnswer(content: string, citations: Citation[] = []) {
    const title = content.trim().split(/\s+/).slice(0, 7).join(" ");
    const sources = citations.map((citation) => `[${citation.index}] ${citation.fileName} · ${formatCitation(citation)} · /api/documents/${citation.documentId}/content`);
    const noteContent = sources.length ? `${content}\n\n## Sources\n${sources.join("\n")}` : content;
    await apiJson(`/api/notebooks/${notebookId}/notes`, jsonBody({ title, content: noteContent }));
  }

  return {
    notebooks, notebookId, sessionId, sessions, docs, messages, quota, engineStatus, failure, busy, loading, retrievalMode, setRetrievalMode, uploadQueue, uploadProgress, report, setFailure,
    refreshQuota, selectNotebook, createNotebook, selectSession, deleteSession, dismissDocument, newChat, upload, dismissQueueItem, clearSettledQueue, seedDemo, send, stop, voteFeedback,
    noteFromAnswer, reload,
  };
}
