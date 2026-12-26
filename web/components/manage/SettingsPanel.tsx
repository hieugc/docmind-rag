"use client";

import Link from "next/link";
import { useEffect, useMemo, useState } from "react";
import { KeyRound, RotateCcw, Save } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import { fetchAdminSettings, resetAdminSettings, testAdminAiConfig, updateAdminSettings } from "./ocr-inspector/adminApi";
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
      const patch = buildSettingsPatch(snapshot, drafts, clearedKeys, routing, clearedRouting);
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
            <div className="flex flex-wrap items-center gap-2">
              <label className="inline-flex h-9 items-center gap-2 rounded-md border border-ws-line bg-background px-3 text-xs text-ws-muted">
                <KeyRound className="size-3.5 shrink-0 text-tone-amber" />
                <span>X-Admin-Key</span>
                <input
                  type="password"
                  aria-label="X-Admin-Key"
                  value={adminKey}
                  onChange={(e) => setAdminKey(e.target.value)}
                  placeholder="Enter admin key"
                  className="w-36 bg-transparent font-mono text-xs text-foreground focus:outline-none"
                />
              </label>
              <Link href="/login?tab=admin&next=/manage?tab=settings" className="dm-button">
                Admin Login
              </Link>
            </div>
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
