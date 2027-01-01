"use client";

import { useCallback, useEffect, useState } from "react";
import { FileText, Loader2, Search, Tag } from "lucide-react";
import { apiJson } from "./api";
import type { EntityLookupHit, SourceScope } from "./types";

const ENTITY_TYPES = [
  { id: "", label: "All" },
  { id: "Sku", label: "SKU" },
  { id: "Vendor", label: "Vendor" },
  { id: "Contract", label: "Contract" },
] as const;

export function EntityLookupPanel({
  notebookId,
  scope,
  onSelectHit,
  onFailure,
}: {
  notebookId: string;
  scope: SourceScope;
  onSelectHit: (hit: EntityLookupHit) => void;
  onFailure: (error: unknown) => void;
}) {
  const [query, setQuery] = useState("");
  const [entityType, setEntityType] = useState<string>("");
  const [hits, setHits] = useState<EntityLookupHit[]>([]);
  const [loading, setLoading] = useState(false);

  const search = useCallback(async (q: string, typeFilter: string, signal?: AbortSignal) => {
    if (!notebookId) return;
    setLoading(true);
    try {
      const params = new URLSearchParams();
      params.set("notebookId", notebookId);
      params.set("limit", "40");
      if (q.trim()) params.set("key", q.trim());
      if (typeFilter) params.set("type", typeFilter);
      for (const id of scope.documentIds) params.append("documentIds", id);
      const data = await apiJson<EntityLookupHit[]>(`/api/entities/lookup?${params.toString()}`, { signal });
      if (!signal?.aborted) setHits(data);
    } catch (err) {
      if (!signal?.aborted) onFailure(err);
    } finally {
      if (!signal?.aborted) setLoading(false);
    }
  }, [notebookId, onFailure, scope.documentIds]);

  useEffect(() => {
    const controller = new AbortController();
    const timer = window.setTimeout(() => {
      void search(query, entityType, controller.signal);
    }, 180);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [entityType, query, search]);

  return (
    <aside aria-label="Entity index lookup" className="flex h-full min-h-0 min-w-0 flex-col gap-2.5 overflow-hidden border-r border-ws-line bg-ws-rail px-4 py-4">
      <header className="flex items-center justify-between gap-2">
        <h2 className="flex items-center gap-1.5 text-sm font-medium">
          <Tag size={14} className="text-tone-indigo" /> Entities · {hits.length}
        </h2>
      </header>

      <div className="relative">
        <Search size={13} className="pointer-events-none absolute left-2.5 top-2.5 text-ws-muted" />
        <input
          type="search"
          aria-label="Search SKU, vendor, or contract"
          placeholder="Search SKU, vendor, contract…"
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          className="ws-field w-full py-1.5 pl-8 font-mono text-xs"
        />
      </div>

      <div role="group" aria-label="Entity type filter" className="flex flex-wrap gap-1">
        {ENTITY_TYPES.map((t) => (
          <button
            key={t.id || "all"}
            type="button"
            aria-pressed={entityType === t.id}
            onClick={() => setEntityType(t.id)}
            className={`rounded-md border px-2 py-0.5 text-[11px] ${
              entityType === t.id
                ? "border-indigo-500/60 bg-indigo-500/15 text-tone-indigo"
                : "border-ws-line bg-ws-card text-ws-muted hover:text-foreground"
            }`}
          >
            {t.label}
          </button>
        ))}
      </div>

      <div className="min-h-0 flex-1 space-y-1.5 overflow-y-auto pb-2">
        {loading && (
          <p className="flex items-center gap-1.5 text-xs text-ws-muted">
            <Loader2 size={12} className="animate-spin" /> Looking up entities…
          </p>
        )}
        {!loading && hits.length === 0 && (
          <p className="rounded-xl border border-ws-line bg-ws-card p-3 text-xs text-ws-muted">
            No indexed entities matched in the selected sources.
          </p>
        )}
        {hits.map((hit) => (
          <button
            key={hit.linkId}
            type="button"
            onClick={() => onSelectHit(hit)}
            className="w-full rounded-xl border border-ws-line bg-ws-card p-2.5 text-left text-xs transition-colors hover:border-indigo-500/60 hover:bg-ws-hover"
          >
            <div className="flex items-center justify-between gap-1.5">
              <span className="min-w-0 truncate font-mono text-[12px] font-medium text-foreground">
                {hit.displayValue}
              </span>
              <span className="shrink-0 rounded border border-indigo-500/40 bg-indigo-500/10 px-1.5 py-0.5 font-mono text-[10px] text-tone-indigo">
                {hit.entityType}
              </span>
            </div>
            {hit.vendorHint && (
              <p className="mt-0.5 truncate text-[11px] text-ws-muted">Vendor: {hit.vendorHint}</p>
            )}
            <div className="mt-1 flex flex-wrap items-center gap-1.5 text-[10px] text-ws-muted">
              <span className="inline-flex min-w-0 items-center gap-1 truncate">
                <FileText size={10} className="shrink-0" /> {hit.fileName}
              </span>
              <span className="rounded bg-ws-hover px-1 font-mono tabular-nums">v{hit.documentVersion}</span>
              {hit.pageNumber != null && (
                <span className="rounded bg-ws-hover px-1 font-mono tabular-nums">p.{hit.pageNumber}</span>
              )}
            </div>
          </button>
        ))}
      </div>
    </aside>
  );
}
