"use client";

import { useEffect, useState } from "react";
import { Activity, ChevronDown, FileJson, MessageSquareWarning, Play, ThumbsDown, ThumbsUp } from "lucide-react";
import { apiJson, apiRequest, failureFrom, jsonBody } from "@/components/workspace/api";
import type { Notebook } from "@/components/workspace/types";
import { parseCustomEvalQueriesJson } from "./evalCustomPayload";
import { evalCorpusKey, evidenceLabel, outcomeLabel, retrievalScores, summarizeEvalCoverage, type EvalReportData } from "./evalSummary";

interface EvalRun {
  id: string;
  provider: string;
  rerankEnabled: boolean;
  topK: number;
  recallAtK: number;
  meanReciprocalRank: number;
  avgRetrievalMs: number;
  faithfulnessScore?: number | null;
  citationAccuracy?: number | null;
  report: EvalReportData | null;
  createdAtUtc: string;
}

interface FeedbackSampleItem {
  id: string;
  messageId: string;
  sessionId: string;
  notebookId: string;
  vote: string;
  comment?: string | null;
  updatedAtUtc: string;
  query?: string | null;
}

const PIPELINES = [
  { id: "VectorOnly", label: "Vector-Only", detail: "Cosine similarity over chunk embeddings." },
  { id: "HybridRrf", label: "Hybrid RRF", detail: "Vector and accent-insensitive full-text retrieval." },
  { id: "TreeRerank", label: "Tree + Hybrid RRF + Cross-Encoder", detail: "Tree summaries, scoped evidence and Cross-Encoder relevance ranking." },
  { id: "FullPipeline", label: "Full Pipeline (Agent + Table)", detail: "End-to-end Full Context, Structured Tables, and Agent Retrieval." },
] as const;

const percent = (value?: number | null) => value == null ? "—" : `${(value * 100).toFixed(1)}%`;
const fixed = (value?: number | null) => value == null ? "—" : value.toFixed(3);
const latency = (value?: number | null) => value == null ? "—" : `${value.toLocaleString(undefined, { maximumFractionDigits: 1 })} ms`;

function runLabel(run: EvalRun) {
  const pipeline = PIPELINES.find((item) => item.id === run.report?.pipeline);
  if (pipeline) return pipeline.label;
  return run.rerankEnabled ? "Default · reranker enabled" : "Default";
}

function comparableProviders(runs: EvalRun[], reference: EvalRun) {
  const matched = runs.filter((run) => run.report?.pipeline === reference.report?.pipeline && evalCorpusKey(run) === evalCorpusKey(reference));
  return matched.filter((run, index) => matched.findIndex((other) => other.provider === run.provider
    && other.report?.chatModel === run.report?.chatModel && other.report?.embeddingModel === run.report?.embeddingModel) === index);
}

export function EvalPanel() {
  const [runs, setRuns] = useState<EvalRun[]>([]);
  const [expanded, setExpanded] = useState<string>();
  const [running, setRunning] = useState(false);
  const [progressLabel, setProgressLabel] = useState<string | null>(null);
  const [pipeline, setPipeline] = useState("Default");
  const [topK, setTopK] = useState(5);
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [evalNotebookId, setEvalNotebookId] = useState("");
  const [customJson, setCustomJson] = useState("");
  const [error, setError] = useState<string>();
  const [feedbackFilter, setFeedbackFilter] = useState<"down" | "all">("down");
  const [feedbackItems, setFeedbackItems] = useState<FeedbackSampleItem[]>([]);
  const [selectedFeedback, setSelectedFeedback] = useState<Record<string, { expectedSourceFile: string; keywords: string }>>({});
  const [runningReviewed, setRunningReviewed] = useState(false);

  useEffect(() => {
    const request = new AbortController();
    void apiJson<EvalRun[]>("/api/eval/runs", { signal: request.signal }).then((data) => {
      setRuns(data);
      setExpanded(data[0]?.id);
    }).catch((failure) => { if (!request.signal.aborted) setError(failureFrom(failure).message); });
    void apiJson<Notebook[]>("/api/notebooks", { signal: request.signal })
      .then((items) => { if (!request.signal.aborted) setNotebooks(items); })
      .catch(() => {});
    return () => request.abort();
  }, []);

  useEffect(() => {
    const request = new AbortController();
    const qs = feedbackFilter === "down" ? "?vote=down&limit=25" : "?limit=25";
    void apiJson<FeedbackSampleItem[]>(`/api/chat/feedback${qs}`, { signal: request.signal })
      .then((items) => {
        if (!request.signal.aborted) setFeedbackItems(items);
      })
      .catch(() => {
        // Non-blocking: feedback list may be empty or unavailable on older backends.
      });
    return () => request.abort();
  }, [feedbackFilter]);

  async function evaluate() {
    const parsedCustom = parseCustomEvalQueriesJson(customJson);
    if (parsedCustom.error) {
      setError(parsedCustom.error);
      return;
    }
    setRunning(true);
    setProgressLabel("Starting…");
    setError(undefined);
    try {
      const qs = new URLSearchParams({ pipeline, topK: String(topK) });
      if (evalNotebookId) qs.set("notebookId", evalNotebookId);
      const response = await apiRequest(`/api/eval/run/stream?${qs.toString()}`, jsonBody(parsedCustom.queries));
      const reader = response.body?.pipeThrough(new TextDecoderStream()).getReader();
      if (reader) {
        let buffer = "";
        try {
          for (;;) {
            const next = await reader.read();
            if (next.done) break;
            buffer += next.value.replace(/\r\n/g, "\n");
            const frames = buffer.split("\n\n");
            buffer = frames.pop() ?? "";
            for (const frame of frames) {
              const data = frame.split("\n").filter((line) => line.startsWith("data:")).map((line) => line.slice(5).trimStart()).join("\n");
              if (!data) continue;
              const event = JSON.parse(data) as { type: string; completed?: number; total?: number; error?: string };
              if (event.type === "progress" && event.completed != null && event.total != null) {
                setProgressLabel(`Evaluating ${event.completed}/${event.total}…`);
              } else if (event.type === "error") {
                throw new Error(event.error ?? "Evaluation failed.");
              }
            }
          }
        } finally {
          await reader.cancel().catch(() => {});
          reader.releaseLock();
        }
      }
      const data = await apiJson<EvalRun[]>("/api/eval/runs");
      setRuns(data);
      setExpanded(data[0]?.id);
    } catch (failure) {
      setError(failureFrom(failure).message);
    } finally {
      setRunning(false);
      setProgressLabel(null);
    }
  }

  function toggleFeedbackSelection(item: FeedbackSampleItem) {
    setSelectedFeedback((prev) => {
      if (prev[item.id]) {
        const next = { ...prev };
        delete next[item.id];
        return next;
      }
      return { ...prev, [item.id]: { expectedSourceFile: "", keywords: "" } };
    });
  }

  async function runReviewedEval() {
    const entries = Object.entries(selectedFeedback).filter(([, cfg]) => cfg.expectedSourceFile.trim().length > 0);
    if (entries.length === 0) {
      setError("Select at least one feedback item and specify its expected source filename.");
      return;
    }
    setRunningReviewed(true);
    setError(undefined);
    try {
      const payload = entries.map(([feedbackId, cfg]) => ({
        feedbackId,
        expectedSourceFile: cfg.expectedSourceFile.trim(),
        expectedKeywords: cfg.keywords.split(",").map((k) => k.trim()).filter(Boolean),
      }));
      await apiJson(`/api/eval/feedback/run?pipeline=${encodeURIComponent(pipeline)}`, jsonBody(payload));
      const data = await apiJson<EvalRun[]>("/api/eval/runs");
      setRuns(data);
      setExpanded(data[0]?.id);
      setSelectedFeedback({});
    } catch (failure) {
      setError(failureFrom(failure).message);
    } finally {
      setRunningReviewed(false);
    }
  }

  const latest = runs[0];
  const benchmark = runs.find((run) => PIPELINES.some((type) => type.id === run.report?.pipeline));
  const total = latest?.report?.totalQueries ?? 0;
  const coverage = summarizeEvalCoverage(latest?.report);
  const providers = latest ? comparableProviders(runs, latest) : [];
  const active = latest?.report?.rerankedCases;
  const fallback = latest?.report?.rerankFallbackCases;
  const selectedIds = Object.keys(selectedFeedback);
  const scores = retrievalScores(latest);
  const metrics = latest?.report?.retrieval;
  const cards: { label: string; value: string; scored?: number; detail?: string; warn?: boolean }[] = [
    {
      label: `Recall@${latest?.topK ?? 5}`,
      value: percent(scores.recall),
      scored: metrics?.recallAtK.count,
      detail: metrics ? `Final sources ${percent(metrics.sourceCoverage.value)} · Facts ${percent(metrics.factCoverage.value)}` : undefined,
    },
    {
      label: metrics ? `MRR@${latest.topK}` : "MRR",
      value: fixed(scores.mrr),
      scored: metrics?.mrrAtK.count,
      detail: metrics ? `Recovery ${percent(metrics.recoveryCoverage.value)} · Refusals ${percent(metrics.refusalAccuracy.value)}` : undefined,
    },
    {
      label: "Faithfulness (LLM-as-Judge)",
      value: percent(latest?.faithfulnessScore),
      scored: coverage.judgedCases,
      detail: coverage.judgeCoverage != null && total > 0 ? `Judge coverage ${percent(coverage.judgeCoverage)}` : undefined,
      warn: coverage.lowCoverage,
    },
    {
      label: "Citation Accuracy",
      value: percent(latest?.citationAccuracy),
      scored: coverage.judgedCases,
      detail: coverage.citationRecall != null ? `Citation recall ${percent(coverage.citationRecall)}` : undefined,
    },
    {
      label: "Answer Relevancy",
      value: percent(latest?.report?.answerRelevancy),
      detail: latest?.report?.pipeline ? `Pipeline: ${latest.report.pipeline}` : undefined,
    },
    { label: "Avg Retrieval Latency", value: latency(latest?.avgRetrievalMs) },
    { label: "Reranker Active / Fallback", value: total && active != null && fallback != null ? `${percent(active / total)} / ${percent(fallback / total)}` : "—" },
  ];

  return (
    <div className="mx-auto flex w-full min-w-0 max-w-7xl flex-col gap-4 bg-background px-3 py-4 text-foreground sm:gap-6 sm:px-6 sm:py-6">
      <div className="flex min-w-0 flex-wrap items-center justify-between gap-2">
        <span className="inline-flex items-center gap-1.5 font-mono text-xs text-ws-muted"><Activity size={14} className="text-tone-indigo" />
          {latest ? `${latest.provider} · ${total} cases` : "Evaluation"}
        </span>
        <div className="flex flex-wrap gap-2">
          <select className="ws-field max-w-56 py-1.5 text-xs" aria-label="Evaluation pipeline" value={pipeline}
            onChange={(event) => setPipeline(event.target.value)}>
            <option value="Default">Default pipeline</option>
            {PIPELINES.map((item) => <option value={item.id} key={item.id}>{item.label}</option>)}
          </select>
          <select className="ws-field py-1.5 font-mono text-xs tabular-nums" aria-label="Top K" value={topK}
            onChange={(event) => setTopK(Number(event.target.value))}>
            <option value={3}>Top-3</option>
            <option value={5}>Top-5</option>
            <option value={10}>Top-10</option>
          </select>
          {notebooks.length > 0 && (
            <select className="ws-field max-w-48 py-1.5 text-xs" aria-label="Evaluation notebook scope" value={evalNotebookId}
              onChange={(event) => setEvalNotebookId(event.target.value)}>
              <option value="">All tenant notebooks</option>
              {notebooks.map((nb) => <option value={nb.id} key={nb.id}>{nb.title}</option>)}
            </select>
          )}
          <button type="button" className="ws-button ws-primary" disabled={running || runningReviewed} onClick={() => void evaluate()}>
            <Play size={13} /> {running ? (progressLabel ?? "Running Evaluation…") : customJson.trim() ? "Run Custom Eval" : "Run Evaluation"}
          </button>
        </div>
      </div>
      <details className="ws-card p-3 text-xs">
        <summary className="flex cursor-pointer list-none items-center justify-between gap-2 font-medium text-foreground">
          <span className="inline-flex items-center gap-1.5">
            <FileJson size={14} className="text-tone-indigo" /> Custom Eval Suite (JSON)
            {customJson.trim() && <span className="rounded border border-indigo-500/40 bg-indigo-500/10 px-1.5 py-0.5 font-mono text-[10px] text-tone-indigo">Custom active</span>}
          </span>
          <ChevronDown size={14} className="text-ws-muted" />
        </summary>
        <div className="mt-3 space-y-2">
          <p className="text-ws-muted">
            Paste or load a v2 <code className="font-mono">EvalQuery[]</code> JSON payload (supporting <code className="font-mono">requiredSources</code>, <code className="font-mono">facts</code>, and <code className="font-mono">expectRefusal</code>). Leave empty to run the built-in default suite.
          </p>
          <textarea
            rows={5}
            aria-label="Custom EvalQuery JSON"
            value={customJson}
            onChange={(event) => setCustomJson(event.target.value)}
            placeholder='[{"query":"So sánh giá TURB-900X","requiredSources":[{"documentId":"...","version":1,"facts":[{"text":"125,000","page":1}]}],"expectRefusal":false}]'
            className="ws-field w-full font-mono text-[11px]"
          />
          <div className="flex flex-wrap items-center gap-2">
            <label className="ws-button cursor-pointer">
              Load .json file
              <input
                type="file"
                accept=".json,application/json"
                className="sr-only"
                onChange={(event) => {
                  const file = event.currentTarget.files?.[0];
                  if (!file) return;
                  void file.text().then(setCustomJson);
                  event.currentTarget.value = "";
                }}
              />
            </label>
            {customJson.trim() && (
              <button type="button" onClick={() => setCustomJson("")} className="ws-button">
                Clear custom JSON
              </button>
            )}
          </div>
        </div>
      </details>
      {error && <p className="rounded-lg border border-rose-500/50 bg-rose-500/10 p-3 text-xs text-tone-rose" role="alert">{error}</p>}
      <section aria-label="Latest evaluation metrics" className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        {cards.map((metric) => (
          <article className="ws-card p-4" key={metric.label}>
            <p className="text-xs text-ws-muted">{metric.label}</p>
            <p className="mt-3 text-2xl font-semibold tracking-tight tabular-nums sm:text-3xl">{metric.value}</p>
            {metric.scored != null && total > 0 && (
              <p className={`mt-1 text-[11px] ${metric.warn ? "text-tone-amber" : "text-ws-muted"}`}>
                {metric.scored} of {total} cases scored{metric.warn ? " (coverage < 90%)" : ""}
              </p>
            )}
            {metric.detail && !metric.warn && <p className="mt-0.5 text-[11px] text-ws-muted">{metric.detail}</p>}
          </article>
        ))}
      </section>

      <section className="ws-card p-4">
        <h2 className="text-base font-semibold">Retrieval &amp; Reranking Pipeline Comparison</h2>
        <div className="mt-3 grid gap-3 lg:grid-cols-4">
          {PIPELINES.map((item) => {
            const matched = benchmark ? runs.find((run) => run.report?.pipeline === item.id && evalCorpusKey(run) === evalCorpusKey(benchmark)) : undefined;
            return <article key={item.id} className={`min-w-0 rounded-xl border bg-ws-rail p-3 ${item.id === "TreeRerank" || item.id === "FullPipeline" ? "border-indigo-500/70" : "border-ws-line"}`}>
              <h3 className="text-sm font-medium">{item.label}</h3>
              <p className="mt-1 text-xs leading-relaxed text-ws-muted">{item.detail}</p>
              {matched ? <>
                <p className="mt-2 break-words font-mono text-[11px] text-tone-indigo">{matched.provider}{matched.report?.chatModel ? ` · ${matched.report.chatModel}` : ""}</p>
                <dl className="mt-3 grid grid-cols-2 gap-2 border-t border-ws-line pt-2 text-xs tabular-nums">
                  {[
                    [`Recall@${matched.topK}`, percent(retrievalScores(matched).recall)],
                    ["MRR", fixed(retrievalScores(matched).mrr)],
                    ["Faithfulness", percent(matched.faithfulnessScore)],
                    ["Relevancy", percent(matched.report?.answerRelevancy)],
                  ].map(([name, value]) => <div key={name}><dt className="text-ws-muted">{name}</dt><dd className="mt-0.5 font-mono">{value}</dd></div>)}
                </dl>
              </> : <p className="mt-3 text-xs text-ws-muted">No comparable run yet.</p>}
            </article>;
          })}
        </div>
      </section>

      <section aria-label="Feedback triage and reviewed evaluation" className="ws-card p-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            <MessageSquareWarning size={15} className="text-tone-indigo" />
            <h2 className="text-base font-semibold">Feedback Triage &amp; Reviewed Eval</h2>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <select
              aria-label="Filter feedback votes"
              value={feedbackFilter}
              onChange={(e) => setFeedbackFilter(e.target.value as "down" | "all")}
              className="ws-field py-1 text-xs"
            >
              <option value="down">Downvoted only</option>
              <option value="all">All feedback</option>
            </select>
            <button
              type="button"
              disabled={runningReviewed || running || selectedIds.length === 0}
              onClick={() => void runReviewedEval()}
              className="ws-button ws-primary"
            >
              <Play size={13} /> {runningReviewed ? "Running Reviewed Eval…" : `Run Reviewed Eval (${selectedIds.length})`}
            </button>
          </div>
        </div>
        {feedbackItems.length === 0 ? (
          <p className="mt-3 text-xs text-ws-muted">No user feedback samples yet. Upvote or downvote chat answers to build regression eval cases.</p>
        ) : (
          <div className="mt-3 space-y-2">
            {feedbackItems.map((item) => {
              const checked = Boolean(selectedFeedback[item.id]);
              const cfg = selectedFeedback[item.id];
              return (
                <div key={item.id} className="rounded-lg border border-ws-line bg-ws-rail p-3 text-xs">
                  <div className="flex items-start gap-2">
                    <input
                      type="checkbox"
                      aria-label={`Select feedback ${item.query ?? item.id}`}
                      checked={checked}
                      disabled={!item.query}
                      onChange={() => toggleFeedbackSelection(item)}
                      className="mt-0.5 size-3.5 shrink-0 accent-indigo-500"
                    />
                    <div className="min-w-0 flex-1">
                      <div className="flex flex-wrap items-center gap-2">
                        <span className={`inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-[10px] font-medium ${item.vote === "down" ? "bg-rose-500/15 text-tone-rose" : "bg-emerald-500/15 text-tone-emerald"}`}>
                          {item.vote === "down" ? <ThumbsDown size={11} /> : <ThumbsUp size={11} />} {item.vote}
                        </span>
                        <span className="break-words font-medium text-foreground">{item.query ?? "(Unlinked message)"}</span>
                      </div>
                      {item.comment && <p className="mt-1 break-words text-ws-muted">Comment: {item.comment}</p>}
                      {checked && cfg && (
                        <div className="mt-2 grid gap-2 sm:grid-cols-2">
                          <input
                            type="text"
                            placeholder="Expected source filename (e.g. policy.pdf)"
                            value={cfg.expectedSourceFile}
                            onChange={(e) => setSelectedFeedback((prev) => ({
                              ...prev,
                              [item.id]: { ...prev[item.id], expectedSourceFile: e.target.value },
                            }))}
                            className="ws-field py-1 text-xs"
                          />
                          <input
                            type="text"
                            placeholder="Expected keywords (comma-separated, optional)"
                            value={cfg.keywords}
                            onChange={(e) => setSelectedFeedback((prev) => ({
                              ...prev,
                              [item.id]: { ...prev[item.id], keywords: e.target.value },
                            }))}
                            className="ws-field py-1 text-xs"
                          />
                        </div>
                      )}
                    </div>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </section>

      {providers.length > 1 && <section className="ws-card p-4">
        <h2 className="text-base font-semibold">Provider comparison · {runLabel(latest!)}</h2>
        <div className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {providers.map((run) => <article key={run.id} className="min-w-0 rounded-xl border border-ws-line bg-ws-rail p-3 text-xs">
            <h3 className="break-words font-medium">{run.provider}{run.report?.chatModel ? ` · ${run.report.chatModel}` : ""}</h3>
            {run.report?.embeddingModel && <p className="mt-1 break-words font-mono text-ws-muted">{run.report.embeddingModel}</p>}
            <p className="mt-2 tabular-nums">Recall {percent(retrievalScores(run).recall)} · MRR {fixed(retrievalScores(run).mrr)} · {latency(run.avgRetrievalMs)}</p>
          </article>)}
        </div>
      </section>}

      <section className="ws-card min-w-0 overflow-hidden">
        <header className="flex flex-wrap justify-between gap-2 border-b border-ws-line p-4">
          <h2 className="text-base font-semibold">Historical EvalRuns</h2>
          <span className="text-xs text-ws-muted">{runs.length} recent runs</span>
        </header>
        {runs.length === 0 && <p className="p-4 text-sm text-ws-muted">Run an evaluation after loading notebook sources.</p>}
        {runs.map((run) => (
          <article className="border-b border-ws-line last:border-b-0" key={run.id}>
            <button type="button" aria-expanded={expanded === run.id} className="flex w-full min-w-0 flex-wrap items-center justify-between gap-2 bg-ws-rail p-3 text-left text-xs hover:bg-ws-hover"
              onClick={() => setExpanded((current) => current === run.id ? undefined : run.id)}>
              <span className="flex min-w-0 items-center gap-1.5">
                <ChevronDown size={14} className={expanded === run.id ? "text-tone-indigo" : "-rotate-90 text-ws-muted"} />
                <span>{new Date(run.createdAtUtc).toLocaleString()}</span>
              </span>
              <span className="min-w-0 break-words font-mono">{run.provider}{run.report?.chatModel ? ` · ${run.report.chatModel}` : ""}</span>
              <span>{runLabel(run)}</span>
              <span className="font-mono tabular-nums">Recall {percent(retrievalScores(run).recall)} · MRR {fixed(retrievalScores(run).mrr)} · {latency(run.avgRetrievalMs)}</span>
            </button>
            {expanded === run.id && <div className="grid gap-2 px-3 py-3 md:grid-cols-2">
              <p className="col-span-full text-xs text-ws-muted">
                Case-Level Breakdown · Faithfulness {percent(run.faithfulnessScore)} · Citation Accuracy {percent(run.citationAccuracy)}
                {run.report?.answerRelevancy != null ? ` · Relevancy ${percent(run.report.answerRelevancy)}` : ""}
              </p>
              {run.report?.cases.map((item, index) => (
                <div key={index} className="rounded-lg border border-ws-line p-3 text-xs">
                  <p className="break-words font-medium">{item.query}</p>
                  <div className="mt-2 flex flex-wrap gap-x-3 gap-y-1 text-ws-muted tabular-nums">
                    <span className={item.retrieval && !item.retrieval.ranking ? "text-ws-muted" : item.hitAtK ? "text-tone-emerald" : "text-tone-rose"}>{outcomeLabel(item)}</span>
                    {item.tier && <span className="rounded border border-ws-line px-1 font-mono text-[10px]">{item.tier}</span>}
                    <span>Faithfulness {percent(item.faithfulnessScore)}</span><span>Citation {percent(item.citationAccuracy)}</span>
                    {item.answerRelevancy != null && <span>Relevancy {percent(item.answerRelevancy)}</span>}
                    {item.citationRecall != null && <span>Recall {percent(item.citationRecall)}</span>}
                    {item.groundingStatus && <span className="font-mono">{item.groundingStatus}</span>}
                    {item.topRerankScore != null && <span className="font-mono">TopScore {fixed(item.topRerankScore)}</span>}
                    {item.abstained && <span className="text-tone-amber">Abstained</span>}
                    <span>{latency(item.retrievalMs)}</span>
                    {(item.reranked || item.rerankFallback) && <span>{item.rerankFallback ? "Reranker fallback" : "Reranked"}</span>}
                  </div>
                  <p className="mt-1 break-words text-[11px] text-ws-muted">{evidenceLabel(item)}</p>
                </div>
              ))}
            </div>}
          </article>
        ))}
      </section>
    </div>
  );
}
