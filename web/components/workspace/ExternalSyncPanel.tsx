"use client";

import { useCallback, useEffect, useState } from "react";
import { Globe, Loader2, RefreshCw, ShieldAlert } from "lucide-react";
import { apiJson, failureFrom, jsonBody } from "./api";
import type { ExternalSyncSourceRecord } from "./types";

const STATUS_STYLE: Record<string, string> = {
  Active: "border-emerald-500/40 bg-emerald-500/15 text-tone-emerald",
  Partial: "border-indigo-500/40 bg-indigo-500/15 text-tone-indigo",
  AccessRevoked: "border-rose-500/45 bg-rose-500/15 text-tone-rose",
  Removed: "border-amber-500/45 bg-amber-500/15 text-tone-amber",
  Failed: "border-rose-500/45 bg-rose-500/15 text-tone-rose",
};

export function ExternalSyncPanel({
  notebookId,
  disabled,
  onSynced,
  onFailure,
}: {
  notebookId: string;
  disabled?: boolean;
  onSynced: () => Promise<void> | void;
  onFailure: (error: unknown) => void;
}) {
  const [mode, setMode] = useState<"url" | "sitemap">("url");
  const [url, setUrl] = useState("");
  const [syncing, setSyncing] = useState(false);
  const [sources, setSources] = useState<ExternalSyncSourceRecord[]>([]);
  const [loadedNotebookId, setLoadedNotebookId] = useState<string>("");
  const [notice, setNotice] = useState<{ tone: "ok" | "err"; text: string } | null>(null);
  const loading = Boolean(notebookId) && loadedNotebookId !== notebookId;

  const fetchSources = useCallback(async (nbId: string, signal?: AbortSignal) => {
    const data = await apiJson<ExternalSyncSourceRecord[]>(
      `/api/sync/sources?notebookId=${encodeURIComponent(nbId)}`,
      { signal },
    );
    if (!signal?.aborted) {
      setSources(data);
      setLoadedNotebookId(nbId);
    }
  }, []);

  useEffect(() => {
    if (!notebookId) return;
    const controller = new AbortController();
    void apiJson<ExternalSyncSourceRecord[]>(
      `/api/sync/sources?notebookId=${encodeURIComponent(notebookId)}`,
      { signal: controller.signal },
    ).then((data) => {
      if (!controller.signal.aborted) {
        setSources(data);
        setLoadedNotebookId(notebookId);
      }
    }).catch((err) => {
      if (!controller.signal.aborted) {
        setLoadedNotebookId(notebookId);
        onFailure(err);
      }
    });
    return () => controller.abort();
  }, [notebookId, onFailure]);

  async function runSync(targetUrl: string, targetMode: "url" | "sitemap") {
    const trimmed = targetUrl.trim();
    if (!trimmed || !notebookId || syncing || disabled) return;
    setSyncing(true);
    setNotice(null);
    try {
      const endpoint = targetMode === "sitemap" ? "/api/sync/sitemap" : "/api/sync/url";
      const payload = targetMode === "sitemap"
        ? { sitemapUrl: trimmed, notebookId, maxItems: 10 }
        : { url: trimmed, notebookId };
      const outcome = await apiJson<{ status: string; items?: { deduplicated?: boolean }[] }>(
        endpoint,
        jsonBody(payload),
      );
      const count = outcome.items?.length ?? 0;
      const deduped = outcome.items?.every((i) => i.deduplicated) && count > 0;
      setNotice({
        tone: "ok",
        text: deduped
          ? `Up to date (${outcome.status} · unchanged content skipped).`
          : `Synced ${count} item(s) · status: ${outcome.status}.`,
      });
      setUrl("");
      await fetchSources(notebookId);
      await onSynced();
    } catch (err) {
      const fail = failureFrom(err);
      setNotice({
        tone: "err",
        text: fail.code === "ssrf_blocked" ? `SSRF Blocked: ${fail.message}` : fail.message,
      });
    } finally {
      setSyncing(false);
    }
  }

  return (
    <aside aria-label="External web sync" className="flex h-full min-h-0 min-w-0 flex-col gap-3 overflow-hidden border-r border-ws-line bg-ws-rail px-4 py-4">
      <header className="flex items-center justify-between gap-2">
        <h2 className="flex items-center gap-1.5 text-sm font-medium">
          <Globe size={14} className="text-tone-indigo" /> Web Sync
        </h2>
        <div role="group" aria-label="Sync mode" className="inline-flex rounded-md border border-ws-line bg-ws-card p-0.5 text-[11px]">
          <button
            type="button"
            aria-pressed={mode === "url"}
            onClick={() => setMode("url")}
            className={`rounded px-2 py-0.5 ${mode === "url" ? "bg-primary text-white" : "text-ws-muted hover:text-foreground"}`}
          >
            URL
          </button>
          <button
            type="button"
            aria-pressed={mode === "sitemap"}
            onClick={() => setMode("sitemap")}
            className={`rounded px-2 py-0.5 ${mode === "sitemap" ? "bg-primary text-white" : "text-ws-muted hover:text-foreground"}`}
          >
            Sitemap
          </button>
        </div>
      </header>

      <form
        className="flex flex-col gap-2 rounded-xl border border-ws-line bg-ws-card p-2.5"
        onSubmit={(event) => {
          event.preventDefault();
          void runSync(url, mode);
        }}
      >
        <input
          type="url"
          required
          aria-label={mode === "sitemap" ? "XML sitemap URL" : "External page URL"}
          placeholder={mode === "sitemap" ? "https://docs.example.com/sitemap.xml" : "https://example.com/article"}
          value={url}
          onChange={(event) => setUrl(event.target.value)}
          disabled={syncing || disabled}
          className="ws-field py-1.5 font-mono text-xs"
        />
        <button
          type="submit"
          disabled={syncing || disabled || !url.trim() || !notebookId}
          className="ws-button ws-primary w-full justify-center"
        >
          {syncing ? <Loader2 size={13} className="animate-spin" /> : <RefreshCw size={13} />}
          {syncing ? "Syncing…" : mode === "sitemap" ? "Sync XML Sitemap" : "Sync URL"}
        </button>
      </form>

      {notice && (
        <div
          role={notice.tone === "err" ? "alert" : "status"}
          className={`flex items-start gap-1.5 rounded-lg border p-2 text-xs ${
            notice.tone === "err"
              ? "border-rose-500/50 bg-rose-500/10 text-tone-rose"
              : "border-emerald-500/40 bg-emerald-500/10 text-tone-emerald"
          }`}
        >
          {notice.tone === "err" && <ShieldAlert size={14} className="mt-0.5 shrink-0" />}
          <span className="min-w-0 flex-1 break-words">{notice.text}</span>
        </div>
      )}

      <div className="min-h-0 flex-1 space-y-2 overflow-y-auto pb-2">
        {loading && sources.length === 0 && <p className="text-xs text-ws-muted">Loading synced sources…</p>}
        {!loading && sources.length === 0 && (
          <p className="rounded-xl border border-ws-line bg-ws-card p-3 text-xs text-ws-muted">
            No external web sources yet. Public HTTPS URLs and XML sitemaps are fetched with per-hop SSRF validation.
          </p>
        )}
        {sources.map((src) => (
          <section key={src.id} className="rounded-xl border border-ws-line bg-ws-card p-2.5 text-xs">
            <div className="flex items-start justify-between gap-2">
              <p className="min-w-0 flex-1 break-all font-mono text-[11px]" title={src.rootUrl}>
                {src.rootUrl}
              </p>
              <button
                type="button"
                aria-label={`Re-sync ${src.rootUrl}`}
                disabled={syncing || disabled}
                onClick={() => void runSync(src.rootUrl, src.kind === "Sitemap" ? "sitemap" : "url")}
                className="shrink-0 rounded p-1 text-ws-muted hover:bg-ws-hover hover:text-tone-indigo disabled:opacity-40"
              >
                <RefreshCw size={12} />
              </button>
            </div>
            <div className="mt-1.5 flex flex-wrap items-center gap-1.5 text-[10px]">
              <span className={`rounded border px-1.5 py-0.5 font-medium ${STATUS_STYLE[src.status] ?? "border-ws-line text-ws-muted"}`}>
                {src.status}
              </span>
              <span className="rounded bg-ws-hover px-1.5 py-0.5 font-mono text-ws-muted">
                {src.kind} · {src.items.length} item(s)
              </span>
              <span className="font-mono text-ws-muted tabular-nums">
                every {src.syncIntervalMinutes}m
              </span>
            </div>
            {src.lastError && <p className="mt-1 break-words text-[11px] text-tone-rose">{src.lastError}</p>}
          </section>
        ))}
      </div>
    </aside>
  );
}
