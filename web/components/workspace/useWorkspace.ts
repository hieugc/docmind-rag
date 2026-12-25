"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { apiJson, apiRequest, checkEngineReadiness, dismissWorkspaceDocument, failureFrom, formatCitation, jsonBody, messagesAfterChatError } from "./api";
import { readChatStream, type ChatEvent } from "./chatStream";
import type { ChatSession, Citation, EngineStatus, Message, Notebook, Quota, SourceDocument, SourceScope, UploadQueueItem, WorkspaceFailure } from "./types";
import { createNotebookUploadController } from "./notebookUpload";
import type { UploadQueueController } from "./uploadQueue";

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
  const [uploadQueue, setUploadQueue] = useState<UploadQueueItem[]>([]);
  const [uploadProgress, setUploadProgress] = useState("");
  const [loading, setLoading] = useState(true);
  const notebookRef = useRef("");
  const uploadController = useRef<UploadQueueController | null>(null);
  const sessionRequests = useRef<AbortController | null>(null);
  const scopeRequests = useRef<AbortController | null>(null);
  const stream = useRef<AbortController | null>(null);

  const report = useCallback((error: unknown) => {
    if (error instanceof DOMException && error.name === "AbortError") return;
    setFailure(failureFrom(error));
  }, []);

  const refreshQuota = useCallback(async () => {
    try {
      setQuota((await apiJson<{ quota: Quota }>("/api/auth/me")).quota);
    } catch {
      // Keep the last known quota when a refresh is unavailable.
    }
  }, []);

  const reload = useCallback(async (id: string, signal?: AbortSignal) => {
    const [documents, chats] = await Promise.all([
      apiJson<SourceDocument[]>(`/api/documents?notebookId=${id}`, { signal }),
      apiJson<ChatSession[]>(`/api/notebooks/${id}/sessions`, { signal }),
    ]);
    if (notebookRef.current !== id || signal?.aborted) return;
    setDocs(documents);
    setSessions(chats);
  }, []);

  const hasRunningJobs = docs.some(
    (doc) => doc.status === "Processing" || doc.jobStatus === "Queued" || doc.jobStatus === "Processing",
  );

  useEffect(() => {
    if (!hasRunningJobs || !notebookId) return;
    const timer = window.setInterval(() => {
      if (notebookRef.current !== notebookId) return;
      void apiJson<SourceDocument[]>(`/api/documents?notebookId=${notebookId}`, {
        signal: scopeRequests.current?.signal,
      }).then((documents) => {
        if (notebookRef.current !== notebookId) return;
        setDocs(documents);
        if (!documents.some((d) => d.status === "Processing" || d.jobStatus === "Queued" || d.jobStatus === "Processing")) {
          void refreshQuota();
        }
      }).catch(() => {});
    }, 3000);
    return () => window.clearInterval(timer);
  }, [hasRunningJobs, notebookId, refreshQuota]);

  const selectNotebook = useCallback(async (id: string) => {
    uploadController.current?.dispose();
    uploadController.current = null;
    scopeRequests.current?.abort();
    sessionRequests.current?.abort();
    stream.current?.abort();
    stream.current = null;
    const request = new AbortController();
    scopeRequests.current = request;
    notebookRef.current = id;
    setNotebookId(id);
    setUploadQueue([]);
    setUploadProgress("");
    setDocs([]);
    setSessions([]);
    setSessionId("");
    setMessages([]);
    setBusy(null);
    setFailure(undefined);
    try {
      if (id) await reload(id, request.signal);
    } catch (error) {
      report(error);
    }
  }, [reload, report]);

  useEffect(() => {
    const init = new AbortController();
    void checkEngineReadiness(init.signal).then((status) => {
      if (!init.signal.aborted) setEngineStatus(status);
    }).catch(() => {});
    void apiJson<Notebook[]>("/api/notebooks", { signal: init.signal }).then(async (items) => {
      setNotebooks(items);
      if (items.length) await selectNotebook(items[0].id);
      await refreshQuota();
    }).catch(report).finally(() => {
      if (!init.signal.aborted) setLoading(false);
    });

    return () => {
      init.abort();
      uploadController.current?.dispose();
      uploadController.current = null;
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

  async function upload(files: File[]) {
    if (!notebookId || !files.length) return;
    const id = notebookId;
    setFailure(undefined);

    if (!uploadController.current) {
      uploadController.current = createNotebookUploadController({
        onChange: (items) => {
          if (notebookRef.current !== id) return;
          setUploadQueue(items);
          const active = items.find((item) => item.status === "processing" || item.status === "uploading");
          setUploadProgress(active ? `${active.fileName}: ${active.detail}` : "");
        },
        onFileSettled: async (item) => {
          if (notebookRef.current !== id) return;
          if (item.status === "failed" && item.statusCode === 401) {
            setFailure({ status: 401, message: item.error ?? "Authentication required." });
            setQuota(undefined);
            return;
          }
          await reload(id, scopeRequests.current?.signal).catch(() => {});
          void refreshQuota();
        },
      });
    }

    await uploadController.current.enqueue(files, id);
  }

  function dismissQueueItem(queueId: string) {
    uploadController.current?.dismissOrCancel(queueId);
  }

  function clearSettledQueue() {
    uploadController.current?.clearSettled();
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

  async function send(text: string, selection: SourceScope) {
    const query = text.trim();
    if (!query || !notebookId || busy || !selection.documentIds.length) return;
    const request = new AbortController();
    stream.current = request;
    const id = notebookId;
    setFailure(undefined);
    setBusy("chat");
    const userId = crypto.randomUUID();
    const assistantId = crypto.randomUUID();
    setMessages((current) => [
      ...current,
      { id: userId, role: "user", content: query },
      { id: assistantId, role: "assistant", content: "" },
    ]);

    function applyEvent(event: ChatEvent) {
      if (request.signal.aborted || notebookRef.current !== id) return;
      if (event.sessionId) setSessionId(event.sessionId);
      if (event.type === "error") throw new Error(event.error ?? "The response was interrupted.");
      if (event.type === "token" || event.type === "citations") {
        setMessages((current) => current.map((message) => message.id !== assistantId ? message
          : event.type === "token" ? { ...message, content: message.content + (event.delta ?? "") }
          : { ...message, citations: event.citations, metrics: event.metrics }));
      }
    }

    try {
      const response = await apiRequest("/api/chat/stream", {
        ...jsonBody({
          query, notebookId: id, sessionId: sessionId || undefined, topK: 5, ...selection,
          history: messages.slice(-6).map(({ role, content }) => ({ role, content })),
        }), signal: request.signal,
      });
      await readChatStream(response, applyEvent);
      await reload(id, request.signal);
    } catch (error) {
      if (!request.signal.aborted) {
        setMessages((current) => messagesAfterChatError(current, userId, assistantId, error));
        report(error);
      }
    } finally {
      if (stream.current === request) {
        stream.current = null;
        setBusy(null);
      }
      void refreshQuota();
    }
  }

  async function noteFromAnswer(content: string, citations: Citation[] = []) {
    const title = content.trim().split(/\s+/).slice(0, 7).join(" ");
    const sources = citations.map((citation) => `[${citation.index}] ${citation.fileName} · ${formatCitation(citation)} · /api/documents/${citation.documentId}/content`);
    const noteContent = sources.length ? `${content}\n\n## Sources\n${sources.join("\n")}` : content;
    await apiJson(`/api/notebooks/${notebookId}/notes`, jsonBody({ title, content: noteContent }));
  }

  return {
    notebooks, notebookId, sessionId, sessions, docs, messages, quota, engineStatus, failure, busy, loading, uploadQueue, uploadProgress, report, setFailure,
    refreshQuota, selectNotebook, createNotebook, selectSession, deleteSession, dismissDocument, newChat, upload, dismissQueueItem, clearSettledQueue, seedDemo, send,
    noteFromAnswer, reload,
  };
}
