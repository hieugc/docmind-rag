"use client";

import Link from "next/link";
import { useEffect, useMemo, useState } from "react";
import { Activity, Gauge, KeyRound, Layers, Lock, Play, RotateCcw, Save, ScanEye } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import { fetchAdminSettings, resetAdminSettings, testAdminAiConfig, updateAdminSettings } from "./ocr-inspector/adminApi";
import type { AdminAiDiagnosticsResult, EffectiveOcrSettings, SystemSettingsOverrides, SystemSettingsSnapshot } from "./ocr-inspector/types";

type SettingKey = keyof EffectiveOcrSettings;

interface FieldDef {
  key: SettingKey;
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
      { key: "maxRegionsPerBatch", label: "Max Regions / Batch", hint: "Regions batched per Vision API call", step: "1", min: 1, max: 16 },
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

function snapshotToDraft(snapshot: SystemSettingsSnapshot): Record<SettingKey, string> {
  const entries = {} as Record<SettingKey, string>;
  for (const group of GROUPS) {
    for (const field of group.fields) {
      entries[field.key] = String(snapshot.settings[field.key]);
    }
  }
  return entries;
}

export function SettingsPanel() {
  const { isDemoBypass, isAdminSession, adminKey, setAdminKey } = useAdminAuth();
  const [snapshot, setSnapshot] = useState<SystemSettingsSnapshot | null>(null);
  const [drafts, setDrafts] = useState<Record<SettingKey, string>>({} as Record<SettingKey, string>);
  const [clearedKeys, setClearedKeys] = useState<Set<SettingKey>>(new Set());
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
        setClearedKeys(new Set());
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

  const activeOverrideCount = useMemo(() => {
    if (!snapshot) return 0;
    return Object.values(snapshot.overrides).filter((value) => value !== null && value !== undefined).length;
  }, [snapshot]);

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
      const updated = await updateAdminSettings(adminKey, patch);
      setSnapshot(updated);
      setDrafts(snapshotToDraft(updated));
      setClearedKeys(new Set());
      setStatusMessage("Saved DB overrides. New values apply immediately to OCR & Inspector requests.");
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
      setClearedKeys(new Set());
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

  return (
    <div
      data-tour="manage-settings-tab"
      className="mx-auto flex w-full min-w-0 max-w-7xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8"
    >
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Runtime Settings</h2>
          <p className="mt-1 text-sm text-zinc-400">
            Hot-tune OCR, Layout &amp; Inspector thresholds in PostgreSQL with automatic fallback to .env defaults.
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
                    <span
                      role="status"
                      className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                        aiProbe.chat.ok
                          ? "border border-emerald-500/40 bg-emerald-500/10 text-emerald-300"
                          : "border border-rose-500/40 bg-rose-500/10 text-rose-300"
                      }`}
                    >
                      Chat: {aiProbe.chat.model} ({aiProbe.chat.httpStatus ? `HTTP ${aiProbe.chat.httpStatus}` : aiProbe.chat.status})
                    </span>
                    <span
                      role="status"
                      className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                        aiProbe.embedding.ok
                          ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200"
                          : "border border-rose-500/40 bg-rose-500/10 text-rose-300"
                      }`}
                    >
                      Embedding: {aiProbe.embedding.model} ({aiProbe.embedding.dimensions ?? 0}d · {aiProbe.embedding.httpStatus ? `HTTP ${aiProbe.embedding.httpStatus}` : aiProbe.embedding.status})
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
              <div className="grid grid-cols-1 gap-2 border-t border-zinc-800 pt-2.5 text-xs sm:grid-cols-3">
                <p className={aiProbe.pdfEngine.ready ? "text-zinc-400" : "text-rose-300"}>
                  <strong>PDF:</strong> {aiProbe.pdfEngine.ready ? "ONNX + Poppler + Vision ready" : aiProbe.pdfEngine.reason ?? "Unavailable"}
                </p>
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
                  Active .env &amp; Embedding Baseline
                </h3>
              </div>
              <span className="text-[11px] text-zinc-500">Read-only · Configured via .env / appsettings.json</span>
            </div>

            <div className="grid grid-cols-1 gap-2.5 sm:grid-cols-2 lg:grid-cols-4">
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">OCR / Chat Provider</p>
                <p className="mt-0.5 font-mono text-zinc-100">
                  {snapshot.baseline.aiProvider} · {snapshot.baseline.chatModel}
                </p>
              </div>
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Decoupled Embedding</p>
                <p className="mt-0.5 font-mono text-indigo-200">
                  {snapshot.baseline.embeddingProvider} · {snapshot.baseline.embeddingModel} ({snapshot.baseline.embeddingDimensions}d)
                </p>
              </div>
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Chunking &amp; Context Policy</p>
                <p className="mt-0.5 font-mono text-zinc-100">
                  {snapshot.baseline.chunkMaxChars}/{snapshot.baseline.chunkOverlapChars} chars · FullCtx {snapshot.baseline.fullContextMaxTokens}
                </p>
              </div>
              <div className="rounded-md border border-zinc-800 bg-zinc-950/70 px-3 py-2 text-xs">
                <p className="text-zinc-500">Auth &amp; Upload Ceiling</p>
                <p className="mt-0.5 font-mono text-zinc-100">
                  {snapshot.baseline.authMode} · {Math.round(snapshot.baseline.maxUploadBytes / (1024 * 1024))} MB · Poppler x{snapshot.baseline.popplerConcurrency}
                </p>
              </div>
            </div>
          </section>
        </>
      ) : null}
    </div>
  );
}
