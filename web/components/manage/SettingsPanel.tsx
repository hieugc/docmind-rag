"use client";

import Link from "next/link";
import { useEffect, useMemo, useState } from "react";
import { Activity, Cpu, Database, Gauge, KeyRound, Layers, Lock, MessageSquareCode, Play, RotateCcw, Save, ScanEye } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import { fetchAdminSettings, resetAdminSettings, testAdminAiConfig, updateAdminSettings } from "./ocr-inspector/adminApi";
import type {
  AdminAiDiagnosticsResult,
  ProviderCapabilityStatus,
  SystemSettingsOverrides,
  SystemSettingsSnapshot,
} from "./ocr-inspector/types";

type NumericSettingKey =
  | "renderScalePx"
  | "popplerTimeoutSeconds"
  | "layoutConfidenceThreshold"
  | "regionCropPaddingPx"
  | "maxRegionsPerBatch"
  | "maxRegionsPerPage"
  | "needsReviewThreshold"
  | "visionOcrTimeoutSeconds"
  | "maxOcrParallelism"
  | "maxOcrPagesPerFile"
  | "maxOcrPagesPerDay"
  | "inspectorListLimit"
  | "maxDiagnosticsBytes"
  | "defaultMaxDocumentsPerAccount";

interface FieldDef {
  key: NumericSettingKey;
  label: string;
  hint: string;
  step: string;
  min: number;
  max: number;
  unit?: string;
}

interface FieldGroup {
  title: string;
  subtitle: string;
  icon: typeof Layers;
  fields: FieldDef[];
}

interface RoutingDrafts {
  ocrProvider: string;
  ocrModel: string;
  chatProvider: string;
  chatModel: string;
  chatContextWindowTokens: string;
  chatMaxOutputTokens: string;
  fullContextMaxTokens: string;
  embeddingProvider: string;
  embeddingModel: string;
}

type RoutingOverrideKey = keyof RoutingDrafts;

const FALLBACK_PROVIDERS: ProviderCapabilityStatus[] = [
  {
    provider: "Ollama",
    configured: true,
    reachable: false,
    baseUrlHint: "http://localhost:11434/v1",
    models: ["docmind-benchmark-vision:latest", "qwen2.5-coder:7b", "qwen2.5:1.5b"],
    embeddingModels: ["qwen3-embedding:4b"],
    embeddingConfigured: true,
  },
  {
    provider: "Gemini",
    configured: false,
    reachable: false,
    baseUrlHint: "generativelanguage.googleapis.com",
    models: ["gemini-3.5-flash-lite", "gemini-3-flash-preview", "gemini-3.8-flash"],
    embeddingModels: ["gemini-embedding-001", "text-embedding-004"],
    embeddingConfigured: false,
  },
  {
    provider: "OpenAI",
    configured: false,
    reachable: false,
    baseUrlHint: "api.openai.com",
    models: ["gpt-6-luna", "gpt-4o-mini", "gpt-4.1-mini"],
    embeddingModels: ["text-embedding-3-small", "text-embedding-3-large"],
    embeddingConfigured: false,
  },
  {
    provider: "Mock",
    configured: true,
    reachable: true,
    baseUrlHint: "deterministic-in-process",
    models: ["Mock"],
    embeddingModels: ["Mock"],
    embeddingConfigured: true,
  },
];

const GROUPS: FieldGroup[] = [
  {
    title: "Rasterization & Layout",
    subtitle: "pdftoppm & doclayout_yolo.onnx",
    icon: Layers,
    fields: [
      { key: "renderScalePx", label: "Render Scale", hint: "pdftoppm -scale-to pixel target", step: "100", min: 800, max: 4000, unit: "px" },
      { key: "popplerTimeoutSeconds", label: "Poppler Timeout", hint: "Per-page render process timeout", step: "1", min: 5, max: 120, unit: "s" },
      { key: "layoutConfidenceThreshold", label: "Layout Confidence", hint: "Minimum ONNX detection confidence", step: "0.05", min: 0.05, max: 0.95 },
      { key: "regionCropPaddingPx", label: "Crop Padding", hint: "Pixel border around detected boxes", step: "2", min: 0, max: 200, unit: "px" },
    ],
  },
  {
    title: "Vision OCR & Batching",
    subtitle: "VisionLlmOcrService & batching",
    icon: ScanEye,
    fields: [
      { key: "maxRegionsPerBatch", label: "Max Regions / Batch", hint: "Use 1 for small local Ollama VLMs", step: "1", min: 1, max: 16 },
      { key: "maxRegionsPerPage", label: "Max Regions / Page", hint: "Safety cap before failing dense pages", step: "25", min: 10, max: 2000 },
      { key: "needsReviewThreshold", label: "Needs Review Threshold", hint: "Confidence below this flags NeedsReview", step: "0.05", min: 0.05, max: 0.99 },
      { key: "visionOcrTimeoutSeconds", label: "Vision Timeout", hint: "Deadline per Vision API attempt", step: "5", min: 5, max: 300, unit: "s" },
      { key: "maxOcrParallelism", label: "Max Page Parallelism", hint: "Concurrent pages per PDF worker lease", step: "1", min: 1, max: 4 },
    ],
  },
  {
    title: "Quotas & Inspector",
    subtitle: "File caps & Admin diagnostics",
    icon: Gauge,
    fields: [
      { key: "maxOcrPagesPerFile", label: "Max Pages / File", hint: "Global OCR cap per PDF file", step: "5", min: 1, max: 500 },
      { key: "maxOcrPagesPerDay", label: "Max Pages / Day", hint: "Global daily tenant OCR cap", step: "10", min: 1, max: 10000 },
      { key: "inspectorListLimit", label: "Inspector List Limit", hint: "Max documents returned by OCR Inspector", step: "10", min: 1, max: 1000 },
      { key: "maxDiagnosticsBytes", label: "Max Diagnostics JSON", hint: "Per-page layout-debug.json byte ceiling", step: "262144", min: 262144, max: 33554432, unit: "B" },
      { key: "defaultMaxDocumentsPerAccount", label: "Default Max Files / Account", hint: "Default file quota for provisioned & DemoBypass sessions", step: "1", min: 1, max: 1000 },
    ],
  },
];

function snapshotToDraft(snapshot: SystemSettingsSnapshot): Record<NumericSettingKey, string> {
  const entries = {} as Record<NumericSettingKey, string>;
  for (const group of GROUPS) {
    for (const field of group.fields) {
      entries[field.key] = String(snapshot.settings[field.key]);
    }
  }
  return entries;
}

function snapshotToRouting(snapshot: SystemSettingsSnapshot): RoutingDrafts {
  const s = snapshot.settings;
  return {
    ocrProvider: s.ocrProvider ?? "Mock",
    ocrModel: s.ocrModel ?? "",
    chatProvider: s.chatProvider ?? "Mock",
    chatModel: s.chatModel ?? "",
    chatContextWindowTokens: String(s.chatContextWindowTokens ?? 0),
    chatMaxOutputTokens: s.chatMaxOutputTokens != null ? String(s.chatMaxOutputTokens) : "",
    fullContextMaxTokens: String(s.fullContextMaxTokens ?? 40000),
    embeddingProvider: s.embeddingProvider ?? "Mock",
    embeddingModel: s.embeddingModel ?? "",
  };
}

function computeEffectiveFullCtxPreview(fullCtxRaw: string, ctxWinRaw: string): number {
  const fullCtx = Number(fullCtxRaw);
  const ctxWin = Number(ctxWinRaw);
  const safeFull = Number.isFinite(fullCtx) ? Math.max(0, Math.round(fullCtx)) : 0;
  const safeWin = Number.isFinite(ctxWin) ? Math.max(0, Math.round(ctxWin)) : 0;
  return safeWin > 0 ? Math.min(safeFull, Math.floor(safeWin * 0.6)) : safeFull;
}

export function SettingsPanel() {
  const { isDemoBypass, isAdminSession, adminKey, setAdminKey } = useAdminAuth();
  const [snapshot, setSnapshot] = useState<SystemSettingsSnapshot | null>(null);
  const [drafts, setDrafts] = useState<Record<NumericSettingKey, string>>({} as Record<NumericSettingKey, string>);
  const [clearedKeys, setClearedKeys] = useState<Set<NumericSettingKey>>(new Set());
  const [routing, setRouting] = useState<RoutingDrafts>({
    ocrProvider: "Mock",
    ocrModel: "",
    chatProvider: "Mock",
    chatModel: "",
    chatContextWindowTokens: "0",
    chatMaxOutputTokens: "",
    fullContextMaxTokens: "40000",
    embeddingProvider: "Mock",
    embeddingModel: "",
  });
  const [clearedRouting, setClearedRouting] = useState<Set<RoutingOverrideKey>>(new Set());
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [testingAi, setTestingAi] = useState(false);
  const [aiProbe, setAiProbe] = useState<AdminAiDiagnosticsResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [statusMessage, setStatusMessage] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    void fetchAdminSettings(adminKey, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setSnapshot(data);
        setDrafts(snapshotToDraft(data));
        setRouting(snapshotToRouting(data));
        setClearedKeys(new Set());
        setClearedRouting(new Set());
        setError(null);
        setLoading(false);
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(err instanceof Error ? err.message : "Failed to load runtime settings.");
          setLoading(false);
        }
      });
    return () => controller.abort();
  }, [adminKey]);

  const providersList = useMemo(
    () => (snapshot?.capabilities?.providers?.length ? snapshot.capabilities.providers : FALLBACK_PROVIDERS),
    [snapshot],
  );

  const activeOverrideCount = useMemo(() => {
    if (!snapshot) return 0;
    return Object.values(snapshot.overrides).filter((value) => value !== null && value !== undefined).length;
  }, [snapshot]);

  function findCapability(provider: string, isEmbedding = false): ProviderCapabilityStatus | undefined {
    const found = providersList.find((p) => p.provider.toLowerCase() === provider.toLowerCase());
    if (!found) return undefined;
    return isEmbedding
      ? { ...found, configured: found.embeddingConfigured ?? found.configured }
      : found;
  }

  function updateRoutingField(key: RoutingOverrideKey, value: string) {
    setRouting((prev) => ({ ...prev, [key]: value }));
    setClearedRouting((prev) => {
      if (!prev.has(key)) return prev;
      const next = new Set(prev);
      next.delete(key);
      return next;
    });
  }

  function handleProviderChange(role: "ocr" | "chat" | "embedding", nextProvider: string) {
    const cap = findCapability(nextProvider, role === "embedding");
    const modelList = role === "embedding" ? (cap?.embeddingModels ?? []) : (cap?.models ?? []);
    if (role === "ocr") {
      updateRoutingField("ocrProvider", nextProvider);
      if (modelList.length > 0) updateRoutingField("ocrModel", modelList[0]);
    } else if (role === "chat") {
      updateRoutingField("chatProvider", nextProvider);
      if (modelList.length > 0) updateRoutingField("chatModel", modelList[0]);
      if (nextProvider === "Ollama" && Number(routing.chatContextWindowTokens) <= 0) {
        updateRoutingField("chatContextWindowTokens", "32768");
      } else if ((nextProvider === "Gemini" || nextProvider === "OpenAI") && Number(routing.chatContextWindowTokens) === 3072) {
        updateRoutingField("chatContextWindowTokens", "0");
      }
    } else {
      updateRoutingField("embeddingProvider", nextProvider);
      if (modelList.length > 0) updateRoutingField("embeddingModel", modelList[0]);
    }
  }

  function handleClearRole(keys: RoutingOverrideKey[]) {
    if (!snapshot) return;
    const defRouting = snapshotToRouting({ ...snapshot, settings: snapshot.defaults });
    setClearedRouting((prev) => {
      const next = new Set(prev);
      for (const k of keys) next.add(k);
      return next;
    });
    setRouting((prev) => {
      const next = { ...prev };
      for (const k of keys) next[k] = defRouting[k];
      return next;
    });
  }

  function handleChange(field: FieldDef, rawValue: string) {
    setDrafts((prev) => ({ ...prev, [field.key]: rawValue }));
    setClearedKeys((prev) => {
      if (!prev.has(field.key)) return prev;
      const next = new Set(prev);
      next.delete(field.key);
      return next;
    });
  }

  function handleClearOverride(field: FieldDef) {
    if (!snapshot) return;
    setClearedKeys((prev) => new Set(prev).add(field.key));
    setDrafts((prev) => ({ ...prev, [field.key]: String(snapshot.defaults[field.key]) }));
  }

  async function handleSave() {
    if (!snapshot) return;
    setSaving(true);
    setError(null);
    setStatusMessage(null);
    try {
      const patch: Partial<SystemSettingsOverrides> = {};
      for (const group of GROUPS) {
        for (const field of group.fields) {
          if (clearedKeys.has(field.key)) {
            patch[field.key] = null;
            continue;
          }
          const raw = drafts[field.key]?.trim();
          const parsed = Number(raw);
          if (!raw || !Number.isFinite(parsed)) {
            throw new Error(`Invalid numeric value for ${field.label}.`);
          }
          const hasOverride = snapshot.overrides[field.key] !== null && snapshot.overrides[field.key] !== undefined;
          const matchesDefault = parsed === snapshot.defaults[field.key];
          if (hasOverride || !matchesDefault) {
            patch[field.key] = parsed;
          }
        }
      }

      const defRouting = snapshotToRouting({ ...snapshot, settings: snapshot.defaults });
      const applyStringRoute = (key: "ocrProvider" | "ocrModel" | "chatProvider" | "chatModel" | "embeddingProvider" | "embeddingModel") => {
        if (clearedRouting.has(key)) {
          patch[key] = null;
          return;
        }
        const val = routing[key].trim();
        const hadOverride = snapshot.overrides[key] !== null && snapshot.overrides[key] !== undefined;
        if (hadOverride || val !== defRouting[key]) {
          patch[key] = val || null;
        }
      };

      applyStringRoute("ocrProvider");
      applyStringRoute("ocrModel");
      applyStringRoute("chatProvider");
      applyStringRoute("chatModel");
      applyStringRoute("embeddingProvider");
      applyStringRoute("embeddingModel");

      const applyNullableIntRoute = (key: "chatContextWindowTokens" | "chatMaxOutputTokens" | "fullContextMaxTokens", label: string) => {
        if (clearedRouting.has(key)) {
          patch[key] = null;
          return;
        }
        const raw = routing[key].trim();
        const hadOverride = snapshot.overrides[key] !== null && snapshot.overrides[key] !== undefined;
        if (!raw) {
          if (hadOverride) patch[key] = null;
          return;
        }
        const parsed = Number(raw);
        if (!Number.isFinite(parsed)) {
          throw new Error(`Invalid integer value for ${label}.`);
        }
        if (hadOverride || raw !== defRouting[key]) {
          patch[key] = Math.round(parsed);
        }
      };

      applyNullableIntRoute("chatContextWindowTokens", "Chat Context Window Tokens");
      applyNullableIntRoute("chatMaxOutputTokens", "Chat Max Output Tokens");
      applyNullableIntRoute("fullContextMaxTokens", "Full-Context Max Tokens");

      const updated = await updateAdminSettings(adminKey, patch);
      setSnapshot(updated);
      setDrafts(snapshotToDraft(updated));
      setRouting(snapshotToRouting(updated));
      setClearedKeys(new Set());
      setClearedRouting(new Set());
      setStatusMessage("Saved DB overrides. New OCR/Chat/Embedding models apply immediately without restarting.");
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to save runtime overrides.");
    } finally {
      setSaving(false);
    }
  }

  async function handleResetAll() {
    setSaving(true);
    setError(null);
    setStatusMessage(null);
    try {
      const reset = await resetAdminSettings(adminKey);
      setSnapshot(reset);
      setDrafts(snapshotToDraft(reset));
      setRouting(snapshotToRouting(reset));
      setClearedKeys(new Set());
      setClearedRouting(new Set());
      setStatusMessage("Cleared all DB overrides. Reverted cleanly to .env / appsettings.json defaults.");
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to reset runtime overrides.");
    } finally {
      setSaving(false);
    }
  }

  async function handleTestAi() {
    setTestingAi(true);
    setError(null);
    try {
      const result = await testAdminAiConfig(adminKey);
      setAiProbe(result);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to run AI & Embedding connectivity test.");
    } finally {
      setTestingAi(false);
    }
  }

  const isRoleOverridden = (keys: RoutingOverrideKey[]) =>
    Boolean(snapshot && keys.some((k) => !clearedRouting.has(k) && snapshot.overrides[k] !== null && snapshot.overrides[k] !== undefined));

  const ocrCap = findCapability(routing.ocrProvider);
  const chatCap = findCapability(routing.chatProvider);
  const embCap = findCapability(routing.embeddingProvider, true);
  const effectiveFullCtxPreview = computeEffectiveFullCtxPreview(routing.fullContextMaxTokens, routing.chatContextWindowTokens);

  return (
    <div
      data-tour="manage-settings-tab"
      className="mx-auto flex w-full min-w-0 max-w-7xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8"
    >
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Runtime Settings</h2>
          <p className="mt-1 text-sm text-zinc-400">
            Hot-switch OCR, Chat &amp; Embedding providers/models or tune pipeline thresholds in PostgreSQL with .env fallback.
          </p>
        </div>
      </div>

      <section
        aria-label="Runtime configuration authentication and actions"
        className="dm-card flex flex-wrap items-center justify-between gap-3 px-4 py-3"
      >
        <div className="flex flex-wrap items-center gap-3">
          {isDemoBypass || isAdminSession ? (
            <span
              role="status"
              className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-1 text-xs font-medium text-emerald-300"
            >
              <span className="size-1.5 rounded-full bg-emerald-400" aria-hidden="true" />
              {isAdminSession ? "Admin session active" : "DemoBypass active"}
            </span>
          ) : (
            <div className="flex flex-wrap items-center gap-2">
              <label className="inline-flex h-9 items-center gap-2 rounded-md border border-zinc-700 bg-zinc-950 px-3 text-xs text-zinc-400">
                <KeyRound className="size-3.5 shrink-0 text-amber-400" />
                <span>X-Admin-Key</span>
                <input
                  type="password"
                  aria-label="X-Admin-Key"
                  value={adminKey}
                  onChange={(e) => setAdminKey(e.target.value)}
                  placeholder="Enter admin key"
                  className="w-36 bg-transparent font-mono text-xs text-zinc-100 focus:outline-none"
                />
              </label>
              <Link href="/login?tab=admin&next=/manage?tab=settings" className="dm-button">
                Admin Login
              </Link>
            </div>
          )}

          <span className="inline-flex items-center rounded border border-indigo-500/40 bg-indigo-500/15 px-2.5 py-1 font-mono text-xs text-indigo-200 tabular-nums">
            {activeOverrideCount} DB {activeOverrideCount === 1 ? "Override" : "Overrides"} active
          </span>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            disabled={loading || saving}
            onClick={() => void handleResetAll()}
            className="dm-button"
          >
            <RotateCcw className="size-3.5" />
            Reset to .env Defaults
          </button>
          <button
            type="button"
            disabled={loading || saving || !snapshot}
            onClick={() => void handleSave()}
            className="dm-button dm-primary"
          >
            <Save className="size-3.5" />
            {saving ? "Saving…" : "Save Overrides"}
          </button>
        </div>
      </section>

      {error && (
        <div role="alert" className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-200">
          {error}
        </div>
      )}

      {statusMessage && (
        <div role="status" className="rounded-lg border border-emerald-500/35 bg-emerald-500/10 px-4 py-2.5 text-xs text-emerald-200">
          {statusMessage}
        </div>
      )}

      {loading && !snapshot ? (
        <div className="dm-card p-8 text-center text-xs text-zinc-400">Loading active runtime settings…</div>
      ) : snapshot ? (
        <>
          <section aria-label="AI Model Routing Hot-Switch" className="flex flex-col gap-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex items-center gap-2">
                <Cpu className="size-4 text-indigo-300" />
                <h3 className="text-sm font-semibold text-zinc-100">AI Model Routing (Hot-Switch)</h3>
              </div>
              <span className="text-[11px] text-zinc-500">
                API keys remain in server-side .env.local · Switch roles live without restart
              </span>
            </div>

            <div className="grid grid-cols-1 gap-4 lg:grid-cols-3">
              {/* Vision OCR Role */}
              <article className="dm-card flex flex-col gap-3.5 p-4 sm:p-5">
                <div className="flex items-center justify-between gap-2 border-b border-zinc-800 pb-3">
                  <div className="flex items-center gap-2.5">
                    <span className="inline-flex size-8 items-center justify-center rounded-md border border-zinc-700 bg-panel-high text-indigo-300">
                      <ScanEye className="size-4" />
                    </span>
                    <div>
                      <h4 className="text-sm font-semibold text-zinc-100">Vision OCR Model</h4>
                      <p className="text-xs text-zinc-400">PDF regions, tables &amp; formulas</p>
                    </div>
                  </div>
                  <div className="flex items-center gap-1.5">
                    <span className={`rounded px-1.5 py-0.5 text-[11px] font-medium ${
                      isRoleOverridden(["ocrProvider", "ocrModel"])
                        ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200"
                        : "border border-zinc-700 bg-zinc-900 text-zinc-400"
                    }`}>
                      {isRoleOverridden(["ocrProvider", "ocrModel"]) ? "DB Override" : ".env default"}
                    </span>
                    {isRoleOverridden(["ocrProvider", "ocrModel"]) && (
                      <button type="button" onClick={() => handleClearRole(["ocrProvider", "ocrModel"])} className="text-[11px] text-indigo-300 hover:text-indigo-200">
                        Clear
                      </button>
                    )}
                  </div>
                </div>

                <div className="flex flex-col gap-1.5">
                  <div className="flex items-center justify-between text-xs">
                    <label htmlFor="route-ocr-provider" className="font-medium text-zinc-200">Provider</label>
                    <span className={`font-mono text-[11px] ${ocrCap?.configured ? "text-emerald-400" : "text-amber-300"}`}>
                      {ocrCap?.provider === "Ollama"
                        ? ocrCap.reachable ? "Ollama reachable" : "Ollama local"
                        : ocrCap?.configured ? "Key configured" : "No server key"}
                    </span>
                  </div>
                  <select
                    id="route-ocr-provider"
                    value={routing.ocrProvider}
                    onChange={(e) => handleProviderChange("ocr", e.target.value)}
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
                  <label htmlFor="route-ocr-model" className="text-xs font-medium text-zinc-200">Model</label>
                  <select
                    aria-label="OCR preset model"
                    value={(ocrCap?.models ?? []).includes(routing.ocrModel) ? routing.ocrModel : "__custom__"}
                    onChange={(e) => { if (e.target.value !== "__custom__") updateRoutingField("ocrModel", e.target.value); }}
                    className="dm-field h-9 font-mono text-xs"
                  >
                    {(ocrCap?.models ?? []).map((m) => <option key={m} value={m}>{m}</option>)}
                    <option value="__custom__">Custom model…</option>
                  </select>
                  <input
                    id="route-ocr-model"
                    type="text"
                    value={routing.ocrModel}
                    onChange={(e) => updateRoutingField("ocrModel", e.target.value)}
                    placeholder="e.g. docmind-benchmark-vision:latest"
                    className="dm-field h-9 font-mono text-xs"
                  />
                  <span className="text-[11px] font-mono text-zinc-500">
                    .env: {snapshot.defaults.ocrProvider} · {snapshot.defaults.ocrModel}
                  </span>
                </div>
              </article>

              {/* Chat & RAG Role */}
              <article className="dm-card flex flex-col gap-3.5 p-4 sm:p-5">
                <div className="flex items-center justify-between gap-2 border-b border-zinc-800 pb-3">
                  <div className="flex items-center gap-2.5">
                    <span className="inline-flex size-8 items-center justify-center rounded-md border border-zinc-700 bg-panel-high text-indigo-300">
                      <MessageSquareCode className="size-4" />
                    </span>
                    <div>
                      <h4 className="text-sm font-semibold text-zinc-100">Chat / RAG Model</h4>
                      <p className="text-xs text-zinc-400">Chat, QueryRewrite, Studio &amp; Eval</p>
                    </div>
                  </div>
                  <div className="flex items-center gap-1.5">
                    <span className={`rounded px-1.5 py-0.5 text-[11px] font-medium ${
                      isRoleOverridden(["chatProvider", "chatModel", "chatContextWindowTokens", "chatMaxOutputTokens", "fullContextMaxTokens"])
                        ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200"
                        : "border border-zinc-700 bg-zinc-900 text-zinc-400"
                    }`}>
                      {isRoleOverridden(["chatProvider", "chatModel", "chatContextWindowTokens", "chatMaxOutputTokens", "fullContextMaxTokens"]) ? "DB Override" : ".env default"}
                    </span>
                    {isRoleOverridden(["chatProvider", "chatModel", "chatContextWindowTokens", "chatMaxOutputTokens", "fullContextMaxTokens"]) && (
                      <button
                        type="button"
                        onClick={() => handleClearRole(["chatProvider", "chatModel", "chatContextWindowTokens", "chatMaxOutputTokens", "fullContextMaxTokens"])}
                        className="text-[11px] text-indigo-300 hover:text-indigo-200"
                      >
                        Clear
                      </button>
                    )}
                  </div>
                </div>

                <div className="flex flex-col gap-1.5">
                  <div className="flex items-center justify-between text-xs">
                    <label htmlFor="route-chat-provider" className="font-medium text-zinc-200">Provider</label>
                    <span className={`font-mono text-[11px] ${chatCap?.configured ? "text-emerald-400" : "text-amber-300"}`}>
                      {chatCap?.provider === "Ollama"
                        ? chatCap.reachable ? "Ollama reachable" : "Ollama local"
                        : chatCap?.configured ? "Key configured" : "No server key"}
                    </span>
                  </div>
                  <select
                    id="route-chat-provider"
                    value={routing.chatProvider}
                    onChange={(e) => handleProviderChange("chat", e.target.value)}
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
                  <label htmlFor="route-chat-model" className="text-xs font-medium text-zinc-200">Model</label>
                  <select
                    aria-label="Chat preset model"
                    value={(chatCap?.models ?? []).includes(routing.chatModel) ? routing.chatModel : "__custom__"}
                    onChange={(e) => { if (e.target.value !== "__custom__") updateRoutingField("chatModel", e.target.value); }}
                    className="dm-field h-9 font-mono text-xs"
                  >
                    {(chatCap?.models ?? []).map((m) => <option key={m} value={m}>{m}</option>)}
                    <option value="__custom__">Custom model…</option>
                  </select>
                  <input
                    id="route-chat-model"
                    type="text"
                    value={routing.chatModel}
                    onChange={(e) => updateRoutingField("chatModel", e.target.value)}
                    placeholder="e.g. gemini-3-flash-preview"
                    className="dm-field h-9 font-mono text-xs"
                  />
                </div>

                <div className="grid grid-cols-3 gap-2">
                  <label className="flex flex-col gap-1 text-[11px] text-zinc-400">
                    <span>Context Win</span>
                    <input
                      type="number"
                      min={0}
                      max={2000000}
                      value={routing.chatContextWindowTokens}
                      onChange={(e) => updateRoutingField("chatContextWindowTokens", e.target.value)}
                      className="dm-field h-8 px-2 font-mono text-xs tabular-nums"
                    />
                  </label>
                  <label className="flex flex-col gap-1 text-[11px] text-zinc-400">
                    <span>Max Output</span>
                    <input
                      type="number"
                      min={16}
                      max={65536}
                      placeholder="auto"
                      value={routing.chatMaxOutputTokens}
                      onChange={(e) => updateRoutingField("chatMaxOutputTokens", e.target.value)}
                      className="dm-field h-8 px-2 font-mono text-xs tabular-nums"
                    />
                  </label>
                  <label className="flex flex-col gap-1 text-[11px] text-zinc-400">
                    <span>FullCtx Cap</span>
                    <input
                      type="number"
                      min={0}
                      max={1000000}
                      value={routing.fullContextMaxTokens}
                      onChange={(e) => updateRoutingField("fullContextMaxTokens", e.target.value)}
                      className="dm-field h-8 px-2 font-mono text-xs tabular-nums"
                    />
                  </label>
                </div>
                <span className="text-[11px] font-mono text-zinc-500 tabular-nums">
                  Effective FullCtx: {effectiveFullCtxPreview} tokens · .env: {snapshot.defaults.chatProvider} · {snapshot.defaults.chatModel}
                </span>
              </article>

              {/* Embedding Role */}
              <article className="dm-card flex flex-col gap-3.5 p-4 sm:p-5">
                <div className="flex items-center justify-between gap-2 border-b border-zinc-800 pb-3">
                  <div className="flex items-center gap-2.5">
                    <span className="inline-flex size-8 items-center justify-center rounded-md border border-zinc-700 bg-panel-high text-indigo-300">
                      <Database className="size-4" />
                    </span>
                    <div>
                      <h4 className="text-sm font-semibold text-zinc-100">Embedding Model (1536d)</h4>
                      <p className="text-xs text-zinc-400">Vector indexing &amp; hybrid retrieval</p>
                    </div>
                  </div>
                  <div className="flex items-center gap-1.5">
                    <span className={`rounded px-1.5 py-0.5 text-[11px] font-medium ${
                      isRoleOverridden(["embeddingProvider", "embeddingModel"])
                        ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200"
                        : "border border-zinc-700 bg-zinc-900 text-zinc-400"
                    }`}>
                      {isRoleOverridden(["embeddingProvider", "embeddingModel"]) ? "DB Override" : ".env default"}
                    </span>
                    {isRoleOverridden(["embeddingProvider", "embeddingModel"]) && (
                      <button type="button" onClick={() => handleClearRole(["embeddingProvider", "embeddingModel"])} className="text-[11px] text-indigo-300 hover:text-indigo-200">
                        Clear
                      </button>
                    )}
                  </div>
                </div>

                <div className="flex flex-col gap-1.5">
                  <div className="flex items-center justify-between text-xs">
                    <label htmlFor="route-emb-provider" className="font-medium text-zinc-200">Provider</label>
                    <span className={`font-mono text-[11px] ${embCap?.configured ? "text-emerald-400" : "text-amber-300"}`}>
                      {embCap?.provider === "Ollama"
                        ? embCap.reachable ? "Ollama reachable" : "Ollama local"
                        : embCap?.configured ? "Key configured" : "No server key"}
                    </span>
                  </div>
                  <select
                    id="route-emb-provider"
                    value={routing.embeddingProvider}
                    onChange={(e) => handleProviderChange("embedding", e.target.value)}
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
                  <label htmlFor="route-emb-model" className="text-xs font-medium text-zinc-200">Model</label>
                  <select
                    aria-label="Embedding preset model"
                    value={(embCap?.embeddingModels ?? []).includes(routing.embeddingModel) ? routing.embeddingModel : "__custom__"}
                    onChange={(e) => { if (e.target.value !== "__custom__") updateRoutingField("embeddingModel", e.target.value); }}
                    className="dm-field h-9 font-mono text-xs"
                  >
                    {(embCap?.embeddingModels ?? []).map((m) => <option key={m} value={m}>{m}</option>)}
                    <option value="__custom__">Custom model…</option>
                  </select>
                  <input
                    id="route-emb-model"
                    type="text"
                    value={routing.embeddingModel}
                    onChange={(e) => updateRoutingField("embeddingModel", e.target.value)}
                    placeholder="e.g. text-embedding-3-small"
                    className="dm-field h-9 font-mono text-xs"
                  />
                  <span className="text-[11px] font-mono text-zinc-500">
                    pgvector vector({snapshot.baseline.embeddingDimensions}) · .env: {snapshot.defaults.embeddingProvider} · {snapshot.defaults.embeddingModel}
                  </span>
                </div>
              </article>
            </div>
          </section>

          <section aria-label="Runtime override parameter groups" className="grid grid-cols-1 gap-4 lg:grid-cols-3">
            {GROUPS.map((group) => {
              const Icon = group.icon;
              return (
                <article key={group.title} className="dm-card flex flex-col gap-4 p-4 sm:p-5">
                  <div className="flex items-center gap-2.5 border-b border-zinc-800 pb-3">
                    <span className="inline-flex size-8 items-center justify-center rounded-md border border-zinc-700 bg-panel-high text-indigo-300">
                      <Icon className="size-4" />
                    </span>
                    <div>
                      <h3 className="text-sm font-semibold text-zinc-100">{group.title}</h3>
                      <p className="text-xs text-zinc-400">{group.subtitle}</p>
                    </div>
                  </div>

                  <div className="flex flex-col gap-4">
                    {group.fields.map((field) => {
                      const overrideVal = snapshot.overrides[field.key];
                      const isOverridden =
                        !clearedKeys.has(field.key) && overrideVal !== null && overrideVal !== undefined;
                      const defaultVal = snapshot.defaults[field.key];
                      return (
                        <div key={field.key} className="flex flex-col gap-1.5">
                          <div className="flex items-center justify-between gap-2">
                            <label htmlFor={`setting-${field.key}`} className="text-xs font-medium text-zinc-200">
                              {field.label}
                            </label>
                            <div className="flex items-center gap-1.5">
                              <span
                                className={`rounded px-1.5 py-0.5 text-[11px] font-medium ${
                                  isOverridden
                                    ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200"
                                    : "border border-zinc-700 bg-zinc-900 text-zinc-400"
                                }`}
                              >
                                {isOverridden ? "DB Override" : ".env default"}
                              </span>
                              {isOverridden && (
                                <button
                                  type="button"
                                  onClick={() => handleClearOverride(field)}
                                  className="text-[11px] text-indigo-300 hover:text-indigo-200"
                                >
                                  Clear
                                </button>
                              )}
                            </div>
                          </div>

                          <div className="flex items-center gap-2">
                            <input
                              id={`setting-${field.key}`}
                              type="number"
                              step={field.step}
                              min={field.min}
                              max={field.max}
                              value={drafts[field.key] ?? ""}
                              onChange={(e) => handleChange(field, e.target.value)}
                              className="dm-field h-9 w-full py-1 font-mono text-xs tabular-nums"
                            />
                            {field.unit && <span className="shrink-0 font-mono text-xs text-zinc-500">{field.unit}</span>}
                          </div>

                          <div className="flex items-center justify-between gap-2 text-[11px] text-zinc-500">
                            <span>{field.hint}</span>
                            <span className="shrink-0 font-mono tabular-nums">.env: {defaultVal}</span>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </article>
              );
            })}
          </section>

          <section
            aria-label="AI and Embedding Diagnostics"
            className="dm-card flex flex-col gap-3 p-4 sm:p-5"
          >
            <div className="flex flex-wrap items-center justify-between gap-3">
              <div className="flex flex-wrap items-center gap-3">
                <div className="flex items-center gap-2">
                  <Activity className="size-4 text-indigo-300" />
                  <h3 className="text-sm font-semibold text-zinc-100">Test AI &amp; Embedding Configuration</h3>
                </div>
                {aiProbe && (
                  <div className="flex flex-wrap items-center gap-2">
                    <span
                      role="status"
                      className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                        aiProbe.pdfEngine.ready
                          ? "border border-emerald-500/40 bg-emerald-500/10 text-emerald-300"
                          : "border border-rose-500/40 bg-rose-500/10 text-rose-300"
                      }`}
                    >
                      PDF Engine: {aiProbe.pdfEngine.ready ? "Ready" : "Unavailable"}
                    </span>
                    {aiProbe.ocr && (
                      <span
                        role="status"
                        className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                          aiProbe.ocr.ok
                            ? "border border-emerald-500/40 bg-emerald-500/10 text-emerald-300"
                            : "border border-rose-500/40 bg-rose-500/10 text-rose-300"
                        }`}
                      >
                        OCR: {aiProbe.ocr.provider}/{aiProbe.ocr.model} ({aiProbe.ocr.httpStatus ? `HTTP ${aiProbe.ocr.httpStatus}` : aiProbe.ocr.status})
                      </span>
                    )}
                    <span
                      role="status"
                      className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                        aiProbe.chat.ok
                          ? "border border-emerald-500/40 bg-emerald-500/10 text-emerald-300"
                          : "border border-rose-500/40 bg-rose-500/10 text-rose-300"
                      }`}
                    >
                      Chat: {aiProbe.chat.provider}/{aiProbe.chat.model} ({aiProbe.chat.httpStatus ? `HTTP ${aiProbe.chat.httpStatus}` : aiProbe.chat.status})
                    </span>
                    <span
                      role="status"
                      className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                        aiProbe.embedding.ok
                          ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200"
                          : "border border-rose-500/40 bg-rose-500/10 text-rose-300"
                      }`}
                    >
                      Embedding: {aiProbe.embedding.provider}/{aiProbe.embedding.model} ({aiProbe.embedding.dimensions ?? 0}d · {aiProbe.embedding.httpStatus ? `HTTP ${aiProbe.embedding.httpStatus}` : aiProbe.embedding.status})
                    </span>
                  </div>
                )}
              </div>

              <button
                type="button"
                disabled={testingAi || loading}
                onClick={() => void handleTestAi()}
                className="dm-button"
              >
                <Play className="size-3.5 text-indigo-300" />
                {testingAi ? "Testing…" : "Test AI & Embedding"}
              </button>
            </div>
            {aiProbe && (
              <div className="grid grid-cols-1 gap-2 border-t border-zinc-800 pt-2.5 text-xs sm:grid-cols-2 lg:grid-cols-4">
                <p className={aiProbe.pdfEngine.ready ? "text-zinc-400" : "text-rose-300"}>
                  <strong>PDF:</strong> {aiProbe.pdfEngine.ready ? "ONNX + Poppler + Vision ready" : aiProbe.pdfEngine.reason ?? "Unavailable"}
                </p>
                {aiProbe.ocr && (
                  <p className={aiProbe.ocr.ok ? "text-zinc-400" : "text-rose-300"}>
                    <strong>OCR:</strong> {aiProbe.ocr.detail}{aiProbe.ocr.latencyMs > 0 ? ` (${aiProbe.ocr.latencyMs} ms)` : ""}
                  </p>
                )}
                <p className={aiProbe.chat.ok ? "text-zinc-400" : "text-rose-300"}>
                  <strong>Chat:</strong> {aiProbe.chat.detail}{aiProbe.chat.latencyMs > 0 ? ` (${aiProbe.chat.latencyMs} ms)` : ""}
                </p>
                <p className={aiProbe.embedding.ok ? "text-zinc-400" : "text-rose-300"}>
                  <strong>Embedding:</strong> {aiProbe.embedding.detail}{aiProbe.embedding.latencyMs > 0 ? ` (${aiProbe.embedding.latencyMs} ms)` : ""}
                </p>
              </div>
            )}
          </section>

          <section
            aria-label="Active .env and Embedding Baseline"
            className="dm-card flex flex-col gap-3 bg-panel-low p-4 sm:p-5"
          >
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex items-center gap-2">
                <Lock className="size-3.5 text-zinc-400" />
                <h3 className="text-xs font-semibold uppercase tracking-wide text-zinc-200">
                  Active .env Baseline
                </h3>
              </div>
              <span className="text-[11px] text-zinc-500">Read-only · Configured via .env.local / appsettings.json</span>
            </div>

            <div className="grid grid-cols-1 gap-2.5 sm:grid-cols-2 lg:grid-cols-4">
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Vision OCR (.env)</p>
                <p className="mt-0.5 font-mono text-zinc-100">
                  {snapshot.baseline.ocrProvider ?? snapshot.baseline.aiProvider} · {snapshot.baseline.ocrModel ?? snapshot.baseline.chatModel}
                </p>
              </div>
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Chat / RAG (.env)</p>
                <p className="mt-0.5 font-mono text-emerald-200">
                  {snapshot.baseline.chatProvider ?? snapshot.baseline.aiProvider} · {snapshot.baseline.chatModel}
                </p>
              </div>
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Decoupled Embedding</p>
                <p className="mt-0.5 font-mono text-indigo-200">
                  {snapshot.baseline.embeddingProvider} · {snapshot.baseline.embeddingModel} ({snapshot.baseline.embeddingDimensions}d)
                </p>
              </div>
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Chunking, Auth &amp; Poppler</p>
                <p className="mt-0.5 font-mono text-zinc-100">
                  {snapshot.baseline.chunkMaxChars}/{snapshot.baseline.chunkOverlapChars}c · FullCtx {snapshot.baseline.fullContextMaxTokens} · {snapshot.baseline.authMode}
                </p>
              </div>
            </div>
          </section>
        </>
      ) : null}
    </div>
  );
}
