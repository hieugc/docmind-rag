"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import Link from "next/link";
import {
  BookmarkPlus,
  BookOpen,
  Database,
  FileText,
  FolderPlus,
  Headphones,
  Loader2,
  Network,
  Pin,
  Play,
  Send,
  ShieldCheck,
  Sparkles,
  Square,
  StickyNote,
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

interface StudioArtifact {
  id: string;
  notebookId: string;
  type: string;
  title: string;
  content: string;
  createdAtUtc: string;
}

interface AudioTurn {
  speaker: string;
  text: string;
}

interface AudioOverview {
  id: string;
  notebookId: string;
  title: string;
  mode: string;
  audioUrl?: string | null;
  script: AudioTurn[];
}

interface NoteItem {
  id: string;
  notebookId: string;
  title: string;
  content: string;
  isPinnedAsSource: boolean;
  sourceDocumentId?: string | null;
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

  const [rightTab, setRightTab] = useState<"studio" | "notes" | "inspector">("studio");
  const [artifacts, setArtifacts] = useState<StudioArtifact[]>([]);
  const [activeArtifact, setActiveArtifact] = useState<StudioArtifact | null>(null);
  const [isGeneratingStudio, setIsGeneratingStudio] = useState(false);

  const [audioOverview, setAudioOverview] = useState<AudioOverview | null>(null);
  const [isGeneratingAudio, setIsGeneratingAudio] = useState(false);
  const [activeSpeechTurn, setActiveSpeechTurn] = useState<number | null>(null);

  const [notes, setNotes] = useState<NoteItem[]>([]);
  const [activeCitation, setActiveCitation] = useState<Citation | null>(null);
  const [editingChunkContent, setEditingChunkContent] = useState("");
  const [isSavingChunk, setIsSavingChunk] = useState(false);
  const [chunkSaveMsg, setChunkSaveMsg] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const fileInputRef = useRef<HTMLInputElement>(null);
  const chatEndRef = useRef<HTMLDivElement>(null);

  const loadNotebookData = useCallback(async (nbId: string) => {
    if (!nbId) return;
    const [dRes, aRes, nRes, sRes] = await Promise.all([
      fetch(`${API_URL}/api/documents?notebookId=${nbId}`, { credentials: "include" }),
      fetch(`${API_URL}/api/notebooks/${nbId}/studio`, { credentials: "include" }),
      fetch(`${API_URL}/api/notebooks/${nbId}/notes`, { credentials: "include" }),
      fetch(`${API_URL}/api/notebooks/${nbId}/sessions`, { credentials: "include" }),
    ]);
    if (dRes.ok) setDocs(await dRes.json());
    if (aRes.ok) {
      const list: StudioArtifact[] = await aRes.json();
      setArtifacts(list);
      if (list.length > 0) setActiveArtifact(list[0]);
    }
    if (nRes.ok) setNotes(await nRes.json());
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

  const handleSelectNotebook = async (nbId: string) => {
    setActiveNotebookId(nbId);
    setActiveSessionId("");
    setMessages([]);
    setActiveArtifact(null);
    setAudioOverview(null);
    setActiveCitation(null);
    await loadNotebookData(nbId);
  };

  const handleSelectSession = async (sessionId: string) => {
    setActiveSessionId(sessionId);
    const res = await fetch(`${API_URL}/api/sessions/${sessionId}/messages`, { credentials: "include" });
    if (res.ok) {
      const list: Message[] = await res.json();
      setMessages(list);
    }
  };

  const handleNewChat = () => {
    setActiveSessionId("");
    setMessages([]);
    setActiveCitation(null);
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
    }
  };

  const handleSeedDemo = async () => {
    if (!activeNotebookId) return;
    setError(null);
    setIsUploading(true);
    try {
      const res = await fetch(`${API_URL}/api/demo/seed?notebookId=${activeNotebookId}`, {
        method: "POST",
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
    setDocs((prev) => prev.map((d) => (d.id === doc.id ? { ...d, isSelected: next } : d)));
    await fetch(`${API_URL}/api/documents/${doc.id}/toggle?isSelected=${next}`, {
      method: "PATCH",
    });
  };

  const handleDeleteDoc = async (id: string) => {
    const res = await fetch(`${API_URL}/api/documents/${id}`, { method: "DELETE" });
    if (res.ok) setDocs((prev) => prev.filter((d) => d.id !== id));
  };

  const selectedDocIds = docs.filter((d) => d.isSelected).map((d) => d.id);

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

      if (!res.ok || !res.body) throw new Error("Streaming request failed");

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
    }
  };

  const handleGenerateStudio = async (type: "Summary" | "Faq" | "StudyGuide" | "Mindmap") => {
    if (!activeNotebookId) return;
    setError(null);
    setIsGeneratingStudio(true);
    setRightTab("studio");
    try {
      const res = await fetch(`${API_URL}/api/notebooks/${activeNotebookId}/studio`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ type, documentIds: selectedDocIds }),
      });
      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        throw new Error(body.error ?? "Studio generation failed");
      }
      const artifact: StudioArtifact = await res.json();
      setArtifacts((prev) => [artifact, ...prev]);
      setActiveArtifact(artifact);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Studio generation failed");
    } finally {
      setIsGeneratingStudio(false);
    }
  };

  const handleGenerateAudio = async () => {
    if (!activeNotebookId) return;
    setError(null);
    setIsGeneratingAudio(true);
    setRightTab("studio");
    try {
      const res = await fetch(`${API_URL}/api/notebooks/${activeNotebookId}/audio-overview`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(selectedDocIds),
      });
      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        throw new Error(body.error ?? "Audio generation failed");
      }
      const result: AudioOverview = await res.json();
      setAudioOverview(result);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Audio generation failed");
    } finally {
      setIsGeneratingAudio(false);
    }
  };

  const playWebSpeech = (script: AudioTurn[]) => {
    if (!("speechSynthesis" in window)) return;
    window.speechSynthesis.cancel();
    let idx = 0;

    const speakNext = () => {
      if (idx >= script.length) {
        setActiveSpeechTurn(null);
        return;
      }
      const turn = script[idx];
      setActiveSpeechTurn(idx);
      const utterance = new SpeechSynthesisUtterance(turn.text);
      utterance.pitch = turn.speaker.toLowerCase().includes("maya") ? 1.12 : 0.95;
      utterance.rate = 1.02;
      utterance.onend = () => {
        idx += 1;
        speakNext();
      };
      window.speechSynthesis.speak(utterance);
    };

    speakNext();
  };

  const stopWebSpeech = () => {
    if ("speechSynthesis" in window) window.speechSynthesis.cancel();
    setActiveSpeechTurn(null);
  };

  const handleSaveNote = async (content: string) => {
    if (!activeNotebookId || !content.trim()) return;
    const title = content.trim().split(/\s+/).slice(0, 6).join(" ") + "...";
    const res = await fetch(`${API_URL}/api/notebooks/${activeNotebookId}/notes`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ title, content }),
    });
    if (res.ok) {
      const created: NoteItem = await res.json();
      setNotes((prev) => [created, ...prev]);
      setRightTab("notes");
    }
  };

  const handlePinNote = async (noteId: string) => {
    const res = await fetch(`${API_URL}/api/notes/${noteId}/pin`, { method: "POST" });
    if (res.ok && activeNotebookId) {
      await loadNotebookData(activeNotebookId);
    }
  };

  const handleDeleteNote = async (noteId: string) => {
    const res = await fetch(`${API_URL}/api/notes/${noteId}`, { method: "DELETE", credentials: "include" });
    if (res.ok) setNotes((prev) => prev.filter((n) => n.id !== noteId));
  };

  const handleSelectCitation = (c: Citation) => {
    setActiveCitation(c);
    setEditingChunkContent(c.snippet);
    setChunkSaveMsg(null);
    setRightTab("inspector");
  };

  const handleSaveAndReembedChunk = async () => {
    if (!activeCitation || !editingChunkContent.trim()) return;
    setIsSavingChunk(true);
    setChunkSaveMsg(null);
    try {
      const res = await fetch(`${API_URL}/api/chunks/${activeCitation.chunkId}`, {
        method: "PATCH",
        headers: { "Content-Type": "application/json" },
        credentials: "include",
        body: JSON.stringify({ content: editingChunkContent.trim(), markReviewed: true }),
      });
      if (!res.ok) throw new Error("Failed to re-embed chunk");
      const updated = await res.json();
      setActiveCitation({
        ...activeCitation,
        snippet: updated.content,
        needsReview: updated.needsReview,
      });
      setChunkSaveMsg("Saved & re-embedded chunk.");
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to save chunk");
    } finally {
      setIsSavingChunk(false);
    }
  };

  return (
    <div className="flex h-screen flex-col bg-zinc-950 text-zinc-100">
      {/* Top Bar */}
      <header className="flex items-center justify-between border-b border-zinc-800 bg-zinc-900/70 px-4 py-2.5">
        <div className="flex items-center gap-3">
          <div className="flex items-center gap-2">
            <BookOpen className="h-5 w-5 text-indigo-400" />
            <span className="font-semibold tracking-tight">DocMind Studio</span>
          </div>

          <select
            value={activeNotebookId}
            onChange={(e) => void handleSelectNotebook(e.target.value)}
            className="rounded-lg border border-zinc-700 bg-zinc-900 px-3 py-1.5 text-sm text-zinc-200 focus:border-indigo-500 focus:outline-none"
          >
            {notebooks.map((nb) => (
              <option key={nb.id} value={nb.id}>
                {nb.title}
              </option>
            ))}
          </select>

          {showNewNotebook ? (
            <div className="flex items-center gap-1.5">
              <input
                type="text"
                value={newNotebookTitle}
                onChange={(e) => setNewNotebookTitle(e.target.value)}
                placeholder="Notebook title..."
                className="rounded-lg border border-zinc-700 bg-zinc-950 px-2.5 py-1 text-xs text-zinc-100 focus:border-indigo-500 focus:outline-none"
              />
              <button
                type="button"
                onClick={() => void handleCreateNotebook()}
                className="rounded-lg bg-indigo-600 px-2.5 py-1 text-xs font-medium text-white hover:bg-indigo-500"
              >
                Create
              </button>
              <button
                type="button"
                onClick={() => setShowNewNotebook(false)}
                className="rounded p-1 text-zinc-400 hover:bg-zinc-800"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            </div>
          ) : (
            <button
              type="button"
              onClick={() => setShowNewNotebook(true)}
              className="flex items-center gap-1.5 rounded-lg border border-zinc-700 px-2.5 py-1.5 text-xs font-medium text-zinc-300 hover:bg-zinc-800"
            >
              <FolderPlus className="h-3.5 w-3.5" />
              New Notebook
            </button>
          )}
        </div>

        {health && (
          <div className="flex items-center gap-2 text-xs">
            {quota && !quota.isBypass && (
              <span className="inline-flex items-center gap-1.5 rounded-full border border-indigo-500/40 bg-indigo-500/10 px-2.5 py-0.5 font-medium text-indigo-300">
                <ShieldCheck className="h-3.5 w-3.5" />
                {quota.role} · {Math.max(0, quota.maxRequestsPerDay - quota.requestsUsedToday)}/{quota.maxRequestsPerDay} left
              </span>
            )}
            {(!quota || quota.role === "Admin") && (
              <Link
                href="/admin"
                className="rounded-lg border border-zinc-700 bg-zinc-800/70 px-2.5 py-1 text-zinc-200 transition hover:bg-zinc-800"
              >
                Admin
              </Link>
            )}
            <Link
              href="/eval"
              className="rounded-lg border border-zinc-700 bg-zinc-800/70 px-2.5 py-1 text-zinc-200 transition hover:bg-zinc-800"
            >
              Eval
            </Link>
            <Link
              href="/invite"
              className="rounded-lg border border-zinc-700 px-2.5 py-1 text-zinc-400 transition hover:bg-zinc-800 hover:text-zinc-200"
            >
              Invite Gate
            </Link>
            <span className="flex items-center gap-1 text-zinc-400">
              <Database className="h-3.5 w-3.5" />
              {health.store}
            </span>
            <span className="rounded-full bg-emerald-500/10 px-2.5 py-0.5 font-medium text-emerald-400">
              {health.provider}
            </span>
          </div>
        )}
      </header>

      {authRequired && (
        <div className="flex items-center justify-between border-b border-amber-500/30 bg-amber-500/10 px-4 py-2 text-xs text-amber-200">
          <span>Authentication required. Redeem an admin-issued recruiter invite token to access this workspace.</span>
          <Link href="/invite" className="rounded bg-indigo-600 px-2.5 py-1 font-medium text-white hover:bg-indigo-500">
            Open Invite Gate
          </Link>
        </div>
      )}

      {error && (
        <div className="flex items-center justify-between bg-rose-500/10 px-4 py-2 text-xs text-rose-300">
          <span>{error}</span>
          <button type="button" onClick={() => setError(null)}>
            <X className="h-4 w-4" />
          </button>
        </div>
      )}

      <div className="flex flex-1 overflow-hidden">
        {/* Left Sidebar: Sources + Checkboxes */}
        <aside className="flex w-76 flex-col border-r border-zinc-800 bg-zinc-900/40">
          <div className="space-y-2 p-3">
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
              className="flex w-full items-center justify-center gap-2 rounded-lg bg-indigo-600 px-3 py-2 text-xs font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
            >
              {isUploading ? <Loader2 className="h-4 w-4 animate-spin" /> : <Upload className="h-4 w-4" />}
              Upload PDF / Image / Office / MD
            </button>

            <button
              type="button"
              disabled={isUploading}
              onClick={() => void handleSeedDemo()}
              className="flex w-full items-center justify-center gap-2 rounded-lg border border-zinc-700 bg-zinc-800/70 px-3 py-1.5 text-xs font-medium text-zinc-200 transition hover:bg-zinc-800 disabled:opacity-50"
            >
              <Sparkles className="h-3.5 w-3.5 text-amber-400" />
              Seed Sample Docs
            </button>
          </div>

          <div className="flex-1 overflow-y-auto px-3 pb-3">
            <div className="mb-2 flex items-center justify-between text-[11px] font-medium uppercase tracking-wider text-zinc-500">
              <span>Sources ({selectedDocIds.length}/{docs.length} active)</span>
            </div>
            <div className="space-y-1.5">
              {docs.map((doc) => (
                <div
                  key={doc.id}
                  className={`group flex items-center gap-2 rounded-lg border px-2.5 py-2 text-xs ${
                    doc.isSelected
                      ? "border-indigo-500/40 bg-zinc-900"
                      : "border-zinc-800 bg-zinc-950/60 opacity-60"
                  }`}
                >
                  <input
                    type="checkbox"
                    checked={doc.isSelected}
                    onChange={() => void handleToggleDoc(doc)}
                    className="h-3.5 w-3.5 accent-indigo-500"
                  />
                  <FileText className="h-3.5 w-3.5 shrink-0 text-indigo-400" />
                  <div className="min-w-0 flex-1">
                    <p className="truncate font-medium text-zinc-200">{doc.fileName}</p>
                    <div className="mt-0.5 flex items-center gap-1.5 text-[11px] text-zinc-500">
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
                    className="rounded p-1 text-zinc-500 opacity-0 transition hover:bg-zinc-800 hover:text-rose-400 group-hover:opacity-100"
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

            {/* Persistent Chat Sessions */}
            <div className="mt-5 border-t border-zinc-800 pt-3">
              <div className="mb-2 flex items-center justify-between">
                <span className="text-[11px] font-medium uppercase tracking-wider text-zinc-500">
                  Chat Sessions ({sessions.length})
                </span>
                <button
                  type="button"
                  onClick={handleNewChat}
                  className="rounded border border-zinc-700 px-2 py-0.5 text-[11px] text-zinc-300 hover:bg-zinc-800"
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
                      className="ml-1 rounded p-0.5 text-zinc-500 opacity-0 hover:text-rose-400 group-hover:opacity-100"
                      aria-label={`Delete session ${s.title}`}
                    >
                      <Trash2 className="h-3 w-3" />
                    </button>
                  </div>
                ))}
              </div>
            </div>
          </div>
        </aside>

        {/* Center Chat Panel */}
        <main className="flex flex-1 flex-col">
          <div className="flex-1 overflow-y-auto p-5">
            {messages.length === 0 ? (
              <div className="mx-auto mt-12 max-w-lg text-center">
                <h1 className="text-xl font-semibold tracking-tight text-zinc-100">
                  Ask across {selectedDocIds.length} selected source{selectedDocIds.length === 1 ? "" : "s"}
                </h1>
                <p className="mt-1.5 text-xs text-zinc-400">
                  Toggle sources on the left, generate Studio Briefings or Podcasts on the right, or ask a question below.
                </p>
                <div className="mt-5 flex flex-col gap-2">
                  {SAMPLE_PROMPTS.map((prompt) => (
                    <button
                      key={prompt}
                      type="button"
                      onClick={() => void sendQuery(prompt)}
                      className="rounded-xl border border-zinc-800 bg-zinc-900/70 px-4 py-2.5 text-left text-xs text-zinc-300 transition hover:border-indigo-500/50 hover:bg-zinc-900"
                    >
                      {prompt}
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
                      className={`max-w-[88%] rounded-2xl px-4 py-3 text-sm leading-relaxed ${
                        msg.role === "user"
                          ? "bg-indigo-600 text-white"
                          : "border border-zinc-800 bg-zinc-900 text-zinc-100"
                      }`}
                    >
                      <p className="whitespace-pre-wrap">{msg.content || "..."}</p>

                      {msg.citations && msg.citations.length > 0 && (
                        <div className="mt-3 flex flex-wrap gap-1.5 border-t border-zinc-800 pt-2.5">
                          {msg.citations.map((c) => (
                            <button
                              key={c.chunkId}
                              type="button"
                              onClick={() => handleSelectCitation(c)}
                              className={`rounded-md px-2 py-0.5 text-xs font-medium transition ${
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
                        <div className="mt-2 flex items-center justify-between gap-2 text-[11px] text-zinc-500">
                          {msg.metrics ? (
                            <span className="flex items-center gap-1.5">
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
            className="border-t border-zinc-800 bg-zinc-900/40 p-3"
          >
            <div className="mx-auto flex max-w-2xl gap-2">
              <input
                type="text"
                value={query}
                onChange={(e) => setQuery(e.target.value)}
                placeholder="Ask anything across your selected notebook sources..."
                className="flex-1 rounded-xl border border-zinc-700 bg-zinc-900 px-3.5 py-2 text-sm text-zinc-100 placeholder:text-zinc-500 focus:border-indigo-500 focus:outline-none"
              />
              <button
                type="submit"
                disabled={isStreaming || !query.trim()}
                className="flex items-center gap-1.5 rounded-xl bg-indigo-600 px-4 py-2 text-sm font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
              >
                {isStreaming ? <Loader2 className="h-4 w-4 animate-spin" /> : <Send className="h-4 w-4" />}
                Ask
              </button>
            </div>
          </form>
        </main>

        {/* Right Panel: Studio / Notes / Source Inspector */}
        <aside className="flex w-96 flex-col border-l border-zinc-800 bg-zinc-900/40">
          <div className="flex border-b border-zinc-800 text-xs font-medium">
            {(["studio", "notes", "inspector"] as const).map((tab) => (
              <button
                key={tab}
                type="button"
                onClick={() => setRightTab(tab)}
                className={`flex-1 py-2.5 capitalize transition ${
                  rightTab === tab
                    ? "border-b-2 border-indigo-500 text-indigo-300"
                    : "text-zinc-500 hover:text-zinc-300"
                }`}
              >
                {tab === "inspector" ? "Citations" : tab}
              </button>
            ))}
          </div>

          <div className="flex-1 overflow-y-auto p-4">
            {rightTab === "studio" && (
              <div className="space-y-4">
                <div className="grid grid-cols-2 gap-2">
                  {(
                    [
                      ["Summary", "Briefing Doc"],
                      ["Faq", "FAQ"],
                      ["StudyGuide", "Study Guide"],
                      ["Mindmap", "Mindmap"],
                    ] as const
                  ).map(([type, label]) => (
                    <button
                      key={type}
                      type="button"
                      disabled={isGeneratingStudio}
                      onClick={() => void handleGenerateStudio(type)}
                      className="flex items-center gap-1.5 rounded-lg border border-zinc-800 bg-zinc-900 px-3 py-2 text-xs font-medium text-zinc-200 transition hover:border-indigo-500/50 hover:bg-zinc-800 disabled:opacity-50"
                    >
                      {type === "Mindmap" ? (
                        <Network className="h-3.5 w-3.5 text-indigo-400" />
                      ) : (
                        <Sparkles className="h-3.5 w-3.5 text-indigo-400" />
                      )}
                      {label}
                    </button>
                  ))}
                </div>

                {/* Audio Overview Card */}
                <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-3">
                  <div className="flex items-center justify-between">
                    <div className="flex items-center gap-2 text-xs font-semibold text-zinc-200">
                      <Headphones className="h-4 w-4 text-emerald-400" />
                      Audio Overview (2-Host)
                    </div>
                    <button
                      type="button"
                      disabled={isGeneratingAudio}
                      onClick={() => void handleGenerateAudio()}
                      className="rounded-md bg-emerald-600 px-2.5 py-1 text-[11px] font-medium text-white hover:bg-emerald-500 disabled:opacity-50"
                    >
                      {isGeneratingAudio ? "Generating..." : "Generate"}
                    </button>
                  </div>

                  {audioOverview && (
                    <div className="mt-3 space-y-2 border-t border-zinc-800 pt-2.5 text-xs">
                      {audioOverview.audioUrl ? (
                        <audio controls className="w-full" src={`${API_URL}${audioOverview.audioUrl}`} />
                      ) : (
                        <div className="flex items-center gap-2">
                          <button
                            type="button"
                            onClick={() => playWebSpeech(audioOverview.script)}
                            className="flex items-center gap-1 rounded bg-zinc-800 px-2.5 py-1 text-zinc-200 hover:bg-zinc-700"
                          >
                            <Play className="h-3 w-3" /> Play Podcast (Browser TTS)
                          </button>
                          {activeSpeechTurn !== null && (
                            <button
                              type="button"
                              onClick={stopWebSpeech}
                              className="flex items-center gap-1 rounded bg-rose-500/20 px-2 py-1 text-rose-300"
                            >
                              <Square className="h-3 w-3" /> Stop
                            </button>
                          )}
                        </div>
                      )}

                      <div className="max-h-40 space-y-1.5 overflow-y-auto pt-1">
                        {audioOverview.script.map((turn, i) => (
                          <div
                            key={i}
                            className={`rounded p-1.5 ${
                              activeSpeechTurn === i ? "bg-indigo-500/20 text-indigo-200" : "bg-zinc-950/60 text-zinc-400"
                            }`}
                          >
                            <span className="font-semibold text-zinc-200">{turn.speaker}: </span>
                            {turn.text}
                          </div>
                        ))}
                      </div>
                    </div>
                  )}
                </div>

                {/* Artifacts Viewer */}
                {artifacts.length > 0 && (
                  <div className="space-y-2">
                    <div className="flex flex-wrap gap-1.5">
                      {artifacts.map((art) => (
                        <button
                          key={art.id}
                          type="button"
                          onClick={() => setActiveArtifact(art)}
                          className={`rounded-md px-2 py-1 text-[11px] font-medium ${
                            activeArtifact?.id === art.id
                              ? "bg-indigo-600 text-white"
                              : "bg-zinc-800 text-zinc-300 hover:bg-zinc-700"
                          }`}
                        >
                          {art.type}
                        </button>
                      ))}
                    </div>

                    {activeArtifact && (
                      <div className="rounded-xl border border-zinc-800 bg-zinc-950 p-3 text-xs leading-relaxed text-zinc-300">
                        <p className="mb-2 font-semibold text-zinc-100">{activeArtifact.title}</p>
                        <pre className="whitespace-pre-wrap font-sans">{activeArtifact.content}</pre>
                      </div>
                    )}
                  </div>
                )}
              </div>
            )}

            {rightTab === "notes" && (
              <div className="space-y-2.5">
                {notes.length === 0 ? (
                  <p className="rounded-lg border border-dashed border-zinc-800 p-4 text-center text-xs text-zinc-500">
                    Click &ldquo;Save to Note&rdquo; on any AI response to keep it here and pin it as a source.
                  </p>
                ) : (
                  notes.map((note) => (
                    <div key={note.id} className="rounded-xl border border-zinc-800 bg-zinc-900 p-3 text-xs">
                      <div className="flex items-start justify-between gap-2">
                        <div className="flex items-center gap-1.5 font-semibold text-zinc-200">
                          <StickyNote className="h-3.5 w-3.5 text-amber-400" />
                          <span>{note.title}</span>
                        </div>
                        <button
                          type="button"
                          onClick={() => void handleDeleteNote(note.id)}
                          className="text-zinc-500 hover:text-rose-400"
                        >
                          <Trash2 className="h-3.5 w-3.5" />
                        </button>
                      </div>
                      <p className="mt-2 whitespace-pre-wrap text-zinc-400">{note.content}</p>
                      <div className="mt-2.5 flex justify-end">
                        <button
                          type="button"
                          disabled={note.isPinnedAsSource}
                          onClick={() => void handlePinNote(note.id)}
                          className={`flex items-center gap-1 rounded px-2 py-1 text-[11px] font-medium ${
                            note.isPinnedAsSource
                              ? "bg-emerald-500/10 text-emerald-400"
                              : "bg-zinc-800 text-zinc-200 hover:bg-indigo-600"
                          }`}
                        >
                          <Pin className="h-3 w-3" />
                          {note.isPinnedAsSource ? "Pinned as Source" : "Pin as Source"}
                        </button>
                      </div>
                    </div>
                  ))
                )}
              </div>
            )}

            {rightTab === "inspector" && (
              <div className="text-xs">
                {activeCitation ? (
                  <div className="space-y-3">
                    {activeCitation.isOcr && (
                      <div
                        className={`rounded-lg border px-2.5 py-1.5 text-[11px] font-medium ${
                          activeCitation.needsReview
                            ? "border-amber-500/40 bg-amber-500/10 text-amber-300"
                            : "border-emerald-500/30 bg-emerald-500/10 text-emerald-300"
                        }`}
                      >
                        OCR · {Math.round((activeCitation.ocrConfidence ?? 1) * 100)}% Confidence ·{" "}
                        {activeCitation.needsReview ? "Needs Review" : "Reviewed"}
                      </div>
                    )}
                    <div>
                      <span className="text-zinc-500">Document</span>
                      <p className="font-medium text-zinc-200">{activeCitation.fileName}</p>
                    </div>
                    {activeCitation.sectionTitle && (
                      <div>
                        <span className="text-zinc-500">Section</span>
                        <p className="font-medium text-zinc-200">{activeCitation.sectionTitle}</p>
                      </div>
                    )}
                    <div className="flex gap-4">
                      {activeCitation.pageNumber && (
                        <div>
                          <span className="text-zinc-500">Page</span>
                          <p className="font-medium text-zinc-200">{activeCitation.pageNumber}</p>
                        </div>
                      )}
                      <div>
                        <span className="text-zinc-500">RRF Score</span>
                        <p className="font-medium text-indigo-400">{activeCitation.score}</p>
                      </div>
                    </div>
                    <div>
                      <span className="text-zinc-500">Chunk Content (Edit &amp; Re-embed)</span>
                      <textarea
                        rows={7}
                        value={editingChunkContent}
                        onChange={(e) => setEditingChunkContent(e.target.value)}
                        className="mt-1.5 w-full rounded-lg border border-zinc-800 bg-zinc-950 p-3 font-mono text-xs leading-relaxed text-zinc-200 focus:border-indigo-500 focus:outline-none"
                      />
                    </div>
                    {chunkSaveMsg && (
                      <p className="text-[11px] text-emerald-400">{chunkSaveMsg}</p>
                    )}
                    <button
                      type="button"
                      disabled={isSavingChunk || !editingChunkContent.trim()}
                      onClick={() => void handleSaveAndReembedChunk()}
                      className="w-full rounded-lg bg-indigo-600 px-3 py-2 text-xs font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
                    >
                      {isSavingChunk ? "Re-embedding..." : "Save & Re-embed Chunk"}
                    </button>
                  </div>
                ) : (
                  <p className="rounded-lg border border-dashed border-zinc-800 p-4 text-center text-zinc-500">
                    Click any [1], [2] citation badge in the chat to inspect or fix OCR chunks.
                  </p>
                )}
              </div>
            )}
          </div>
        </aside>
      </div>
    </div>
  );
}
