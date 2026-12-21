"use client";

import { useEffect, useState } from "react";
import Link from "next/link";
import { Activity, ArrowLeft, CheckCircle2, ChevronDown, ChevronRight, Play, Sparkles, XCircle } from "lucide-react";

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

export default function EvalDashboardPage() {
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
    <div className="flex min-h-screen flex-col bg-zinc-950 text-zinc-100">
      <header className="flex items-center justify-between border-b border-zinc-800 bg-zinc-900/70 px-6 py-3">
        <div className="flex items-center gap-4">
          <Link
            href="/"
            className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-700 bg-zinc-800/70 px-3 py-1.5 text-xs font-medium text-zinc-200 hover:bg-zinc-800"
          >
            <ArrowLeft className="h-3.5 w-3.5" />
            Back to Workspace
          </Link>
          <div className="flex items-center gap-2">
            <Activity className="h-4 w-4 text-indigo-400" />
            <span className="text-sm font-semibold">Retrieval Evaluation Dashboard</span>
          </div>
        </div>

        <button
          type="button"
          disabled={isRunning}
          onClick={() => void handleRunEval()}
          className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-xs font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
        >
          <Play className="h-3.5 w-3.5" />
          {isRunning ? "Running Evaluation..." : "Run Evaluation"}
        </button>
      </header>

      <main className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-6 py-8">
        {error && (
          <div className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-300">
            {error}
          </div>
        )}

        {/* 4 KPI Summary Cards */}
        <section className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
          <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-4">
            <p className="text-xs text-zinc-400">Latest Recall@{latest?.topK ?? 5}</p>
            <p className="mt-1 text-2xl font-semibold tabular-nums">
              {latest ? `${(latest.recallAtK * 100).toFixed(1)}%` : "—"}
            </p>
          </div>
          <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-4">
            <p className="text-xs text-zinc-400">Mean Reciprocal Rank (MRR)</p>
            <p className="mt-1 text-2xl font-semibold tabular-nums">
              {latest ? latest.meanReciprocalRank.toFixed(3) : "—"}
            </p>
          </div>
          <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-4">
            <p className="text-xs text-zinc-400">Avg Retrieval Latency</p>
            <p className="mt-1 text-2xl font-semibold tabular-nums">
              {latest ? `${latest.avgRetrievalMs} ms` : "—"}
            </p>
          </div>
          <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-4">
            <p className="text-xs text-zinc-400">Reranker Mode</p>
            <p className="mt-1 flex items-center gap-1.5 text-lg font-semibold">
              <Sparkles className="h-4 w-4 text-indigo-400" />
              {latest ? (latest.rerankEnabled ? "RRF + Reranker" : "RRF Baseline") : "—"}
            </p>
          </div>
        </section>

        {/* Side-by-side comparison */}
        <section className="grid grid-cols-1 gap-4 md:grid-cols-2">
          <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-5">
            <h2 className="text-xs font-semibold uppercase tracking-wider text-zinc-400">RRF Baseline (k = 60)</h2>
            {latestRrf ? (
              <div className="mt-3 flex items-center justify-between text-sm tabular-nums">
                <span>Recall: <strong>{(latestRrf.recallAtK * 100).toFixed(1)}%</strong></span>
                <span>MRR: <strong>{latestRrf.meanReciprocalRank.toFixed(3)}</strong></span>
                <span>Avg: <strong>{latestRrf.avgRetrievalMs} ms</strong></span>
              </div>
            ) : (
              <p className="mt-3 text-xs text-zinc-500">No RRF-only run recorded yet.</p>
            )}
          </div>

          <div className="rounded-xl border border-zinc-800 bg-zinc-900 p-5">
            <h2 className="text-xs font-semibold uppercase tracking-wider text-indigo-300">RRF + Post-Retrieval Reranker</h2>
            {latestRerank ? (
              <div className="mt-3 flex items-center justify-between text-sm tabular-nums">
                <span>Recall: <strong>{(latestRerank.recallAtK * 100).toFixed(1)}%</strong></span>
                <span>MRR: <strong>{latestRerank.meanReciprocalRank.toFixed(3)}</strong></span>
                <span>Avg: <strong>{latestRerank.avgRetrievalMs} ms</strong></span>
              </div>
            ) : (
              <p className="mt-3 text-xs text-zinc-500">Enable Rerank:Enabled=true with a live AI key to benchmark reranking.</p>
            )}
          </div>
        </section>

        {/* Historical Runs Table */}
        <section className="overflow-hidden rounded-xl border border-zinc-800 bg-zinc-900">
          <div className="border-b border-zinc-800 px-4 py-3">
            <h2 className="text-sm font-semibold">Evaluation Run History</h2>
          </div>
          <table className="w-full border-collapse text-left text-xs">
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
                  <>
                    <tr
                      key={run.id}
                      onClick={() => setExpandedRunId(isExpanded ? null : run.id)}
                      className="cursor-pointer hover:bg-zinc-800/40"
                    >
                      <td className="px-4 py-3">
                        <span className="inline-flex items-center gap-1.5">
                          {isExpanded ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
                          {new Date(run.createdAtUtc).toLocaleString()}
                        </span>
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
                                <div className="text-right tabular-nums text-[11px] text-zinc-400">
                                  <span>RR: {c.reciprocalRank}</span> · <span>{c.retrievalMs} ms</span>
                                </div>
                              </div>
                            ))}
                          </div>
                        </td>
                      </tr>
                    )}
                  </>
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
        </section>
      </main>
    </div>
  );
}
