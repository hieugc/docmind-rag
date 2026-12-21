"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import {
  BookOpen,
  Database,
  FileText,
  Loader2,
  Send,
  Sparkles,
  Trash2,
  Upload,
  X,
} from "lucide-react";

const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

interface DocItem {
  id: string;
  fileName: string;
  fileSizeBytes: number;
  status: string;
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
}

interface RetrievalMetrics {
  retrievalMs: number;
  embeddingMs: number;
  candidateCount: number;
  provider: string;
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
  "What database and vector index does DocMind use?",
];

export default function Home() {
  const [docs, setDocs] = useState<DocItem[]>([]);
  const [health, setHealth] = useState<HealthInfo | null>(null);
  const [messages, setMessages] = useState<Message[]>([]);
  const [query, setQuery] = useState("");
  const [isStreaming, setIsStreaming] = useState(false);
  const [isUploading, setIsUploading] = useState(false);
  const [activeCitation, setActiveCitation] = useState<Citation | null>(null);
  const [error, setError] = useState<string | null>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);
  const chatEndRef = useRef<HTMLDivElement>(null);

  const loadState = useCallback(async () => {
    try {
      const [hRes, dRes] = await Promise.all([
        fetch(`${API_URL}/api/health`),
        fetch(`${API_URL}/api/documents`),
      ]);
      if (hRes.ok) setHealth(await hRes.json());
      if (dRes.ok) setDocs(await dRes.json());
    } catch {
      setError(`Cannot reach API at ${API_URL}. Start DocMind.Api first.`);
    }
  }, []);

  useEffect(() => {
    let active = true;
    async function init() {
      try {
        const [hRes, dRes] = await Promise.all([
          fetch(`${API_URL}/api/health`),
          fetch(`${API_URL}/api/documents`),
        ]);
        if (!active) return;
        if (hRes.ok) setHealth(await hRes.json());
        if (dRes.ok) setDocs(await dRes.json());
      } catch {
        if (active) setError(`Cannot reach API at ${API_URL}. Start DocMind.Api first.`);
      }
    }
    void init();
    return () => {
      active = false;
    };
  }, []);

  useEffect(() => {
    chatEndRef.current?.scrollIntoView({ behavior: "smooth" });
  }, [messages]);

  const handleUpload = async (file: File) => {
    setError(null);
    setIsUploading(true);
    try {
      const form = new FormData();
      form.append("file", file);
      const res = await fetch(`${API_URL}/api/documents`, {
        method: "POST",
        body: form,
      });
      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        throw new Error(body.error ?? "Upload failed");
      }
      await loadState();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Upload failed");
    } finally {
      setIsUploading(false);
    }
  };

  const handleSeedDemo = async () => {
    setError(null);
    setIsUploading(true);
    try {
      const res = await fetch(`${API_URL}/api/demo/seed`, { method: "POST" });
      if (!res.ok) throw new Error("Failed to seed sample documents");
      await loadState();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Seed failed");
    } finally {
      setIsUploading(false);
    }
  };

  const handleDeleteDoc = async (id: string) => {
    const res = await fetch(`${API_URL}/api/documents/${id}`, { method: "DELETE" });
    if (res.ok) {
      setDocs((prev) => prev.filter((d) => d.id !== id));
    }
  };

  const sendQuery = async (text: string) => {
    const trimmed = text.trim();
    if (!trimmed || isStreaming) return;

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
        body: JSON.stringify({ query: trimmed, history, topK: 5 }),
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

  return (
    <div className="flex h-screen bg-zinc-950 text-zinc-100">
      {/* Left Sidebar: Knowledge Base */}
      <aside className="flex w-80 flex-col border-r border-zinc-800 bg-zinc-900/50">
        <div className="flex items-center justify-between border-b border-zinc-800 px-4 py-4">
          <div className="flex items-center gap-2">
            <BookOpen className="h-5 w-5 text-indigo-400" />
            <span className="font-semibold tracking-tight">DocMind RAG</span>
          </div>
          {health && (
            <span className="rounded-full bg-emerald-500/10 px-2.5 py-0.5 text-xs font-medium text-emerald-400">
              {health.provider}
            </span>
          )}
        </div>

        <div className="space-y-2 p-4">
          <input
            ref={fileInputRef}
            type="file"
            accept=".pdf,.md,.markdown,.txt"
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
            className="flex w-full items-center justify-center gap-2 rounded-lg bg-indigo-600 px-3 py-2 text-sm font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
          >
            {isUploading ? <Loader2 className="h-4 w-4 animate-spin" /> : <Upload className="h-4 w-4" />}
            Upload PDF / MD / TXT
          </button>

          <button
            type="button"
            disabled={isUploading}
            onClick={() => void handleSeedDemo()}
            className="flex w-full items-center justify-center gap-2 rounded-lg border border-zinc-700 bg-zinc-800/70 px-3 py-2 text-xs font-medium text-zinc-200 transition hover:bg-zinc-800 disabled:opacity-50"
          >
            <Sparkles className="h-3.5 w-3.5 text-amber-400" />
            Seed Sample Enterprise Docs
          </button>
        </div>

        <div className="flex-1 overflow-y-auto px-4 pb-4">
          <div className="mb-2 flex items-center justify-between text-xs font-medium uppercase tracking-wider text-zinc-500">
            <span>Indexed Documents ({docs.length})</span>
          </div>
          <div className="space-y-2">
            {docs.map((doc) => (
              <div
                key={doc.id}
                className="group flex items-center justify-between rounded-lg border border-zinc-800 bg-zinc-900 px-3 py-2.5 text-sm"
              >
                <div className="min-w-0 flex-1">
                  <div className="flex items-center gap-2">
                    <FileText className="h-4 w-4 shrink-0 text-indigo-400" />
                    <span className="truncate font-medium text-zinc-200">{doc.fileName}</span>
                  </div>
                  <p className="mt-0.5 text-xs text-zinc-500">{doc.chunkCount} chunks</p>
                </div>
                <button
                  type="button"
                  onClick={() => void handleDeleteDoc(doc.id)}
                  className="ml-2 rounded p-1 text-zinc-500 opacity-0 transition hover:bg-zinc-800 hover:text-rose-400 group-hover:opacity-100"
                  aria-label={`Delete ${doc.fileName}`}
                >
                  <Trash2 className="h-4 w-4" />
                </button>
              </div>
            ))}
            {docs.length === 0 && (
              <p className="rounded-lg border border-dashed border-zinc-800 p-4 text-center text-xs text-zinc-500">
                No documents indexed yet. Upload a file or click &ldquo;Seed Sample Enterprise Docs&rdquo;.
              </p>
            )}
          </div>
        </div>

        {health && (
          <div className="border-t border-zinc-800 px-4 py-3 text-xs text-zinc-500">
            <div className="flex items-center gap-1.5">
              <Database className="h-3.5 w-3.5" />
              <span>{health.store}</span>
            </div>
          </div>
        )}
      </aside>

      {/* Main Chat Panel */}
      <main className="flex flex-1 flex-col">
        {error && (
          <div className="flex items-center justify-between bg-rose-500/10 px-4 py-2 text-xs text-rose-300">
            <span>{error}</span>
            <button type="button" onClick={() => setError(null)}>
              <X className="h-4 w-4" />
            </button>
          </div>
        )}

        <div className="flex-1 overflow-y-auto p-6">
          {messages.length === 0 ? (
            <div className="mx-auto mt-16 max-w-xl text-center">
              <h1 className="text-2xl font-semibold tracking-tight text-zinc-100">
                Enterprise Knowledge Base Q&amp;A
              </h1>
              <p className="mt-2 text-sm text-zinc-400">
                Hybrid retrieval powered by PostgreSQL pgvector + Full-Text Search (RRF) and Microsoft.Extensions.AI.
              </p>
              <div className="mt-6 flex flex-col gap-2">
                {SAMPLE_PROMPTS.map((prompt) => (
                  <button
                    key={prompt}
                    type="button"
                    onClick={() => void sendQuery(prompt)}
                    className="rounded-xl border border-zinc-800 bg-zinc-900/70 px-4 py-3 text-left text-sm text-zinc-300 transition hover:border-indigo-500/50 hover:bg-zinc-900"
                  >
                    {prompt}
                  </button>
                ))}
              </div>
            </div>
          ) : (
            <div className="mx-auto max-w-3xl space-y-6">
              {messages.map((msg) => (
                <div
                  key={msg.id}
                  className={`flex flex-col ${msg.role === "user" ? "items-end" : "items-start"}`}
                >
                  <div
                    className={`max-w-[85%] rounded-2xl px-4 py-3 text-sm leading-relaxed ${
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
                            onClick={() => setActiveCitation(c)}
                            className={`rounded-md px-2 py-0.5 text-xs font-medium transition ${
                              activeCitation?.chunkId === c.chunkId
                                ? "bg-indigo-500/30 text-indigo-200 ring-1 ring-indigo-400"
                                : "bg-zinc-800 text-zinc-300 hover:bg-zinc-700"
                            }`}
                          >
                            [{c.index}] {c.fileName}
                            {c.pageNumber ? ` p.${c.pageNumber}` : ""}
                          </button>
                        ))}
                      </div>
                    )}

                    {msg.metrics && (
                      <p className="mt-2 text-[11px] text-zinc-500">
                        Retrieval: {msg.metrics.retrievalMs}ms · Embed: {msg.metrics.embeddingMs}ms ·{" "}
                        {msg.metrics.candidateCount} chunks · {msg.metrics.provider}
                      </p>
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
          className="border-t border-zinc-800 bg-zinc-900/40 p-4"
        >
          <div className="mx-auto flex max-w-3xl gap-2">
            <input
              type="text"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              placeholder="Ask anything across your indexed documents..."
              className="flex-1 rounded-xl border border-zinc-700 bg-zinc-900 px-4 py-2.5 text-sm text-zinc-100 placeholder:text-zinc-500 focus:border-indigo-500 focus:outline-none"
            />
            <button
              type="submit"
              disabled={isStreaming || !query.trim()}
              className="flex items-center gap-2 rounded-xl bg-indigo-600 px-4 py-2.5 text-sm font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
            >
              {isStreaming ? <Loader2 className="h-4 w-4 animate-spin" /> : <Send className="h-4 w-4" />}
              Ask
            </button>
          </div>
        </form>
      </main>

      {/* Right Drawer: Source Chunk Inspector */}
      {activeCitation && (
        <aside className="flex w-80 flex-col border-l border-zinc-800 bg-zinc-900/50 p-4">
          <div className="flex items-center justify-between border-b border-zinc-800 pb-3">
            <h2 className="text-sm font-semibold text-zinc-200">
              Source [{activeCitation.index}] Inspector
            </h2>
            <button
              type="button"
              onClick={() => setActiveCitation(null)}
              className="rounded p-1 text-zinc-400 hover:bg-zinc-800"
            >
              <X className="h-4 w-4" />
            </button>
          </div>

          <div className="mt-4 space-y-3 text-xs">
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
              <span className="text-zinc-500">Retrieved Chunk</span>
              <div className="mt-1.5 rounded-lg border border-zinc-800 bg-zinc-950 p-3 leading-relaxed text-zinc-300">
                {activeCitation.snippet}
              </div>
            </div>
          </div>
        </aside>
      )}
    </div>
  );
}
