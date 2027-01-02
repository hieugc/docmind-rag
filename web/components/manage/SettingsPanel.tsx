"use client";

import Link from "next/link";
import { useEffect, useMemo, useState } from "react";
import { RotateCcw, Save } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import { fetchAdminSettings, reindexPendingDocuments, resetAdminSettings, testAdminAiConfig, updateAdminSettings } from "./ocr-inspector/adminApi";
import type { AdminAiDiagnosticsResult, SystemSettingsSnapshot } from "./ocr-inspector/types";
import { AiProbeCard } from "./settings/AiProbeCard";
import { AiRoutingSection } from "./settings/AiRoutingSection";
import { NumericSettingsGrid } from "./settings/NumericSettingsGrid";
import {
  buildSettingsPatch,
  resolveProviderCapabilities,
  snapshotToDraft,
  snapshotToRouting,
  type FieldDef,
  type NumericSettingKey,
  type RoutingDrafts,
  type RoutingOverrideKey,
} from "./settings/settingsSchema";

export function SettingsPanel() {
  const { isDemoBypass, isAdminSession } = useAdminAuth();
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
  const [reindexing, setReindexing] = useState(false);
  const [confirmReindex, setConfirmReindex] = useState(false);
  const [testingAi, setTestingAi] = useState(false);
  const [aiProbe, setAiProbe] = useState<AdminAiDiagnosticsResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [statusMessage, setStatusMessage] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    void fetchAdminSettings(controller.signal)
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
  }, []);

  const providersList = useMemo(() => resolveProviderCapabilities(snapshot), [snapshot]);

  const activeOverrideCount = useMemo(() => {
    if (!snapshot) return 0;
    return Object.values(snapshot.overrides).filter((value) => value !== null && value !== undefined).length;
  }, [snapshot]);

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
    const cap = providersList.find((p) => p.provider.toLowerCase() === nextProvider.toLowerCase());
    const modelList = role === "embedding" ? (cap?.embeddingModels ?? []) : (cap?.models ?? []);
    if (role === "ocr") {
      updateRoutingField("ocrProvider", nextProvider);
      if (modelList.length > 0) updateRoutingField("ocrModel", modelList[0]);
    } else if (role === "chat") {
      updateRoutingField("chatProvider", nextProvider);
      if (modelList.length > 0) updateRoutingField("chatModel", modelList[0]);
      const ctxVal = Number(routing.chatContextWindowTokens);
      if (nextProvider === "Ollama" && ctxVal <= 0) {
        updateRoutingField("chatContextWindowTokens", "32768");
      } else if ((nextProvider === "Gemini" || nextProvider === "OpenAI") && (ctxVal === 3072 || ctxVal === 32768)) {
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
      const patch = buildSettingsPatch(snapshot, drafts, clearedKeys, routing, clearedRouting, confirmReindex);
      const updated = await updateAdminSettings(patch);
      setSnapshot(updated);
      setDrafts(snapshotToDraft(updated));
      setRouting(snapshotToRouting(updated));
      setClearedKeys(new Set());
      setClearedRouting(new Set());
      setConfirmReindex(false);
      setStatusMessage("Saved DB overrides. New OCR/Chat/Embedding models apply immediately without restarting.");
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to save runtime overrides.");
    } finally {
      setSaving(false);
    }
  }

  async function handleReindexPending() {
    setReindexing(true);
    setError(null);
    setStatusMessage(null);
    try {
      const result = await reindexPendingDocuments(10);
      const refreshed = await fetchAdminSettings();
      setSnapshot(refreshed);
      setDrafts(snapshotToDraft(refreshed));
      setRouting(snapshotToRouting(refreshed));
      setStatusMessage(
        `Re-embedded ${result.updatedDocuments}/${result.processedDocuments} document(s) into ${result.activeEmbeddingSignature}. Remaining pending: ${result.remainingPendingCount}.`,
      );
      if (result.errors.length > 0) {
        setError(result.errors.join(" | "));
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to re-embed pending documents.");
    } finally {
      setReindexing(false);
    }
  }

  async function handleResetAll() {
    setSaving(true);
    setError(null);
    setStatusMessage(null);
    try {
      const reset = await resetAdminSettings(confirmReindex);
      setSnapshot(reset);
      setDrafts(snapshotToDraft(reset));
      setRouting(snapshotToRouting(reset));
      setClearedKeys(new Set());
      setClearedRouting(new Set());
      setConfirmReindex(false);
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
      const result = await testAdminAiConfig();
      setAiProbe(result);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to run AI & Embedding connectivity test.");
    } finally {
      setTestingAi(false);
    }
  }

  return (
    <div data-tour="manage-settings-tab" className="mx-auto flex w-full min-w-0 max-w-7xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Runtime Settings</h2>
          <p className="mt-1 text-sm text-ws-muted">
            Hot-switch OCR, Chat &amp; Embedding providers/models or tune pipeline thresholds in PostgreSQL with .env fallback.
          </p>
        </div>
      </div>

      <section aria-label="Runtime configuration authentication and actions" className="dm-card flex flex-wrap items-center justify-between gap-3 px-4 py-3">
        <div className="flex flex-wrap items-center gap-3">
          {isDemoBypass || isAdminSession ? (
            <span role="status" className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/35 bg-emerald-500/10 px-2.5 py-1 text-xs font-medium text-tone-emerald">
              <span className="size-1.5 rounded-full bg-emerald-500" aria-hidden="true" />
              {isAdminSession ? "Admin session active" : "DemoBypass active"}
            </span>
          ) : (
            <Link href="/login?tab=admin&next=%2Fmanage%3Ftab%3Dsettings" className="dm-button">
              Admin Login
            </Link>
          )}

          <span className="inline-flex items-center rounded border border-indigo-500/40 bg-indigo-500/15 px-2.5 py-1 font-mono text-xs text-tone-indigo tabular-nums">
            {activeOverrideCount} DB {activeOverrideCount === 1 ? "Override" : "Overrides"} active
          </span>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <button type="button" disabled={loading || saving} onClick={() => void handleResetAll()} className="dm-button">
            <RotateCcw className="size-3.5" />
            Reset to .env Defaults
          </button>
          <button type="button" disabled={loading || saving || !snapshot} onClick={() => void handleSave()} className="dm-button dm-primary">
            <Save className="size-3.5" />
            {saving ? "Saving…" : "Save Overrides"}
          </button>
        </div>
      </section>

      {error && (
        <div role="alert" className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-4 py-2.5 text-xs text-tone-rose">
          {error}
        </div>
      )}

      {statusMessage && (
        <div role="status" className="rounded-lg border border-emerald-500/35 bg-emerald-500/10 px-4 py-2.5 text-xs text-tone-emerald">
          {statusMessage}
        </div>
      )}

      {loading && !snapshot ? (
        <div className="dm-card p-8 text-center text-xs text-ws-muted">Loading active runtime settings…</div>
      ) : snapshot ? (
        <>
          <AiRoutingSection
            snapshot={snapshot}
            routing={routing}
            clearedRouting={clearedRouting}
            providersList={providersList}
            confirmReindex={confirmReindex}
            reindexing={reindexing}
            onConfirmReindexChange={setConfirmReindex}
            onReindexPending={() => void handleReindexPending()}
            onProviderChange={handleProviderChange}
            onFieldChange={updateRoutingField}
            onClearRole={handleClearRole}
          />
          <NumericSettingsGrid
            snapshot={snapshot}
            drafts={drafts}
            clearedKeys={clearedKeys}
            onChange={handleChange}
            onClearOverride={handleClearOverride}
          />
          <AiProbeCard
            aiProbe={aiProbe}
            testingAi={testingAi}
            disabled={loading}
            onTestAi={() => void handleTestAi()}
          />
        </>
      ) : null}
    </div>
  );
}
