"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import Link from "next/link";
import {
  AlertCircle,
  BookmarkPlus,
  BookOpen,
  Database,
  FileText,
  FolderPlus,
  Loader2,
  MessagesSquare,
  Send,
  ShieldCheck,
  Sparkles,
  Trash2,
  Upload,
  X,
} from "lucide-react";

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
  createdAtUtc: string;
}

interface Citation {
  index: number;
  chunkId: string;
  documentId: string;
  fileName: string;
  pageNumber?: number | null;
  sectionTitle?: string | null;
  snippet: string;
  score: number;
  isOcr?: boolean;
  ocrConfidence?: number | null;
  needsReview?: boolean;
}

interface RetrievalMetrics {
  retrievalMs: number;
  embeddingMs: number;
  candidateCount: number;
  provider: string;
  rerankMs?: number;
  reranked?: boolean;
  rerankFallback?: boolean;
}

interface ChatSessionItem {
  id: string;
  notebookId: string;
  title: string;
  updatedAtUtc: string;
}

interface Message {
  id: string;
  role: "user" | "assistant";
  content: string;
  citations?: Citation[];
  metrics?: RetrievalMetrics;
}

interface HealthInfo {
  status: string;
  provider: string;
  chatModel: string;
  store: string;
}

const SAMPLE_PROMPTS = [
  "What is the remote work and core collaboration hours policy?",
  "What is the P1 incident SLA and escalation path?",
  "Summarize the key architecture and policies across my selected sources.",
];

export default function Home() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [activeNotebookId, setActiveNotebookId] = useState<string>("");
  const [newNotebookTitle, setNewNotebookTitle] = useState("");
  const [showNewNotebook, setShowNewNotebook] = useState(false);

  const [docs, setDocs] = useState<DocItem[]>([]);
  const [health, setHealth] = useState<HealthInfo | null>(null);
  const [quota, setQuota] = useState<{
    role: string;
    label: string;
    requestsUsedToday: number;
    maxRequestsPerDay: number;
    expiresAtUtc: string;
    isBypass: boolean;
  } | null>(null);
  const [authRequired, setAuthRequired] = useState(false);
  const [messages, setMessages] = useState<Message[]>([]);
  const [sessions, setSessions] = useState<ChatSessionItem[]>([]);
  const [activeSessionId, setActiveSessionId] = useState<string>("");
  const [query, setQuery] = useState("");
  const [isStreaming, setIsStreaming] = useState(false);
  const [isUploading, setIsUploading] = useState(false);

  const [activeCitation, setActiveCitation] = useState<Citation | null>(null);
  const [workspacePanel, setWorkspacePanel] = useState<"sources" | "sessions" | "citation" | null>(null);
  const [error, setError] = useState<string | null>(null);

  const fileInputRef = useRef<HTMLInputElement>(null);
  const chatEndRef = useRef<HTMLDivElement>(null);

  const loadNotebookData = useCallback(async (nbId: string) => {
    if (!nbId) return;
    const [dRes, sRes] = await Promise.all([
      fetch(`${API_URL}/api/documents?notebookId=${nbId}`, { credentials: "include" }),
      fetch(`${API_URL}/api/notebooks/${nbId}/sessions`, { credentials: "include" }),
    ]);
    if (dRes.ok) setDocs(await dRes.json());
    if (sRes.ok) setSessions(await sRes.json());
  }, []);

  useEffect(() => {
    let active = true;
    async function init() {
      try {
        const [hRes, meRes, nbRes] = await Promise.all([
          fetch(`${API_URL}/api/health`),
          fetch(`${API_URL}/api/auth/me`, { credentials: "include" }),
          fetch(`${API_URL}/api/notebooks`, { credentials: "include" }),
        ]);
        if (!active) return;
        if (hRes.ok) setHealth(await hRes.json());
        if (meRes.ok) {
          const meJson = await meRes.json();
          setQuota(meJson.quota);
          setAuthRequired(false);
        } else if (meRes.status === 401) {
          setAuthRequired(true);
        }
        if (nbRes.ok) {
          const list: Notebook[] = await nbRes.json();
          setNotebooks(list);
          if (list.length > 0) {
            setActiveNotebookId(list[0].id);
            await loadNotebookData(list[0].id);
          }
        }
      } catch {
        if (active) setError(`Cannot reach API at ${API_URL}. Start DocMind.Api first.`);
      }
    }
    void init();
    return () => {
      active = false;
      if (typeof window !== "undefined" && "speechSynthesis" in window) {
        window.speechSynthesis.cancel();
      }
    };
  }, [loadNotebookData]);

  useEffect(() => {
    chatEndRef.current?.scrollIntoView({ behavior: "smooth" });
  }, [messages]);

  async function refreshQuota() {
    if (!quota || quota.isBypass) return;
    try {
      const res = await fetch(`${API_URL}/api/auth/me`, { credentials: "include" });
      if (res.ok) setQuota((await res.json()).quota);
    } catch {
      // The next successful request can refresh the last known quota.
    }
  }

  const handleSelectNotebook = async (nbId: string) => {
    setActiveNotebookId(nbId);
    setActiveSessionId("");
    setMessages([]);
    setActiveCitation(null);
    setWorkspacePanel(null);
    await loadNotebookData(nbId);
  };

  const handleSelectSession = async (sessionId: string) => {
    setActiveSessionId(sessionId);
    const res = await fetch(`${API_URL}/api/sessions/${sessionId}/messages`, { credentials: "include" });
    if (res.ok) {
      const list: Message[] = await res.json();
      setMessages(list);
      setActiveCitation(null);
      setWorkspacePanel(null);
    }
  };

  const handleNewChat = () => {
    setActiveSessionId("");
    setMessages([]);
    setActiveCitation(null);
    setWorkspacePanel(null);
  };

  const handleDeleteSession = async (sessionId: string) => {
    const res = await fetch(`${API_URL}/api/sessions/${sessionId}`, {
      method: "DELETE",
      credentials: "include",
    });
    if (res.ok) {
      setSessions((prev) => prev.filter((s) => s.id !== sessionId));
      if (activeSessionId === sessionId) handleNewChat();
    }
  };

  const handleCreateNotebook = async () => {
    const title = newNotebookTitle.trim();
    if (!title) return;
    const res = await fetch(`${API_URL}/api/notebooks`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ title }),
    });
    if (res.ok) {
      const created: Notebook = await res.json();
      setNotebooks((prev) => [created, ...prev]);
      setNewNotebookTitle("");
      setShowNewNotebook(false);
      await handleSelectNotebook(created.id);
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
      await loadNotebookData(activeNotebookId);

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
        await loadNotebookData(activeNotebookId);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : "Upload failed");
    } finally {
      setIsUploading(false);
      void refreshQuota();
    }
  };

  const handleSeedDemo = async () => {
    if (!activeNotebookId) return;
    setError(null);
    setIsUploading(true);
    try {
      const res = await fetch(`${API_URL}/api/demo/seed?notebookId=${activeNotebookId}`, {
        method: "POST",
        credentials: "include",
      });
      if (!res.ok) throw new Error("Failed to seed sample documents");
      await loadNotebookData(activeNotebookId);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Seed failed");
    } finally {
      setIsUploading(false);
    }
  };

  const handleToggleDoc = async (doc: DocItem) => {
    const next = !doc.isSelected;
    try {
      const res = await fetch(`${API_URL}/api/documents/${doc.id}/toggle?isSelected=${next}`, {
        method: "PATCH",
        credentials: "include",
      });
      if (!res.ok) throw new Error("Could not update source selection.");
      setDocs((prev) => prev.map((d) => (d.id === doc.id ? { ...d, isSelected: next } : d)));
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not update source selection.");
    }
  };

  const handleDeleteDoc = async (id: string) => {
    const res = await fetch(`${API_URL}/api/documents/${id}`, { method: "DELETE", credentials: "include" });
    if (res.ok) setDocs((prev) => prev.filter((d) => d.id !== id));
  };

  const selectedDocIds = docs.filter((d) => d.isSelected).map((d) => d.id);
  const activeNotebook = notebooks.find((notebook) => notebook.id === activeNotebookId);

  function togglePanel(panel: "sources" | "sessions" | "citation") {
    setWorkspacePanel((current) => current === panel ? null : panel);
  }

  const sendQuery = async (text: string) => {
    const trimmed = text.trim();
    if (!trimmed || isStreaming || !activeNotebookId) return;

    setError(null);
    setQuery("");
    const userMsg: Message = { id: crypto.randomUUID(), role: "user", content: trimmed };
    const assistantId = crypto.randomUUID();
    const history = messages.slice(-6).map((m) => ({ role: m.role, content: m.content }));

    setMessages((prev) => [
      ...prev,
      userMsg,
      { id: assistantId, role: "assistant", content: "" },
    ]);
    setIsStreaming(true);

    try {
      const res = await fetch(`${API_URL}/api/chat/stream`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        credentials: "include",
        body: JSON.stringify({
          query: trimmed,
          history,
          topK: 5,
          notebookId: activeNotebookId,
          documentIds: selectedDocIds,
          sessionId: activeSessionId || undefined,
        }),
      });

      if (!res.ok) {
        const failure = await res.json().catch(() => null);
        setMessages((prev) => prev.filter((message) => message.id !== assistantId));
        if (res.status === 401) setAuthRequired(true);
        if (res.status === 429) {
          const resetAt = failure?.resetAtUtc ? new Date(failure.resetAtUtc) : null;
          throw new Error(`Daily request quota reached.${resetAt && !Number.isNaN(resetAt.getTime()) ? ` Resets ${resetAt.toLocaleString()}.` : ""}`);
        }
        throw new Error(failure?.error ?? (res.status === 403 ? "Your account cannot access this workspace." : "Streaming request failed"));
      }
      if (!res.body) throw new Error("Streaming request failed");

      const reader = res.body.getReader();
      const decoder = new TextDecoder();
      let buffer = "";

      while (true) {
        const { done, value } = await reader.read();
        if (done) break;

        buffer += decoder.decode(value, { stream: true });
        const frames = buffer.split("\n\n");
        buffer = frames.pop() ?? "";

        for (const frame of frames) {
          if (!frame.startsWith("data: ")) continue;
          const evt = JSON.parse(frame.slice(6));

          if (evt.type === "citations") {
            if (evt.sessionId) setActiveSessionId(evt.sessionId);
            setMessages((prev) =>
              prev.map((m) =>
                m.id === assistantId
                  ? { ...m, citations: evt.citations, metrics: evt.metrics }
                  : m
              )
            );
            if (evt.citations?.length > 0) setActiveCitation(evt.citations[0]);
          } else if (evt.type === "token" && evt.delta) {
            setMessages((prev) =>
              prev.map((m) =>
                m.id === assistantId ? { ...m, content: m.content + evt.delta } : m
              )
            );
          } else if (evt.type === "done") {
            if (evt.sessionId) setActiveSessionId(evt.sessionId);
            const sRes = await fetch(`${API_URL}/api/notebooks/${activeNotebookId}/sessions`, { credentials: "include" });
            if (sRes.ok) setSessions(await sRes.json());
          } else if (evt.type === "error") {
            setError(evt.error ?? "Chat error");
          }
        }
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to stream response");
    } finally {
      setIsStreaming(false);
      void refreshQuota();
    }
  };

  const handleSaveNote = async (content: string) => {
    if (!activeNotebookId || !content.trim()) return;
    const title = content.trim().split(/\s+/).slice(0, 6).join(" ") + "...";
    await fetch(`${API_URL}/api/notebooks/${activeNotebookId}/notes`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      credentials: "include",
      body: JSON.stringify({ title, content }),
    });
  };

  return (
    <div className="flex h-dvh flex-col bg-zinc-950 text-zinc-100">
      <header className="flex shrink-0 flex-wrap items-center justify-between gap-x-4 gap-y-2 border-b border-zinc-800 bg-panel-low px-4 py-2.5">
        <div className="flex min-w-0 flex-wrap items-center gap-2">
          <Link href="/" className="flex items-center gap-2">
            <span className="dm-brand"><BookOpen className="size-4" /></span>
            <span className="text-sm font-semibold tracking-tight">DocMind RAG</span>
          </Link>

          <select
            value={activeNotebookId}
            onChange={(e) => void handleSelectNotebook(e.target.value)}
            aria-label="Current notebook"
            className="dm-field max-w-40 py-1.5 text-xs sm:max-w-60"
          >
            {notebooks.map((nb) => (
              <option key={nb.id} value={nb.id}>
                {nb.title}
              </option>
            ))}
          </select>

          {showNewNotebook ? (
            <div className="flex min-w-0 flex-wrap items-center gap-1.5">
              <input
                type="text"
                value={newNotebookTitle}
                onChange={(e) => setNewNotebookTitle(e.target.value)}
                placeholder="Notebook title..."
                aria-label="Notebook title"
                className="dm-field w-36 py-1.5 text-xs"
              />
              <button
                type="button"
                onClick={() => void handleCreateNotebook()}
                className="dm-button dm-primary"
              >
                Create
              </button>
              <button
                type="button"
                onClick={() => setShowNewNotebook(false)}
                className="dm-icon"
                aria-label="Cancel notebook creation"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            </div>
          ) : (
            <button
              type="button"
              onClick={() => setShowNewNotebook(true)}
              className="dm-button"
            >
              <FolderPlus className="h-3.5 w-3.5" />
              New Notebook
            </button>
          )}
        </div>

        <div className="flex min-w-0 flex-wrap items-center gap-2 text-xs">
          {quota && !quota.isBypass && (
            <span
              className="inline-flex items-center gap-1.5 rounded-md border border-indigo-500/30 bg-indigo-500/10 px-2.5 py-1.5 font-medium text-indigo-200 tabular-nums"
              title={`Access expires ${new Date(quota.expiresAtUtc).toLocaleString()}`}
            >
              <ShieldCheck className="h-3.5 w-3.5" />
              {quota.role} · {Math.max(0, quota.maxRequestsPerDay - quota.requestsUsedToday)}/{quota.maxRequestsPerDay} requests left
            </span>
          )}
          <Link
            href="/manage"
            className="dm-button"
          >
            Manage
          </Link>
          <Link
            href="/invite"
            className="dm-button"
          >
            Invite Gate
          </Link>
          {health && (
            <span className="flex items-center gap-1.5 text-zinc-400">
              <Database className="size-3.5" />
              {health.store} · {health.provider}
            </span>
          )}
        </div>
      </header>

      {authRequired && (
        <div role="alert" className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b border-amber-500/30 bg-amber-500/10 px-4 py-2 text-xs text-amber-200">
          <span>Authentication required. Redeem an admin-issued recruiter invite token to access this workspace.</span>
          <Link href="/invite" className="dm-button dm-primary">
            Open Invite Gate
          </Link>
        </div>
      )}

      {error && (
        <div role="alert" className="flex shrink-0 items-center gap-2 border-b border-rose-500/25 bg-rose-500/10 px-4 py-1 text-xs text-rose-200">
          <AlertCircle className="size-4 shrink-0" />
          <span className="flex-1 break-words">{error}</span>
          <button type="button" className="dm-icon" aria-label="Dismiss error" onClick={() => setError(null)}>
            <X className="h-4 w-4" />
          </button>
        </div>
      )}

      <nav aria-label="Workspace panels" className="flex shrink-0 flex-wrap gap-2 border-b border-zinc-800 bg-panel-low px-3 py-2 xl:hidden">
        <button type="button" className="dm-button lg:hidden" aria-pressed={workspacePanel === "sources"} aria-controls="workspace-sources" onClick={() => togglePanel("sources")}>
          <FileText className="size-3.5" /> Sources
        </button>
        <button type="button" className="dm-button" aria-pressed={workspacePanel === "sessions"} aria-controls="workspace-sessions" onClick={() => togglePanel("sessions")}>
          <MessagesSquare className="size-3.5" /> Chat Sessions
        </button>
        {activeCitation && (
          <button type="button" className="dm-button lg:hidden" aria-pressed={workspacePanel === "citation"} aria-controls="workspace-citation" onClick={() => togglePanel("citation")}>
            Citation
          </button>
        )}
      </nav>

      <div className="flex min-h-0 flex-1 flex-col lg:flex-row">
        <aside
          id="workspace-sessions"
          aria-label="Chat sessions"
          className={`max-h-[32dvh] shrink-0 flex-col border-b border-zinc-800 bg-panel-low lg:max-h-none lg:w-44 lg:border-r lg:border-b-0 xl:flex xl:w-52 ${workspacePanel === "sessions" ? "flex" : "hidden"}`}
        >
          <div className="min-h-0 overflow-y-auto p-3">
            <div className="mb-3 space-y-2">
              <div className="flex items-center justify-between gap-2">
                <h2 className="text-sm font-semibold">Chat Sessions</h2>
                <span className="text-xs text-zinc-400 tabular-nums">{sessions.length}</span>
              </div>
              <button
                type="button"
                onClick={handleNewChat}
                className="dm-button dm-primary w-full"
              >
                + New Chat
              </button>
            </div>
            <div className="space-y-1">
              {sessions.map((s) => (
                <div
                  key={s.id}
                  className={`group flex items-center justify-between rounded-lg border px-2.5 py-1.5 text-xs ${
                    activeSessionId === s.id
                      ? "border-indigo-500/40 bg-zinc-900 text-zinc-100"
                      : "border-zinc-800/70 bg-zinc-950/40 text-zinc-400 hover:bg-zinc-900/60"
                  }`}
                >
                  <button
                    type="button"
                    onClick={() => void handleSelectSession(s.id)}
                    className="min-w-0 flex-1 truncate text-left"
                  >
                    {s.title}
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleDeleteSession(s.id)}
                    className="dm-icon ml-1 size-7 hover:text-rose-400"
                    aria-label={`Delete session ${s.title}`}
                  >
                    <Trash2 className="h-3 w-3" />
                  </button>
                </div>
              ))}
            </div>
          </div>
        </aside>

        <aside id="workspace-sources" aria-label="Notebook sources" className={`max-h-[36dvh] shrink-0 flex-col border-b border-zinc-800 bg-panel-low lg:flex lg:max-h-none lg:w-60 lg:border-r lg:border-b-0 xl:w-64 ${workspacePanel === "sources" ? "flex" : "hidden"}`}>
          <div className="grid grid-cols-2 gap-2 p-3 lg:grid-cols-1">
            <div className="col-span-full flex items-center justify-between gap-2">
              <h2 className="text-sm font-semibold">Sources</h2>
              <span className="text-[11px] text-zinc-400 tabular-nums">{selectedDocIds.length}/{docs.length} active</span>
            </div>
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
              disabled={isUploading}
              onClick={() => fileInputRef.current?.click()}
              className="dm-button dm-primary min-w-0 shrink px-2"
            >
              {isUploading ? <Loader2 className="h-4 w-4 animate-spin" /> : <Upload className="h-4 w-4" />}
              Upload file
            </button>

            <button
              type="button"
              disabled={isUploading}
              onClick={() => void handleSeedDemo()}
              className="dm-button min-w-0 shrink px-2"
            >
              <Sparkles className="h-3.5 w-3.5 text-amber-400" />
              Seed Sample Docs
            </button>
          </div>

          <div className="min-h-0 flex-1 overflow-y-auto px-3 pb-3">
            <div className="space-y-1.5">
              {docs.map((doc) => (
                <div
                  key={doc.id}
                  className={`group flex items-center gap-2 rounded-lg border px-2.5 py-2 text-xs ${
                    doc.isSelected
                      ? "border-indigo-500/40 bg-zinc-900"
                      : "border-zinc-800 bg-zinc-950/60"
                  }`}
                >
                  <input
                    type="checkbox"
                    checked={doc.isSelected}
                    onChange={() => void handleToggleDoc(doc)}
                    aria-label={`Use ${doc.fileName} as a source`}
                    className="h-3.5 w-3.5 accent-indigo-500"
                  />
                  <FileText className="h-3.5 w-3.5 shrink-0 text-indigo-400" />
                  <div className="min-w-0 flex-1">
                    <p className="truncate font-medium text-zinc-200" title={doc.fileName}>{doc.fileName}</p>
                    <div className="mt-1 flex flex-wrap items-center gap-1.5 text-[11px] text-zinc-400">
                      <span>{doc.chunkCount} chunks</span>
                      <span
                        className={`rounded px-1.5 py-0.2 text-[10px] font-medium ${
                          doc.status === "Indexed"
                            ? "bg-emerald-500/15 text-emerald-300"
                            : doc.status === "Failed"
                              ? "bg-rose-500/15 text-rose-300"
                              : "bg-indigo-500/15 text-indigo-300"
                        }`}
                      >
                        {doc.status}
                      </span>
                    </div>
                  </div>
                  <button
                    type="button"
                    onClick={() => void handleDeleteDoc(doc.id)}
                    className="dm-icon size-7 hover:text-rose-400"
                    aria-label={`Delete ${doc.fileName}`}
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                  </button>
                </div>
              ))}
              {docs.length === 0 && (
                <p className="rounded-lg border border-dashed border-zinc-800 p-4 text-center text-xs text-zinc-500">
                  No sources in this notebook yet.
                </p>
              )}
            </div>


          </div>
        </aside>

        <main aria-label="Notebook chat" className="flex min-h-0 min-w-0 flex-1 flex-col">
          <div className="min-h-0 flex-1 overflow-y-auto px-4 py-5 sm:px-6">
            {messages.length === 0 ? (
              <div className="mx-auto mt-5 max-w-xl sm:mt-12">
                <h1 className="break-words text-2xl font-semibold tracking-tight">
                  {activeNotebook?.title ?? "Notebook workspace"}
                </h1>
                <p className="mt-2 text-sm text-zinc-400">
                  Ask across {selectedDocIds.length} selected source{selectedDocIds.length === 1 ? "" : "s"}
                </p>
                <div className="mt-6 grid gap-2.5">
                  {SAMPLE_PROMPTS.map((prompt) => (
                    <button
                      key={prompt}
                      type="button"
                      disabled={!activeNotebookId || isStreaming}
                      onClick={() => void sendQuery(prompt)}
                      className="dm-card flex items-center justify-between gap-2 px-4 py-3 text-left text-sm text-zinc-200 hover:border-indigo-500/50 hover:bg-panel-high disabled:opacity-50"
                    >
                      {prompt}
                      <Send className="size-3.5 shrink-0 text-indigo-300" />
                    </button>
                  ))}
                </div>
              </div>
            ) : (
              <div className="mx-auto max-w-2xl space-y-5">
                {messages.map((msg) => (
                  <div
                    key={msg.id}
                    className={`flex flex-col ${msg.role === "user" ? "items-end" : "items-start"}`}
                  >
                    <div
                      className={`max-w-full rounded-lg px-4 py-3 text-sm leading-relaxed sm:max-w-[92%] ${
                        msg.role === "user"
                          ? "border border-zinc-700 bg-panel-high text-zinc-100"
                          : "dm-card text-zinc-100"
                      }`}
                    >
                      {msg.role === "assistant" && <p className="mb-2 text-xs font-medium text-indigo-300">{msg.citations?.length ? "Grounded response" : "Assistant"}</p>}
                      <p className="break-words whitespace-pre-wrap">{msg.content || "..."}</p>

                      {msg.citations && msg.citations.length > 0 && (
                        <div className="mt-3 flex flex-wrap gap-1.5 border-t border-zinc-800 pt-2.5">
                          {msg.citations.map((c) => (
                            <button
                              key={`${c.index}-${c.chunkId}`}
                              type="button"
                              onClick={() => {
                                setActiveCitation(c);
                                setWorkspacePanel("citation");
                              }}
                              aria-pressed={activeCitation?.chunkId === c.chunkId}
                              className={`max-w-full break-all rounded-md px-2 py-0.5 text-xs font-medium ${
                                activeCitation?.chunkId === c.chunkId
                                  ? "bg-indigo-500/30 text-indigo-200 ring-1 ring-indigo-400"
                                  : "bg-zinc-800 text-zinc-300 hover:bg-zinc-700"
                              }`}
                            >
                              [{c.index}] {c.fileName}
                              {c.pageNumber ? ` p.${c.pageNumber}` : ""}
                              {c.needsReview ? " ⚠ OCR" : ""}
                            </button>
                          ))}
                        </div>
                      )}

                      {msg.role === "assistant" && msg.content && (
                        <div className="mt-2 flex flex-wrap items-center justify-between gap-2 text-[11px] text-zinc-400">
                          {msg.metrics ? (
                            <span className="flex flex-wrap items-center gap-1.5">
                              <span>
                                {msg.metrics.retrievalMs}ms retrieval · {msg.metrics.candidateCount} chunks ·{" "}
                                {msg.metrics.provider}
                              </span>
                              {msg.metrics.reranked && (
                                <span className="rounded bg-indigo-500/15 px-1.5 py-0.2 text-[10px] font-medium text-indigo-300">
                                  Reranked ({msg.metrics.rerankMs ?? 0}ms)
                                </span>
                              )}
                              {msg.metrics.rerankFallback && (
                                <span className="rounded bg-amber-500/15 px-1.5 py-0.2 text-[10px] font-medium text-amber-300">
                                  RRF Fallback
                                </span>
                              )}
                            </span>
                          ) : (
                            <span />
                          )}
                          <button
                            type="button"
                            onClick={() => void handleSaveNote(msg.content)}
                            className="flex items-center gap-1 rounded px-1.5 py-0.5 text-zinc-400 hover:bg-zinc-800 hover:text-indigo-300"
                          >
                            <BookmarkPlus className="h-3.5 w-3.5" />
                            Save to Note
                          </button>
                        </div>
                      )}
                    </div>
                  </div>
                ))}
                <div ref={chatEndRef} />
              </div>
            )}
          </div>

          <form
            onSubmit={(e) => {
              e.preventDefault();
              void sendQuery(query);
            }}
            className="shrink-0 border-t border-zinc-800 bg-panel-low p-3"
          >
            <div className="mx-auto flex max-w-2xl gap-2">
              <input
                type="text"
                value={query}
                onChange={(e) => setQuery(e.target.value)}
                placeholder="Ask anything across your selected notebook sources..."
                aria-label="Ask across your notebook sources"
                className="dm-field flex-1"
              />
              <button
                type="submit"
                disabled={isStreaming || !activeNotebookId || !query.trim()}
                className="dm-button dm-primary px-4 text-sm"
              >
                {isStreaming ? <Loader2 className="h-4 w-4 animate-spin" /> : <Send className="h-4 w-4" />}
                Ask
              </button>
            </div>
          </form>
        </main>
        {activeCitation && (
          <aside id="workspace-citation" aria-label="Citation inspector" className={`order-first max-h-[34dvh] shrink-0 flex-col overflow-y-auto border-b border-zinc-800 bg-panel-low p-4 lg:order-none lg:flex lg:max-h-none lg:w-72 lg:border-b-0 lg:border-l xl:w-80 ${workspacePanel === "citation" ? "flex" : "hidden"}`}>
            <div className="flex items-center justify-between gap-2">
              <h2 className="flex items-center gap-2 text-sm font-semibold"><FileText className="size-4 text-indigo-300" /> Citation Inspector</h2>
              <button className="dm-icon" type="button" aria-label="Close citation inspector" onClick={() => {
                setActiveCitation(null);
                setWorkspacePanel(null);
              }}><X className="size-4" /></button>
            </div>
            <p className="mt-2 break-words text-xs text-zinc-300">[{activeCitation.index}] {activeCitation.fileName}</p>
            <p className="mt-1 break-words text-xs text-zinc-400">
              {[activeCitation.pageNumber ? `Page ${activeCitation.pageNumber}` : null, activeCitation.sectionTitle].filter(Boolean).join(" · ")}
            </p>
            {activeCitation.isOcr && (
              <p className="mt-3 w-fit rounded-md border border-amber-500/25 bg-amber-500/10 px-2 py-1 text-xs text-amber-200">
                OCR{activeCitation.ocrConfidence == null ? "" : ` · ${Math.round(activeCitation.ocrConfidence * 100)}% confidence`}{activeCitation.needsReview ? " · Needs review" : ""}
              </p>
            )}
            <div className="dm-card mt-4 p-3">
              <h3 className="text-xs font-semibold text-zinc-300">Source excerpt</h3>
              <p className="mt-2 break-words whitespace-pre-wrap text-xs leading-relaxed text-zinc-200">{activeCitation.snippet}</p>
            </div>
          </aside>
        )}
      </div>
    </div>
  );
}
