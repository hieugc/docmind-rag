"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { apiJson, apiRequest, failureFrom, formatCitation, jsonBody } from "./api";
import type { ChatSession, Citation, Message, Notebook, Quota, RetrievalMetrics, SourceDocument, SourceScope, WorkspaceFailure } from "./types";

type ChatEvent = { type: string; sessionId?: string; citations?: Citation[]; metrics?: RetrievalMetrics; delta?: string; error?: string };

export function useWorkspace() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [notebookId, setNotebookId] = useState("");
  const [sessionId, setSessionId] = useState("");
  const [sessions, setSessions] = useState<ChatSession[]>([]);
  const [docs, setDocs] = useState<SourceDocument[]>([]);
  const [messages, setMessages] = useState<Message[]>([]);
  const [quota, setQuota] = useState<Quota>();
  const [failure, setFailure] = useState<WorkspaceFailure>();
  const [busy, setBusy] = useState<"upload" | "chat" | null>(null);
  const [loading, setLoading] = useState(true);
  const notebookRef = useRef("");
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

  const selectNotebook = useCallback(async (id: string) => {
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
    try {
      if (id) await reload(id, request.signal);
    } catch (error) {
      report(error);
    }
  }, [reload, report]);

  useEffect(() => {
    const init = new AbortController();
    void apiJson<Notebook[]>("/api/notebooks", { signal: init.signal }).then(async (items) => {
      setNotebooks(items);
      if (items.length) await selectNotebook(items[0].id);
      await refreshQuota();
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
    setBusy(null);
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

  async function upload(files: File[]) {
    if (!notebookId || busy || !files.length) return;
    const id = notebookId;
    const signal = scopeRequests.current?.signal;
    setBusy("upload");
    setFailure(undefined);
    try {
      for (const file of files) {
        const body = new FormData();
        body.append("file", file);
        const upload = await apiJson<{ jobId?: string }>(`/api/documents?notebookId=${id}`, { method: "POST", body, signal });
        await reload(id, signal);
        if (!upload.jobId) continue;
        for (let retry = 0; retry < 150; retry++) {
          await new Promise((resolve) => setTimeout(resolve, 500));
          if (signal?.aborted) return;
          const job = await apiJson<{ status: string; errorMessage?: string }>(`/api/jobs/${upload.jobId}`, { signal });
          if (job.status === "Ready") break;
          if (job.status === "Failed") throw new Error(job.errorMessage ?? "Ingestion failed.");
        }
        await reload(id, signal);
      }
    } catch (error) {
      report(error);
    } finally {
      if (notebookRef.current === id) setBusy(null);
      void refreshQuota();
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
      const reader = response.body?.pipeThrough(new TextDecoderStream()).getReader();
      if (!reader) throw new Error("The server returned an empty stream.");
      try {
        let buffer = "";
        for (;;) {
          const next = await reader.read();
          if (next.done) break;
          buffer += next.value.replace(/\r\n/g, "\n");
          const frames = buffer.split("\n\n");
          buffer = frames.pop() ?? "";
          for (const frame of frames) {
            const data = frame.split("\n").filter((line) => line.startsWith("data:")).map((line) => line.slice(5).trimStart()).join("\n");
            if (data) applyEvent(JSON.parse(data));
          }
        }
      } finally {
        await reader.cancel().catch(() => {});
        reader.releaseLock();
      }
      await reload(id, request.signal);
    } catch (error) {
      if (!request.signal.aborted) {
        setMessages((current) => current.filter((message) => message.id !== assistantId || message.content.length > 0));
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
    notebooks, notebookId, sessionId, sessions, docs, messages, quota, failure, busy, loading, report, setFailure,
    refreshQuota, selectNotebook, createNotebook, selectSession, deleteSession, newChat, upload, seedDemo, send,
    noteFromAnswer, reload,
  };
}
