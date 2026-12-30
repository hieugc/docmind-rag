"use client";

import { Cpu, Database, MessageSquareCode, RefreshCw, ScanEye } from "lucide-react";
import type { ProviderCapabilityStatus, SystemSettingsSnapshot } from "../ocr-inspector/types";
import {
  computeEffectiveFullCtxPreview,
  type RoutingDrafts,
  type RoutingOverrideKey,
} from "./settingsSchema";

interface AiRoutingSectionProps {
  snapshot: SystemSettingsSnapshot;
  routing: RoutingDrafts;
  clearedRouting: ReadonlySet<RoutingOverrideKey>;
  providersList: ProviderCapabilityStatus[];
  confirmReindex: boolean;
  reindexing: boolean;
  onConfirmReindexChange: (checked: boolean) => void;
  onReindexPending: () => void;
  onProviderChange: (role: "ocr" | "chat" | "embedding", nextProvider: string) => void;
  onFieldChange: (key: RoutingOverrideKey, value: string) => void;
  onClearRole: (keys: RoutingOverrideKey[]) => void;
}

function findCapability(providersList: ProviderCapabilityStatus[], provider: string, isEmbedding = false): ProviderCapabilityStatus | undefined {
  const found = providersList.find((p) => p.provider.toLowerCase() === provider.toLowerCase());
  if (!found) return undefined;
  return isEmbedding
    ? { ...found, configured: found.embeddingConfigured ?? found.configured }
    : found;
}

function RoleBadge({ overridden, onClear }: { overridden: boolean; onClear: () => void }) {
  return (
    <div className="flex shrink-0 items-center gap-1.5">
      <span
        className={`whitespace-nowrap rounded px-1.5 py-0.5 text-[11px] font-medium ${
          overridden
            ? "border border-indigo-500/40 bg-indigo-500/15 text-tone-indigo"
            : "border border-ws-line bg-ws-hover text-ws-muted"
        }`}
      >
        {overridden ? "DB Override" : ".env default"}
      </span>
      {overridden && (
        <button type="button" onClick={onClear} className="text-[11px] text-tone-indigo hover:opacity-80">
          Clear
        </button>
      )}
    </div>
  );
}

function ProviderStatusLabel({ cap }: { cap?: ProviderCapabilityStatus }) {
  return (
    <span className={`font-mono text-[11px] ${cap?.configured ? "text-tone-emerald" : "text-tone-amber"}`}>
      {cap?.provider === "Ollama"
        ? cap.reachable ? "Ollama reachable" : "Ollama local"
        : cap?.configured ? "Key configured" : "No server key"}
    </span>
  );
}

export function AiRoutingSection({
  snapshot,
  routing,
  clearedRouting,
  providersList,
  confirmReindex,
  reindexing,
  onConfirmReindexChange,
  onReindexPending,
  onProviderChange,
  onFieldChange,
  onClearRole,
}: AiRoutingSectionProps) {
  const isRoleOverridden = (keys: RoutingOverrideKey[]) =>
    keys.some((k) => !clearedRouting.has(k) && snapshot.overrides[k] !== null && snapshot.overrides[k] !== undefined);

  const embeddingModified =
    routing.embeddingProvider !== snapshot.settings.embeddingProvider
    || routing.embeddingModel !== snapshot.settings.embeddingModel
    || clearedRouting.has("embeddingProvider")
    || clearedRouting.has("embeddingModel");
  const pendingCount = snapshot.pendingReindexCount ?? 0;

  const ocrCap = findCapability(providersList, routing.ocrProvider);
  const chatCap = findCapability(providersList, routing.chatProvider);
  const embCap = findCapability(providersList, routing.embeddingProvider, true);
  const effectiveFullCtxPreview = computeEffectiveFullCtxPreview(routing.fullContextMaxTokens, routing.chatContextWindowTokens);

  return (
    <section aria-label="AI Model Routing Hot-Switch" className="flex flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <Cpu className="size-4 text-tone-indigo" />
          <h3 className="text-sm font-semibold text-foreground">AI Model Routing (Hot-Switch)</h3>
        </div>
        <span className="text-[11px] text-ws-muted">
          API keys remain in server-side .env.local · Switch roles live without restart
        </span>
      </div>

      <div className="grid grid-cols-1 gap-4 lg:grid-cols-3">
        <article className="dm-card flex flex-col gap-3.5 p-4 sm:p-5">
          <div className="flex items-center justify-between gap-2 border-b border-ws-line pb-3">
            <div className="flex items-center gap-2.5">
              <span className="inline-flex size-8 items-center justify-center rounded-md border border-ws-line bg-ws-hover text-tone-indigo">
                <ScanEye className="size-4" />
              </span>
              <div>
                <h4 className="text-sm font-semibold text-foreground">Vision OCR Model</h4>
                <p className="text-xs text-ws-muted">PDF regions, tables &amp; formulas</p>
              </div>
            </div>
            <RoleBadge
              overridden={isRoleOverridden(["ocrProvider", "ocrModel"])}
              onClear={() => onClearRole(["ocrProvider", "ocrModel"])}
            />
          </div>

          <div className="flex flex-col gap-1.5">
            <div className="flex items-center justify-between text-xs">
              <label htmlFor="route-ocr-provider" className="font-medium text-foreground">Provider</label>
              <ProviderStatusLabel cap={ocrCap} />
            </div>
            <select
              id="route-ocr-provider"
              value={routing.ocrProvider}
              onChange={(e) => onProviderChange("ocr", e.target.value)}
              className="dm-field h-9 text-xs"
            >
              {providersList.map((p) => (
                <option key={p.provider} value={p.provider}>
                  {p.provider} {p.configured ? (p.provider === "Ollama" && p.reachable ? "(Live)" : "") : "(Missing key)"}
                </option>
              ))}
            </select>
          </div>

          <div className="flex flex-col gap-1.5">
            <label htmlFor="route-ocr-model" className="text-xs font-medium text-foreground">Model</label>
            <select
              aria-label="OCR preset model"
              value={(ocrCap?.models ?? []).includes(routing.ocrModel) ? routing.ocrModel : "__custom__"}
              onChange={(e) => { if (e.target.value !== "__custom__") onFieldChange("ocrModel", e.target.value); }}
              className="dm-field h-9 font-mono text-xs"
            >
              {(ocrCap?.models ?? []).map((m) => <option key={m} value={m}>{m}</option>)}
              <option value="__custom__">Custom model…</option>
            </select>
            <input
              id="route-ocr-model"
              type="text"
              value={routing.ocrModel}
              onChange={(e) => onFieldChange("ocrModel", e.target.value)}
              placeholder="e.g. gpt-4.1-mini"
              className="dm-field h-9 font-mono text-xs"
            />
            <span className="font-mono text-[11px] text-ws-muted">
              .env: {snapshot.defaults.ocrProvider} · {snapshot.defaults.ocrModel}
            </span>
          </div>
        </article>

        <article className="dm-card flex flex-col gap-3.5 p-4 sm:p-5">
          <div className="flex items-center justify-between gap-2 border-b border-ws-line pb-3">
            <div className="flex items-center gap-2.5">
              <span className="inline-flex size-8 items-center justify-center rounded-md border border-ws-line bg-ws-hover text-tone-indigo">
                <MessageSquareCode className="size-4" />
              </span>
              <div>
                <h4 className="text-sm font-semibold text-foreground">Chat / RAG Model</h4>
                <p className="text-xs text-ws-muted">Chat, QueryRewrite, Studio &amp; Eval</p>
              </div>
            </div>
            <RoleBadge
              overridden={isRoleOverridden(["chatProvider", "chatModel", "chatContextWindowTokens", "chatMaxOutputTokens", "fullContextMaxTokens"])}
              onClear={() => onClearRole(["chatProvider", "chatModel", "chatContextWindowTokens", "chatMaxOutputTokens", "fullContextMaxTokens"])}
            />
          </div>

          <div className="flex flex-col gap-1.5">
            <div className="flex items-center justify-between text-xs">
              <label htmlFor="route-chat-provider" className="font-medium text-foreground">Provider</label>
              <ProviderStatusLabel cap={chatCap} />
            </div>
            <select
              id="route-chat-provider"
              value={routing.chatProvider}
              onChange={(e) => onProviderChange("chat", e.target.value)}
              className="dm-field h-9 text-xs"
            >
              {providersList.map((p) => (
                <option key={p.provider} value={p.provider}>
                  {p.provider} {p.configured ? (p.provider === "Ollama" && p.reachable ? "(Live)" : "") : "(Missing key)"}
                </option>
              ))}
            </select>
          </div>

          <div className="flex flex-col gap-1.5">
            <label htmlFor="route-chat-model" className="text-xs font-medium text-foreground">Model</label>
            <select
              aria-label="Chat preset model"
              value={(chatCap?.models ?? []).includes(routing.chatModel) ? routing.chatModel : "__custom__"}
              onChange={(e) => { if (e.target.value !== "__custom__") onFieldChange("chatModel", e.target.value); }}
              className="dm-field h-9 font-mono text-xs"
            >
              {(chatCap?.models ?? []).map((m) => <option key={m} value={m}>{m}</option>)}
              <option value="__custom__">Custom model…</option>
            </select>
            <input
              id="route-chat-model"
              type="text"
              value={routing.chatModel}
              onChange={(e) => onFieldChange("chatModel", e.target.value)}
              placeholder="e.g. gpt-4o-mini"
              className="dm-field h-9 font-mono text-xs"
            />
          </div>

          <div className="grid grid-cols-3 gap-2">
            <label className="flex flex-col gap-1 text-[11px] text-ws-muted">
              <span>Context Win</span>
              <input
                type="number"
                min={0}
                max={2000000}
                value={routing.chatContextWindowTokens}
                onChange={(e) => onFieldChange("chatContextWindowTokens", e.target.value)}
                className="dm-field h-8 px-2 font-mono text-xs tabular-nums"
              />
            </label>
            <label className="flex flex-col gap-1 text-[11px] text-ws-muted">
              <span>Max Output</span>
              <input
                type="number"
                min={16}
                max={65536}
                placeholder="auto"
                value={routing.chatMaxOutputTokens}
                onChange={(e) => onFieldChange("chatMaxOutputTokens", e.target.value)}
                className="dm-field h-8 px-2 font-mono text-xs tabular-nums"
              />
            </label>
            <label className="flex flex-col gap-1 text-[11px] text-ws-muted">
              <span>FullCtx Cap</span>
              <input
                type="number"
                min={0}
                max={1000000}
                value={routing.fullContextMaxTokens}
                onChange={(e) => onFieldChange("fullContextMaxTokens", e.target.value)}
                className="dm-field h-8 px-2 font-mono text-xs tabular-nums"
              />
            </label>
          </div>
          <span className="font-mono text-[11px] text-ws-muted tabular-nums">
            Effective FullCtx: {effectiveFullCtxPreview} tokens · .env: {snapshot.defaults.chatProvider} · {snapshot.defaults.chatModel}
          </span>
        </article>

        <article className="dm-card flex flex-col gap-3.5 p-4 sm:p-5">
          <div className="flex items-center justify-between gap-2 border-b border-ws-line pb-3">
            <div className="flex items-center gap-2.5">
              <span className="inline-flex size-8 items-center justify-center rounded-md border border-ws-line bg-ws-hover text-tone-indigo">
                <Database className="size-4" />
              </span>
              <div>
                <h4 className="text-sm font-semibold text-foreground">Embedding Model (1536d)</h4>
                <p className="text-xs text-ws-muted">Vector indexing &amp; hybrid retrieval</p>
              </div>
            </div>
            <RoleBadge
              overridden={isRoleOverridden(["embeddingProvider", "embeddingModel"])}
              onClear={() => onClearRole(["embeddingProvider", "embeddingModel"])}
            />
          </div>

          <div className="flex flex-col gap-1.5">
            <div className="flex items-center justify-between text-xs">
              <label htmlFor="route-emb-provider" className="font-medium text-foreground">Provider</label>
              <ProviderStatusLabel cap={embCap} />
            </div>
            <select
              id="route-emb-provider"
              value={routing.embeddingProvider}
              onChange={(e) => onProviderChange("embedding", e.target.value)}
              className="dm-field h-9 text-xs"
            >
              {providersList.map((p) => {
                const ok = p.embeddingConfigured ?? p.configured;
                return (
                  <option key={p.provider} value={p.provider}>
                    {p.provider} {ok ? (p.provider === "Ollama" && p.reachable ? "(Live)" : "") : "(Missing key)"}
                  </option>
                );
              })}
            </select>
          </div>

          <div className="flex flex-col gap-1.5">
            <label htmlFor="route-emb-model" className="text-xs font-medium text-foreground">Model</label>
            <select
              aria-label="Embedding preset model"
              value={(embCap?.embeddingModels ?? []).includes(routing.embeddingModel) ? routing.embeddingModel : "__custom__"}
              onChange={(e) => { if (e.target.value !== "__custom__") onFieldChange("embeddingModel", e.target.value); }}
              className="dm-field h-9 font-mono text-xs"
            >
              {(embCap?.embeddingModels ?? []).map((m) => <option key={m} value={m}>{m}</option>)}
              <option value="__custom__">Custom model…</option>
            </select>
            <input
              id="route-emb-model"
              type="text"
              value={routing.embeddingModel}
              onChange={(e) => onFieldChange("embeddingModel", e.target.value)}
              placeholder="e.g. text-embedding-3-small"
              className="dm-field h-9 font-mono text-xs"
            />
            <span className="font-mono text-[11px] text-ws-muted">
              pgvector vector({snapshot.baseline.embeddingDimensions}) · .env: {snapshot.defaults.embeddingProvider} · {snapshot.defaults.embeddingModel}
            </span>
            {snapshot.activeEmbeddingSignature && (
              <span className="break-all font-mono text-[11px] text-ws-muted">
                Active space: <strong className="text-foreground">{snapshot.activeEmbeddingSignature}</strong>
              </span>
            )}
            {embeddingModified && (
              <label className="mt-1 flex items-start gap-2 rounded-md border border-amber-500/40 bg-amber-500/10 px-2.5 py-2 text-[11px] text-tone-amber">
                <input
                  type="checkbox"
                  checked={confirmReindex}
                  onChange={(e) => onConfirmReindexChange(e.target.checked)}
                  className="mt-0.5 size-3.5 shrink-0 accent-indigo-500"
                />
                <span>
                  Confirm vector-space switch (<code className="font-mono">confirmReindex</code>) — existing documents will be marked pending until re-embedded.
                </span>
              </label>
            )}
            {pendingCount > 0 && (
              <div className="mt-1 flex flex-wrap items-center justify-between gap-2 rounded-md border border-amber-500/40 bg-amber-500/10 px-2.5 py-2 text-[11px] text-tone-amber">
                <span className="tabular-nums">
                  {pendingCount} indexed {pendingCount === 1 ? "document uses" : "documents use"} another embedding space.
                </span>
                <button
                  type="button"
                  disabled={reindexing}
                  onClick={onReindexPending}
                  className="dm-button dm-primary py-1 text-[11px]"
                >
                  <RefreshCw className={`size-3 ${reindexing ? "animate-spin" : ""}`} />
                  {reindexing ? "Re-embedding…" : "Re-embed Pending"}
                </button>
              </div>
            )}
          </div>
        </article>
      </div>
    </section>
  );
}
