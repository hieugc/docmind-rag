"use client";

import { Fragment, useEffect, useState } from "react";
import { CheckCircle2, ChevronDown, ChevronRight, Play, Sparkles, XCircle } from "lucide-react";

const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

interface EvalCaseResult {
  query: string;
  expectedSourceFile: string;
  hitAtK: boolean;
  reciprocalRank: number;
  retrievalMs: number;
  topSources: string[];
}

interface EvalReport {
  totalQueries: number;
  topK: number;
  recallAtK: number;
  meanReciprocalRank: number;
  avgRetrievalMs: number;
  cases: EvalCaseResult[];
}

interface EvalRunItem {
  id: string;
  provider: string;
  rerankEnabled: boolean;
  topK: number;
  recallAtK: number;
  meanReciprocalRank: number;
  avgRetrievalMs: number;
  report: EvalReport;
  createdAtUtc: string;
}

function PipelineComparison({ title, run, empty }: { title: string; run: EvalRunItem | null; empty: string }) {
  return (
    <div className="rounded-md border border-zinc-800 bg-panel-low p-4">
      <h4 className="text-sm font-semibold">{title}</h4>
      {run ? (
        <dl className="mt-4 grid gap-3 text-xs tabular-nums">
          {[
            { label: `Recall@${run.topK}`, value: run.recallAtK, text: `${(run.recallAtK * 100).toFixed(1)}%` },
            { label: "Mean reciprocal rank", value: run.meanReciprocalRank, text: run.meanReciprocalRank.toFixed(3) },
          ].map((metric) => (
            <div key={metric.label} className="relative flex justify-between gap-3 pb-3">
              <dt className="text-zinc-400">{metric.label}</dt>
              <dd className="font-medium">
                {metric.text}
                <span aria-hidden="true" className="absolute inset-x-0 bottom-0 h-1.5 overflow-hidden rounded-full bg-zinc-800">
                  <span className="block h-full rounded-full bg-indigo-400" style={{ width: `${Math.min(1, Math.max(0, metric.value)) * 100}%` }} />
                </span>
              </dd>
            </div>
          ))}
          <div className="flex justify-between gap-3 border-t border-zinc-800 pt-2">
            <dt className="text-zinc-400">Average retrieval latency</dt>
            <dd className="font-medium">{run.avgRetrievalMs} ms</dd>
          </div>
        </dl>
      ) : <p className="mt-3 text-xs text-zinc-400">{empty}</p>}
    </div>
  );
}

export function EvalPanel() {
  const [runs, setRuns] = useState<EvalRunItem[]>([]);
  const [expandedRunId, setExpandedRunId] = useState<string | null>(null);
  const [isRunning, setIsRunning] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    fetch(`${API_URL}/api/eval/runs`, { credentials: "include" })
      .then(async (res) => {
        if (!active) return;
        if (!res.ok) throw new Error(`Failed to load eval runs (${res.status})`);
        const data: EvalRunItem[] = await res.json();
        setRuns(data);
        if (data.length > 0) setExpandedRunId(data[0].id);
      })
      .catch((e: unknown) => {
        if (active) setError(e instanceof Error ? e.message : "Failed to load evaluation runs");
      });
    return () => {
      active = false;
    };
  }, []);

  const handleRunEval = async () => {
    setIsRunning(true);
    setError(null);
    try {
      const res = await fetch(`${API_URL}/api/eval/run`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        credentials: "include",
        body: "null",
      });
      if (!res.ok) throw new Error(`Evaluation run failed (${res.status})`);
      const runsRes = await fetch(`${API_URL}/api/eval/runs`, { credentials: "include" });
      if (runsRes.ok) {
        const data: EvalRunItem[] = await runsRes.json();
        setRuns(data);
        if (data.length > 0) setExpandedRunId(data[0].id);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : "Evaluation failed");
    } finally {
      setIsRunning(false);
    }
  };

  const latest = runs[0] ?? null;
  const latestRrf = runs.find((r) => !r.rerankEnabled) ?? null;
  const latestRerank = runs.find((r) => r.rerankEnabled) ?? null;

  return (
    <div className="mx-auto flex w-full min-w-0 max-w-7xl flex-1 flex-col gap-5 px-4 py-6 sm:px-6 lg:py-8">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Retrieval &amp; Reranker Evaluation</h2>
          <p className="mt-1 text-sm text-zinc-400">Compare retrieval accuracy and latency with and without reranking.</p>
        </div>
        <button
          type="button"
          disabled={isRunning}
          onClick={() => void handleRunEval()}
          className="dm-button dm-primary"
        >
          <Play className="h-3.5 w-3.5" />
          {isRunning ? "Running Evaluation..." : "Run Evaluation"}
        </button>
      </div>

      {error && (
        <div role="alert" className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-300">
          {error}
        </div>
      )}

      <section aria-label="Latest evaluation metrics" className="grid grid-cols-2 gap-3 lg:grid-cols-4">
        <div className="dm-card p-4">
          <p className="text-xs text-zinc-400">Latest Recall@{latest?.topK ?? 5}</p>
          <p className="mt-1 text-2xl font-semibold tabular-nums">
            {latest ? `${(latest.recallAtK * 100).toFixed(1)}%` : "—"}
          </p>
        </div>
        <div className="dm-card p-4">
          <p className="text-xs text-zinc-400">Mean Reciprocal Rank (MRR)</p>
          <p className="mt-1 text-2xl font-semibold tabular-nums">
            {latest ? latest.meanReciprocalRank.toFixed(3) : "—"}
          </p>
        </div>
        <div className="dm-card p-4">
          <p className="text-xs text-zinc-400">Avg Retrieval Latency</p>
          <p className="mt-1 text-2xl font-semibold tabular-nums">
            {latest ? `${latest.avgRetrievalMs} ms` : "—"}
          </p>
        </div>
        <div className="dm-card p-4">
          <p className="text-xs text-zinc-400">Reranker Mode</p>
          <p className="mt-1 flex flex-wrap items-center gap-1.5 text-base font-semibold">
            <Sparkles className="size-4 shrink-0 text-indigo-400" />
            {latest ? (latest.rerankEnabled ? "RRF + Reranker" : "RRF Baseline") : "—"}
          </p>
        </div>
      </section>

      <section className="dm-card p-4 sm:p-5">
        <h3 className="mb-3 text-sm font-semibold">Pipeline Comparison</h3>
        <div className="grid gap-4 md:grid-cols-2">
          <PipelineComparison title="RRF Baseline (k = 60)" run={latestRrf} empty="No RRF-only run recorded yet." />
          <PipelineComparison title="RRF + Post-Retrieval Reranker" run={latestRerank} empty="Enable reranking with a live AI key to benchmark this pipeline." />
        </div>
      </section>

      <section className="dm-card min-w-0">
        <div className="border-b border-zinc-800 px-4 py-3">
          <h3 className="text-sm font-semibold">Evaluation Run History</h3>
        </div>
        <div className="overflow-x-auto" tabIndex={0} role="region" aria-label="Evaluation run history table">
          <table className="w-full min-w-[42rem] border-collapse text-left text-xs">
            <thead className="border-b border-zinc-800 bg-zinc-950/60 text-zinc-400">
              <tr>
                <th className="px-4 py-3 font-medium">Timestamp</th>
                <th className="px-4 py-3 font-medium">Provider</th>
                <th className="px-4 py-3 font-medium">Rerank</th>
                <th className="px-4 py-3 font-medium">Recall@K</th>
                <th className="px-4 py-3 font-medium">MRR</th>
                <th className="px-4 py-3 font-medium">Avg ms</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-zinc-800">
              {runs.map((run) => {
                const isExpanded = expandedRunId === run.id;
                return (
                  <Fragment key={run.id}>
                    <tr className="hover:bg-zinc-800/40">
                      <td className="px-4 py-3">
                        <button type="button" aria-expanded={isExpanded} onClick={() => setExpandedRunId(isExpanded ? null : run.id)} className="inline-flex items-center gap-1.5 rounded px-1 py-0.5 hover:text-indigo-300">
                          {isExpanded ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
                          {new Date(run.createdAtUtc).toLocaleString()}
                        </button>
                      </td>
                      <td className="px-4 py-3 text-zinc-300">{run.provider}</td>
                      <td className="px-4 py-3">
                        <span
                          className={`rounded px-2 py-0.5 text-[11px] ${
                            run.rerankEnabled
                              ? "bg-indigo-500/15 text-indigo-300"
                              : "bg-zinc-800 text-zinc-400"
                          }`}
                        >
                          {run.rerankEnabled ? "Enabled" : "Off"}
                        </span>
                      </td>
                      <td className="px-4 py-3 tabular-nums">{(run.recallAtK * 100).toFixed(1)}%</td>
                      <td className="px-4 py-3 tabular-nums">{run.meanReciprocalRank.toFixed(3)}</td>
                      <td className="px-4 py-3 tabular-nums">{run.avgRetrievalMs} ms</td>
                    </tr>
                    {isExpanded && run.report?.cases && (
                      <tr key={`${run.id}-cases`} className="bg-zinc-950/60">
                        <td colSpan={6} className="px-6 py-4">
                          <div className="space-y-2">
                            {run.report.cases.map((c, idx) => (
                              <div key={idx} className="flex items-center justify-between rounded-lg border border-zinc-800 bg-zinc-900 px-3 py-2">
                                <div className="flex items-center gap-2">
                                  {c.hitAtK ? (
                                    <CheckCircle2 className="h-4 w-4 shrink-0 text-emerald-400" />
                                  ) : (
                                    <XCircle className="h-4 w-4 shrink-0 text-rose-400" />
                                  )}
                                  <div>
                                    <p className="font-medium text-zinc-200">{c.query}</p>
                                    <p className="text-[11px] text-zinc-500">
                                      Expected: {c.expectedSourceFile} · Top: {c.topSources.join(", ") || "none"}
                                    </p>
                                  </div>
                                </div>
                                <div className="text-right text-[11px] tabular-nums text-zinc-400">
                                  <span>RR: {c.reciprocalRank}</span> · <span>{c.retrievalMs} ms</span>
                                </div>
                              </div>
                            ))}
                          </div>
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })}
              {runs.length === 0 && (
                <tr>
                  <td colSpan={6} className="px-4 py-8 text-center text-zinc-500">
                    No evaluation runs yet. Click &quot;Run Evaluation&quot; (after seeding sample docs) to benchmark retrieval.
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
      </section>
    </div>
  );
}
