"use client";

import { useEffect, useState } from "react";
import { Activity, ChevronDown, Play } from "lucide-react";
import { apiJson, failureFrom, jsonBody } from "@/components/workspace/api";
import { summarizeEvalCoverage, type EvalReportData } from "./evalSummary";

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

const PIPELINES = [
  { id: "VectorOnly", label: "Vector-Only", detail: "Cosine similarity over chunk embeddings." },
  { id: "HybridRrf", label: "Hybrid RRF", detail: "Vector and accent-insensitive full-text retrieval." },
  { id: "TreeRerank", label: "Tree + Hybrid RRF + LlmReranker", detail: "Tree summaries, scoped evidence and LLM relevance ranking." },
] as const;

const percent = (value?: number | null) => value == null ? "—" : `${(value * 100).toFixed(1)}%`;
const fixed = (value?: number | null) => value == null ? "—" : value.toFixed(3);
const latency = (value?: number | null) => value == null ? "—" : `${value.toLocaleString(undefined, { maximumFractionDigits: 1 })} ms`;

function runLabel(run: EvalRun) {
  const pipeline = PIPELINES.find((item) => item.id === run.report?.pipeline);
  if (pipeline) return pipeline.label;
  return run.rerankEnabled ? "Default · reranker enabled" : "Default";
}

function corpus(run: EvalRun) {
  return JSON.stringify([run.topK, run.report?.cases.map((item) => [item.query, item.expectedSourceFile])]);
}

function comparableProviders(runs: EvalRun[], reference: EvalRun) {
  const matched = runs.filter((run) => run.report?.pipeline === reference.report?.pipeline && corpus(run) === corpus(reference));
  return matched.filter((run, index) => matched.findIndex((other) => other.provider === run.provider
    && other.report?.chatModel === run.report?.chatModel && other.report?.embeddingModel === run.report?.embeddingModel) === index);
}

export function EvalPanel() {
  const [runs, setRuns] = useState<EvalRun[]>([]);
  const [expanded, setExpanded] = useState<string>();
  const [running, setRunning] = useState(false);
  const [pipeline, setPipeline] = useState("Default");
  const [error, setError] = useState<string>();
  useEffect(() => {
    const request = new AbortController();
    void apiJson<EvalRun[]>("/api/eval/runs", { signal: request.signal }).then((data) => {
      setRuns(data);
      setExpanded(data[0]?.id);
    }).catch((failure) => { if (!request.signal.aborted) setError(failureFrom(failure).message); });
    return () => request.abort();
  }, []);

  async function evaluate() {
    setRunning(true);
    setError(undefined);
    try {
      await apiJson(`/api/eval/run?pipeline=${pipeline}`, jsonBody(null));
      const data = await apiJson<EvalRun[]>("/api/eval/runs");
      setRuns(data);
      setExpanded(data[0]?.id);
    } catch (failure) {
      setError(failureFrom(failure).message);
    } finally {
      setRunning(false);
    }
  }

  const latest = runs[0];
  const benchmark = runs.find((run) => PIPELINES.some((type) => type.id === run.report?.pipeline));
  const total = latest?.report?.totalQueries ?? 0;
  const coverage = summarizeEvalCoverage(latest?.report);
  const providers = latest ? comparableProviders(runs, latest) : [];
  const active = latest?.report?.rerankedCases;
  const fallback = latest?.report?.rerankFallbackCases;
  const cards: { label: string; value: string; scored?: number; detail?: string; warn?: boolean }[] = [
    { label: `Recall@${latest?.topK ?? 5}`, value: percent(latest?.recallAtK) },
    { label: "MRR", value: fixed(latest?.meanReciprocalRank) },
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
          <select className="ws-field max-w-48 py-1.5 text-xs" aria-label="Evaluation pipeline" value={pipeline}
            onChange={(event) => setPipeline(event.target.value)}>
            <option value="Default">Default pipeline</option>
            {PIPELINES.map((item) => <option value={item.id} key={item.id}>{item.label}</option>)}
          </select>
          <button type="button" className="ws-button ws-primary" disabled={running} onClick={() => void evaluate()}>
            <Play size={13} /> {running ? "Running Evaluation…" : "Run Evaluation"}
          </button>
        </div>
      </div>
      {error && <p className="rounded-lg border border-rose-500/50 bg-rose-500/10 p-3 text-xs text-tone-rose" role="alert">{error}</p>}
      <section aria-label="Latest evaluation metrics" className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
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
        <div className="mt-3 grid gap-3 lg:grid-cols-3">
          {PIPELINES.map((item) => {
            const matched = benchmark ? runs.find((run) => run.report?.pipeline === item.id && corpus(run) === corpus(benchmark)) : undefined;
            return <article key={item.id} className={`min-w-0 rounded-xl border bg-ws-rail p-3 ${item.id === "TreeRerank" ? "border-indigo-500/70" : "border-ws-line"}`}>
              <h3 className="text-sm font-medium">{item.label}</h3>
              <p className="mt-1 text-xs leading-relaxed text-ws-muted">{item.detail}</p>
              {matched ? <>
                <p className="mt-2 break-words font-mono text-[11px] text-tone-indigo">{matched.provider}{matched.report?.chatModel ? ` · ${matched.report.chatModel}` : ""}</p>
                <dl className="mt-3 grid grid-cols-2 gap-2 border-t border-ws-line pt-2 text-xs tabular-nums">
                  {[
                    [`Recall@${matched.topK}`, percent(matched.recallAtK)],
                    ["MRR", fixed(matched.meanReciprocalRank)],
                    ["Faithfulness", percent(matched.faithfulnessScore)],
                    ["Avg Latency", latency(matched.avgRetrievalMs)],
                  ].map(([name, value]) => <div key={name}><dt className="text-ws-muted">{name}</dt><dd className="mt-0.5 font-mono">{value}</dd></div>)}
                </dl>
              </> : <p className="mt-3 text-xs text-ws-muted">No comparable run yet.</p>}
            </article>;
          })}
        </div>
      </section>

      {providers.length > 1 && <section className="ws-card p-4">
        <h2 className="text-base font-semibold">Provider comparison · {runLabel(latest!)}</h2>
        <div className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {providers.map((run) => <article key={run.id} className="min-w-0 rounded-xl border border-ws-line bg-ws-rail p-3 text-xs">
            <h3 className="break-words font-medium">{run.provider}{run.report?.chatModel ? ` · ${run.report.chatModel}` : ""}</h3>
            {run.report?.embeddingModel && <p className="mt-1 break-words font-mono text-ws-muted">{run.report.embeddingModel}</p>}
            <p className="mt-2 tabular-nums">Recall {percent(run.recallAtK)} · MRR {fixed(run.meanReciprocalRank)} · {latency(run.avgRetrievalMs)}</p>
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
              <span className="font-mono tabular-nums">Recall {percent(run.recallAtK)} · MRR {fixed(run.meanReciprocalRank)} · {latency(run.avgRetrievalMs)}</span>
            </button>
            {expanded === run.id && <div className="grid gap-2 px-3 py-3 md:grid-cols-2">
              <p className="col-span-full text-xs text-ws-muted">Case-Level Breakdown · Faithfulness {percent(run.faithfulnessScore)} · Citation Accuracy {percent(run.citationAccuracy)}</p>
              {run.report?.cases.map((item, index) => (
                <div key={index} className="rounded-lg border border-ws-line p-3 text-xs">
                  <p className="break-words font-medium">{item.query}</p>
                  <div className="mt-2 flex flex-wrap gap-x-3 gap-y-1 text-ws-muted tabular-nums">
                    <span className={item.hitAtK ? "text-tone-emerald" : "text-tone-rose"}>{item.hitAtK ? "Hit" : "Miss"}</span>
                    <span>Faithfulness {percent(item.faithfulnessScore)}</span><span>Citation {percent(item.citationAccuracy)}</span>
                    {item.citationRecall != null && <span>Recall {percent(item.citationRecall)}</span>}
                    {item.groundingStatus && <span className="font-mono">{item.groundingStatus}</span>}
                    {item.topRerankScore != null && <span className="font-mono">TopScore {fixed(item.topRerankScore)}</span>}
                    {item.abstained && <span className="text-tone-amber">Abstained</span>}
                    <span>{latency(item.retrievalMs)}</span>
                    {(item.reranked || item.rerankFallback) && <span>{item.rerankFallback ? "Reranker fallback" : "Reranked"}</span>}
                  </div>
                  <p className="mt-1 break-words text-[11px] text-ws-muted">Expected {item.expectedSourceFile} · Retrieved {item.topSources.join(", ") || "—"}</p>
                </div>
              ))}
            </div>}
          </article>
        ))}
      </section>
    </div>
  );
}
