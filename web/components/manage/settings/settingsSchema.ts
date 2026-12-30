import type {
  ProviderCapabilityStatus,
  SystemSettingsOverrides,
  SystemSettingsSnapshot,
} from "../ocr-inspector/types";

export type NumericSettingKey =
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

export interface FieldDef {
  key: NumericSettingKey;
  label: string;
  hint: string;
  step: string;
  min: number;
  max: number;
  unit?: string;
}

export interface FieldGroup {
  title: string;
  subtitle: string;
  icon: "layers" | "scan" | "gauge";
  fields: FieldDef[];
}

export interface RoutingDrafts {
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

export type RoutingOverrideKey = keyof RoutingDrafts;

export const SETTING_GROUPS: FieldGroup[] = [
  {
    title: "Rasterization & Layout",
    subtitle: "pdftoppm & doclayout_yolo.onnx",
    icon: "layers",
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
    icon: "scan",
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
    icon: "gauge",
    fields: [
      { key: "maxOcrPagesPerFile", label: "Max Pages / File", hint: "Global OCR cap per PDF file", step: "5", min: 1, max: 500 },
      { key: "maxOcrPagesPerDay", label: "Max Pages / Day", hint: "Global daily tenant OCR cap", step: "10", min: 1, max: 10000 },
      { key: "inspectorListLimit", label: "Inspector List Limit", hint: "Max documents returned by OCR Inspector", step: "10", min: 1, max: 1000 },
      { key: "maxDiagnosticsBytes", label: "Max Diagnostics JSON", hint: "Per-page layout-debug.json byte ceiling", step: "262144", min: 262144, max: 33554432, unit: "B" },
      { key: "defaultMaxDocumentsPerAccount", label: "Default Max Files / Account", hint: "Default file quota for provisioned & DemoBypass sessions", step: "1", min: 1, max: 1000 },
    ],
  },
];

export function snapshotToDraft(snapshot: SystemSettingsSnapshot): Record<NumericSettingKey, string> {
  const entries = {} as Record<NumericSettingKey, string>;
  for (const group of SETTING_GROUPS) {
    for (const field of group.fields) {
      entries[field.key] = String(snapshot.settings[field.key]);
    }
  }
  return entries;
}

export function snapshotToRouting(snapshot: SystemSettingsSnapshot): RoutingDrafts {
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

export function computeEffectiveFullCtxPreview(fullCtxRaw: string, ctxWinRaw: string): number {
  const fullCtx = Number(fullCtxRaw);
  const ctxWin = Number(ctxWinRaw);
  const safeFull = Number.isFinite(fullCtx) ? Math.max(0, Math.round(fullCtx)) : 0;
  const safeWin = Number.isFinite(ctxWin) ? Math.max(0, Math.round(ctxWin)) : 0;
  return safeWin > 0 ? Math.min(safeFull, Math.floor(safeWin * 0.6)) : safeFull;
}

export function resolveProviderCapabilities(snapshot: SystemSettingsSnapshot | null): ProviderCapabilityStatus[] {
  if (snapshot?.capabilities?.providers?.length) {
    return snapshot.capabilities.providers;
  }
  if (!snapshot) return [];

  const seen = new Map<string, ProviderCapabilityStatus>();
  for (const [provider, model, isEmb] of [
    [snapshot.settings.ocrProvider, snapshot.settings.ocrModel, false] as const,
    [snapshot.settings.chatProvider, snapshot.settings.chatModel, false] as const,
    [snapshot.settings.embeddingProvider, snapshot.settings.embeddingModel, true] as const,
  ]) {
    if (!provider) continue;
    const entry = seen.get(provider) ?? {
      provider,
      configured: true,
      reachable: true,
      models: [],
      embeddingModels: [],
      embeddingConfigured: true,
    };
    if (isEmb && model && !entry.embeddingModels?.includes(model)) {
      entry.embeddingModels = [...(entry.embeddingModels ?? []), model];
    } else if (!isEmb && model && !entry.models.includes(model)) {
      entry.models = [...entry.models, model];
    }
    seen.set(provider, entry);
  }
  return Array.from(seen.values());
}

export function buildSettingsPatch(
  snapshot: SystemSettingsSnapshot,
  drafts: Record<NumericSettingKey, string>,
  clearedKeys: ReadonlySet<NumericSettingKey>,
  routing: RoutingDrafts,
  clearedRouting: ReadonlySet<RoutingOverrideKey>,
  confirmReindex = false,
): Partial<SystemSettingsOverrides> {
  const patch: Partial<SystemSettingsOverrides> = {};
  if (confirmReindex) {
    patch.confirmReindex = true;
  }
  for (const group of SETTING_GROUPS) {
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
  const stringKeys = [
    "ocrProvider",
    "ocrModel",
    "chatProvider",
    "chatModel",
    "embeddingProvider",
    "embeddingModel",
  ] as const;
  for (const key of stringKeys) {
    if (clearedRouting.has(key)) {
      patch[key] = null;
      continue;
    }
    const val = routing[key].trim();
    const hadOverride = snapshot.overrides[key] !== null && snapshot.overrides[key] !== undefined;
    if (hadOverride || val !== defRouting[key]) {
      patch[key] = val || null;
    }
  }

  const intRoutes = [
    ["chatContextWindowTokens", "Chat Context Window Tokens"],
    ["chatMaxOutputTokens", "Chat Max Output Tokens"],
    ["fullContextMaxTokens", "Full-Context Max Tokens"],
  ] as const;
  for (const [key, label] of intRoutes) {
    if (clearedRouting.has(key)) {
      patch[key] = null;
      continue;
    }
    const raw = routing[key].trim();
    const hadOverride = snapshot.overrides[key] !== null && snapshot.overrides[key] !== undefined;
    if (!raw) {
      if (hadOverride) patch[key] = null;
      continue;
    }
    const parsed = Number(raw);
    if (!Number.isFinite(parsed)) {
      throw new Error(`Invalid integer value for ${label}.`);
    }
    if (hadOverride || raw !== defRouting[key]) {
      patch[key] = Math.round(parsed);
    }
  }

  return patch;
}
