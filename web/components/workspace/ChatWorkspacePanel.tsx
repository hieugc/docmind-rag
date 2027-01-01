"use client";

import { TruncatedSourceBanner } from "./TruncatedSourceBanner";

import { useEffect, useRef, useState } from "react";
import Link from "next/link";
import { ArrowUpRight, BookmarkPlus, ChevronDown, Headphones, Send, ShieldAlert, Sparkles, Square, ThumbsDown, ThumbsUp, X } from "lucide-react";
import { apiJson, formatCitationLabel, jsonBody, partitionReferencedCitations } from "./api";
import { CitedMarkdown } from "./CitedMarkdown";
import { EvidenceStatusBadge } from "./EvidenceStatusBadge";
import { Mindmap } from "./Mindmap";
import type { AudioOverview, Citation, EvidenceLocation, Message, RetrievalMode, SourceScope, StudioArtifact, WorkspaceFailure } from "./types";

const STUDIO = [
  { title: "Briefing Doc", type: 0, serverType: "Summary" },
  { title: "FAQ", type: 1, serverType: "Faq" },
  { title: "Study Guide", type: 2, serverType: "StudyGuide" },
  { title: "Mindmap", type: 3, serverType: "Mindmap" },
] as const;
const PROMPTS = ["What is the remote work policy?", "What is the P1 incident SLA?", "Summarize the selected sources."];

export function ChatWorkspacePanel({ notebookId, messages, scope, busy, failure, authReady, retrievalMode = "Fast", onRetrievalModeChange, onSend, onStop, onDismissFailure, onVote, onCitation, onPin, onAudio, onFailure }: {
  notebookId: string; messages: Message[]; scope: SourceScope; busy: boolean; failure?: WorkspaceFailure;
  authReady: boolean; retrievalMode?: RetrievalMode; onRetrievalModeChange?: (mode: RetrievalMode) => void;
  onSend: (text: string) => Promise<boolean> | void; onStop?: () => void; onDismissFailure?: () => void;
  onVote?: (messageId: string, rating: "up" | "down") => Promise<void>;
  onCitation: (citation: Citation, all: Citation[]) => void;
  onPin: (text: string, citations?: Citation[]) => Promise<void>; onAudio: (audio: AudioOverview) => void; onFailure: (error: unknown) => void;
}) {
  const [tab, setTab] = useState<number | null>(null);
  const [query, setQuery] = useState("");
  const [artifacts, setArtifacts] = useState<StudioArtifact[]>([]);
  const [pending, setPending] = useState(false);
  const [pinned, setPinned] = useState<Set<string>>(new Set());
  const [expandedCitations, setExpandedCitations] = useState<Set<string>>(new Set());
  const scrollBox = useRef<HTMLDivElement>(null);
  const stickToBottom = useRef(true);
  const end = useRef<HTMLDivElement>(null);
  const generation = useRef<AbortController | null>(null);
  const selected = STUDIO.find((entry) => entry.type === tab);
  const artifact = artifacts.find((entry) => entry.type === selected?.serverType);
  const locked = !authReady || failure?.status === 401 || failure?.code === "DEMO_OFFLINE";

  useEffect(() => {
    if (tab === null && stickToBottom.current) {
      end.current?.scrollIntoView({ block: "end" });
    }
  }, [messages, tab]);

  useEffect(() => {
    const request = new AbortController();
    if (notebookId && authReady) void apiJson<StudioArtifact[]>(`/api/notebooks/${notebookId}/studio`, { signal: request.signal })
      .then(setArtifacts).catch((error) => { if (!request.signal.aborted) onFailure(error); });
    return () => { request.abort(); generation.current?.abort(); };
  }, [notebookId, authReady, onFailure]);

  async function generate(audio = false) {
    if (!notebookId || !scope.documentIds.length || pending || locked || (!audio && !selected)) return;
    const request = new AbortController();
    generation.current = request;
    setPending(true);
    try {
      const base = `/api/notebooks/${notebookId}`;
      if (audio) onAudio(await apiJson<AudioOverview>(`${base}/audio-overview`, { ...jsonBody(scope), signal: request.signal }));
      else {
        const item = await apiJson<StudioArtifact>(`${base}/studio`, { ...jsonBody({ type: selected!.type, ...scope }), signal: request.signal });
        setArtifacts((current) => [item, ...current]);
      }
    } catch (error) {
      onFailure(error);
    } finally {
      if (generation.current === request) setPending(false);
    }
  }

  async function pin(id: string, text: string, citations?: Citation[]) {
    try {
      await onPin(text, citations);
      setPinned((current) => new Set(current).add(id));
    } catch (error) {
      onFailure(error);
    }
  }

  return (
    <main data-tour="ws-chat" aria-label="Chat workspace" className="flex h-full min-h-0 min-w-0 flex-col bg-background">
      <div className="border-b border-ws-line bg-ws-card px-3 sm:px-5">
        <nav aria-label="Chat and Studio" className="flex flex-wrap items-center gap-x-3 gap-y-0">
          <button type="button" aria-pressed={tab === null} onClick={() => setTab(null)}
            className={`min-h-10 border-b-2 text-xs ${tab === null ? "border-indigo-500" : "border-transparent text-ws-muted"}`}>Chat</button>
          {STUDIO.map((entry) => <button type="button" key={entry.type} aria-pressed={tab === entry.type}
            onClick={() => setTab(entry.type)} className={`min-h-10 border-b-2 text-xs ${tab === entry.type ? "border-indigo-500" : "border-transparent text-ws-muted"}`}>
            {entry.title}
          </button>)}
          <button type="button" disabled={pending || locked || !scope.documentIds.length} className="my-1 flex items-center gap-1 text-xs text-tone-indigo"
            onClick={() => void generate(true)}><Headphones size={13} /> Audio Overview</button>
        </nav>
      </div>
      {failure && failure.code !== "DEMO_OFFLINE" && (
        <div role="alert" className="mx-3 mt-3 flex flex-wrap items-start gap-2 rounded-xl border border-rose-500/60 bg-rose-500/10 p-3 text-xs text-tone-rose sm:mx-5">
          <ShieldAlert size={16} className="shrink-0" />
          <span className="min-w-0 flex-1 break-words">
            {failure.status === 429 && <strong>HTTP 429 · Quota reached. </strong>}
            {failure.message} {failure.resetAtUtc && `Resets ${new Date(failure.resetAtUtc).toLocaleString()}.`}
          </span>
          {(failure.status === 401 || failure.status === 429) && <Link href="/invite" className="font-medium underline">Use invite token</Link>}
          {onDismissFailure && (
            <button type="button" aria-label="Dismiss error" onClick={onDismissFailure} className="rounded p-0.5 hover:bg-rose-500/20">
              <X size={14} />
            </button>
          )}
        </div>
      )}

      {selected ? (
        <div className="min-h-0 flex-1 overflow-y-auto p-3 sm:p-5">
          <section className="ws-card min-w-0 overflow-hidden">
            <header className="flex flex-wrap items-center justify-between gap-2 border-b border-ws-line p-3">
              <h2 className="text-sm font-medium">{selected.title}</h2>
              <div className="flex flex-wrap gap-1.5">
                {artifact && <button type="button" disabled={pinned.has(artifact.id)} className="ws-button"
                  onClick={() => void pin(artifact.id, artifact.content)}><BookmarkPlus size={13} /> {pinned.has(artifact.id) ? "Saved" : "Pin to Note"}</button>}
                <button type="button" className="ws-button ws-primary" disabled={pending || locked || !scope.documentIds.length}
                  onClick={() => void generate()}>{pending ? "Generating…" : artifact ? "Regenerate" : "Generate"}</button>
              </div>
            </header>
            {artifact ? (selected.serverType === "Mindmap" ? <Mindmap key={artifact.id} content={artifact.content} />
              : <div className="p-4"><CitedMarkdown content={artifact.content} /></div>)
              : <p className="p-4 text-sm text-ws-muted">Generate {selected.title} from the selected sources.</p>}
          </section>
        </div>
      ) : (
        <>
          <div
            ref={scrollBox}
            aria-live="polite"
            onScroll={() => {
              const el = scrollBox.current;
              if (!el) return;
              stickToBottom.current = el.scrollHeight - el.scrollTop - el.clientHeight < 64;
            }}
            className="min-h-0 flex-1 overflow-y-auto px-3 pt-4 sm:px-5"
          >
            <div className="mx-auto flex max-w-3xl min-w-0 flex-col gap-3">
              {messages.length === 0 && !busy && authReady && (
                <div className="ws-card mt-4 p-4 sm:p-6">
                  <Sparkles size={19} className="text-tone-indigo" />
                  <h2 className="mt-2 text-base font-semibold">Ask your notebook</h2>
                  {!scope.documentIds.length ? <p className="mt-1 text-sm text-ws-muted">Select an indexed source to start.</p> :
                    <div className="mt-3 grid gap-2">
                      {PROMPTS.map((prompt) => <button type="button" key={prompt} disabled={locked} className="ws-button justify-between text-left"
                        onClick={() => onSend(prompt)}>{prompt}<ArrowUpRight size={14} className="shrink-0" /></button>)}
                    </div>}
                </div>
              )}
              {messages.map((message) => message.role === "user" ? (
                <div key={message.id} className="max-w-[85%] self-end break-words rounded-xl border border-ws-line bg-ws-hover px-4 py-3 text-sm">{message.content}</div>
              ) : (
                <div key={message.id} className="min-w-0 space-y-2">
                  {message.metrics?.rewrittenQuery && (
                    <details className="rounded-xl border border-ws-line bg-ws-rail px-3 py-2 text-xs text-ws-muted">
                      <summary className="flex cursor-pointer list-none items-center justify-between">Rewritten Query <ChevronDown size={13} /></summary>
                      <p className="mt-1 break-words">{message.metrics.rewrittenQuery}</p>
                    </details>
                  )}
                  <TruncatedSourceBanner sources={message.metrics?.truncatedSources} />
                  <article className="ws-card p-3 sm:p-4">
                    <div className="mb-2 flex flex-wrap items-center justify-between gap-1.5">
                      <div className="flex flex-wrap items-center gap-1.5">
                        <span
                          title={message.metrics ? `${message.metrics.provider} · ${message.metrics.retrievalMs} ms${message.metrics.ttftMs != null ? ` · TTFT ${message.metrics.ttftMs} ms` : ""}${message.metrics.generationMs != null ? ` · Gen ${message.metrics.generationMs} ms` : ""}${message.metrics.fullContextUsed ? " · Full context" : message.metrics.reranked ? " · Reranked" : ""}` : "DocMind"}
                          className="inline-flex items-center gap-1 rounded border border-indigo-500/40 bg-indigo-500/10 px-2 py-0.5 text-[11px] font-medium text-tone-indigo"
                        >
                          <Sparkles size={13} /> DocMind
                        </span>
                        {message.metrics?.retrievalRounds != null && message.metrics.retrievalRounds > 1 && (
                          <span className="rounded border border-ws-line bg-ws-rail px-1.5 py-0.5 font-mono text-[10px] tabular-nums text-ws-muted">
                            {message.metrics.retrievalMode ?? "Auto"} · {message.metrics.retrievalRounds} rounds
                          </span>
                        )}
                        {message.metrics?.ttftMs != null && (
                          <span className="font-mono text-[10px] text-ws-muted tabular-nums">
                            TTFT {message.metrics.ttftMs} ms
                          </span>
                        )}
                        <EvidenceStatusBadge
                          assessment={message.metrics?.evidenceAssessment}
                          citations={message.citations}
                          onOpenLocation={(loc: EvidenceLocation) => {
                            const matched = message.citations?.find((c) => c.chunkId === loc.chunkId);
                            onCitation(matched ?? {
                              index: 1,
                              chunkId: loc.chunkId,
                              documentId: loc.documentId,
                              fileName: loc.fileName,
                              pageNumber: loc.page ?? null,
                              snippet: "",
                              score: 0,
                              sourceMeta: { page: loc.page ?? null, sheet: loc.sheet ?? null, rowStart: loc.row ?? null },
                            }, message.citations ?? []);
                          }}
                        />
                      </div>
                      {message.content && (
                        <div className="flex items-center gap-1">
                          {onVote && !busy && (
                            <>
                              <button type="button" aria-label="Helpful answer" aria-pressed={message.feedback?.vote === "up"}
                                onClick={() => void onVote(message.id, "up")}
                                className={`ws-button px-1.5 ${message.feedback?.vote === "up" ? "border-emerald-500/50 text-tone-emerald" : ""}`}>
                                <ThumbsUp size={13} />
                              </button>
                              <button type="button" aria-label="Unhelpful answer" aria-pressed={message.feedback?.vote === "down"}
                                onClick={() => void onVote(message.id, "down")}
                                className={`ws-button px-1.5 ${message.feedback?.vote === "down" ? "border-rose-500/50 text-tone-rose" : ""}`}>
                                <ThumbsDown size={13} />
                              </button>
                            </>
                          )}
                          <button type="button" className="ws-button" disabled={pinned.has(message.id)}
                            onClick={() => void pin(message.id, message.content, message.citations)}>
                            <BookmarkPlus size={13} /> {pinned.has(message.id) ? "Saved" : "Pin to Note"}
                          </button>
                        </div>
                      )}
                    </div>
                    <div className="min-w-0">
                      {message.content ? (
                        <CitedMarkdown content={message.content} citations={message.citations} onCitation={onCitation} />
                      ) : (
                        <span className="text-sm text-ws-muted">Preparing an answer…</span>
                      )}
                    </div>
                    {!!message.citations?.length && (() => {
                      const isExpanded = expandedCitations.has(message.id);
                      const { visible, uncitedCount, citedIndices, hasExplicitCitations } = partitionReferencedCitations(message.content, message.citations);
                      const shown = isExpanded
                        ? message.citations
                        : hasExplicitCitations
                          ? visible
                          : [];
                      const hiddenCount = hasExplicitCitations ? uncitedCount : message.citations.length;
                      return (
                        <div className="mt-3 flex flex-wrap items-center gap-1.5 border-t border-ws-line pt-2">
                          {shown.map((citation) => {
                            const isCited = citedIndices.has(citation.index);
                            return (
                              <button
                                type="button"
                                key={citation.index}
                                title={formatCitationLabel(citation)}
                                className={`max-w-full truncate rounded-md border px-2 py-1 font-mono text-[11px] sm:max-w-80 ${
                                  isCited
                                    ? "border-indigo-500/45 bg-indigo-500/10 text-tone-indigo hover:bg-indigo-500/20"
                                    : "border-ws-line bg-ws-hover hover:border-indigo-500"
                                }`}
                                onClick={() => onCitation(citation, message.citations!)}
                              >
                                [{citation.index}] {formatCitationLabel(citation)}
                              </button>
                            );
                          })}
                          {hiddenCount > 0 && (
                            <button
                              type="button"
                              aria-expanded={isExpanded}
                              onClick={() => setExpandedCitations((current) => {
                                const next = new Set(current);
                                if (isExpanded) next.delete(message.id);
                                else next.add(message.id);
                                return next;
                              })}
                              className="rounded-md border border-ws-line bg-ws-rail px-2 py-1 font-mono text-[11px] tabular-nums text-ws-muted hover:border-indigo-500/60 hover:text-foreground"
                            >
                              {hasExplicitCitations
                                ? (isExpanded ? "Show cited only" : `All retrieved (${message.citations.length})`)
                                : (isExpanded ? "Hide retrieved sources" : `Show retrieved sources (${message.citations.length})`)}
                            </button>
                          )}
                        </div>
                      );
                    })()}
                  </article>
                </div>
              ))}
            </div>
            <div ref={end} />
          </div>
          <form className="mx-3 my-4 flex min-w-0 items-center gap-2 rounded-xl border border-ws-line bg-ws-card p-2 sm:mx-5"
            onSubmit={(event) => {
              event.preventDefault();
              const submitted = query;
              if (!submitted.trim() || busy) return;
              stickToBottom.current = true;
              setQuery("");
              void Promise.resolve(onSend(submitted)).then((restore) => {
                if (restore) setQuery((current) => current || submitted);
              });
            }}>
            <input value={query} onChange={(event) => setQuery(event.target.value)} aria-label="Ask across selected sources"
              onKeyDown={(event) => {
                if (event.key === "Enter" && event.nativeEvent.isComposing) {
                  event.preventDefault();
                }
              }}
              disabled={locked || !scope.documentIds.length} placeholder={scope.documentIds.length ? `Ask across ${scope.selectedNodeIds?.length ?? scope.documentIds.length} selected sources…` : "Choose sources to start a chat"}
              className="min-w-0 flex-1 bg-transparent px-1.5 text-sm placeholder:text-ws-muted" />
            {onRetrievalModeChange && (
              <div
                role="group"
                aria-label="Retrieval mode"
                className="inline-flex shrink-0 items-center rounded-md border border-ws-line bg-ws-rail p-0.5 font-mono text-[11px]"
              >
                <button
                  type="button"
                  aria-pressed={retrievalMode === "Fast"}
                  disabled={busy || locked}
                  title="Fast: single-round retrieval (lowest latency)"
                  onClick={() => onRetrievalModeChange("Fast")}
                  className={`rounded px-2 py-1 transition-colors ${
                    retrievalMode === "Fast" ? "bg-primary text-white" : "text-ws-muted hover:text-foreground"
                  }`}
                >
                  Fast
                </button>
                <button
                  type="button"
                  aria-pressed={retrievalMode === "Auto"}
                  disabled={busy || locked}
                  title="Auto: bounded up to 2 rounds for cross-references and missing facts"
                  onClick={() => onRetrievalModeChange("Auto")}
                  className={`rounded px-2 py-1 transition-colors ${
                    retrievalMode === "Auto" ? "bg-primary text-white" : "text-ws-muted hover:text-foreground"
                  }`}
                >
                  Auto
                </button>
              </div>
            )}
            {busy && onStop ? (
              <button key="chat-stop-btn" type="button" onClick={onStop} className="ws-button border-rose-500/50 text-tone-rose">
                <Square size={12} /> Stop
              </button>
            ) : (
              <button key="chat-send-btn" type="submit" className="ws-button ws-primary" disabled={busy || locked || !query.trim() || !scope.documentIds.length}>
                <Send size={14} /> Send
              </button>
            )}
          </form>
        </>
      )}
    </main>
  );
}
