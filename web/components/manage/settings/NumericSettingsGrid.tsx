"use client";

import { Gauge, Layers, Lock, ScanEye } from "lucide-react";
import type { SystemSettingsSnapshot } from "../ocr-inspector/types";
import {
  SETTING_GROUPS,
  type FieldDef,
  type FieldGroup,
  type NumericSettingKey,
} from "./settingsSchema";

const GROUP_ICONS: Record<FieldGroup["icon"], typeof Layers> = {
  layers: Layers,
  scan: ScanEye,
  gauge: Gauge,
};

interface NumericSettingsGridProps {
  snapshot: SystemSettingsSnapshot;
  drafts: Record<NumericSettingKey, string>;
  clearedKeys: ReadonlySet<NumericSettingKey>;
  onChange: (field: FieldDef, rawValue: string) => void;
  onClearOverride: (field: FieldDef) => void;
}

export function NumericSettingsGrid({
  snapshot,
  drafts,
  clearedKeys,
  onChange,
  onClearOverride,
}: NumericSettingsGridProps) {
  return (
    <>
      <section aria-label="Runtime override parameter groups" className="grid grid-cols-1 gap-4 lg:grid-cols-3">
        {SETTING_GROUPS.map((group) => {
          const Icon = GROUP_ICONS[group.icon];
          return (
            <article key={group.title} className="dm-card flex flex-col gap-4 p-4 sm:p-5">
              <div className="flex items-center gap-2.5 border-b border-ws-line pb-3">
                <span className="inline-flex size-8 items-center justify-center rounded-md border border-ws-line bg-ws-hover text-tone-indigo">
                  <Icon className="size-4" />
                </span>
                <div>
                  <h3 className="text-sm font-semibold text-foreground">{group.title}</h3>
                  <p className="text-xs text-ws-muted">{group.subtitle}</p>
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
                        <label htmlFor={`setting-${field.key}`} className="text-xs font-medium text-foreground">
                          {field.label}
                        </label>
                        <div className="flex items-center gap-1.5">
                          <span
                            className={`rounded px-1.5 py-0.5 text-[11px] font-medium ${
                              isOverridden
                                ? "border border-indigo-500/40 bg-indigo-500/15 text-tone-indigo"
                                : "border border-ws-line bg-ws-hover text-ws-muted"
                            }`}
                          >
                            {isOverridden ? "DB Override" : ".env default"}
                          </span>
                          {isOverridden && (
                            <button
                              type="button"
                              onClick={() => onClearOverride(field)}
                              className="text-[11px] text-tone-indigo hover:opacity-80"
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
                          onChange={(e) => onChange(field, e.target.value)}
                          className="dm-field h-9 w-full py-1 font-mono text-xs tabular-nums"
                        />
                        {field.unit && <span className="shrink-0 font-mono text-xs text-ws-muted">{field.unit}</span>}
                      </div>

                      <div className="flex items-center justify-between gap-2 text-[11px] text-ws-muted">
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

      <section aria-label="Active .env and Embedding Baseline" className="dm-card flex flex-col gap-3 bg-ws-rail p-4 sm:p-5">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            <Lock className="size-3.5 text-ws-muted" />
            <h3 className="text-xs font-semibold uppercase tracking-wide text-foreground">
              Active .env Baseline
            </h3>
          </div>
          <span className="text-[11px] text-ws-muted">Read-only · Configured via .env.local / appsettings.json</span>
        </div>

        <div className="grid grid-cols-1 gap-2.5 sm:grid-cols-2 lg:grid-cols-4">
          <div className="rounded-md border border-ws-line bg-background px-3 py-2 text-xs">
            <p className="text-ws-muted">Vision OCR (.env)</p>
            <p className="mt-0.5 font-mono text-foreground">
              {snapshot.baseline.ocrProvider ?? snapshot.baseline.aiProvider} · {snapshot.baseline.ocrModel ?? snapshot.baseline.chatModel}
            </p>
          </div>
          <div className="rounded-md border border-ws-line bg-background px-3 py-2 text-xs">
            <p className="text-ws-muted">Chat / RAG (.env)</p>
            <p className="mt-0.5 font-mono text-tone-emerald">
              {snapshot.baseline.chatProvider ?? snapshot.baseline.aiProvider} · {snapshot.baseline.chatModel}
            </p>
          </div>
          <div className="rounded-md border border-ws-line bg-background px-3 py-2 text-xs">
            <p className="text-ws-muted">Decoupled Embedding</p>
            <p className="mt-0.5 font-mono text-tone-indigo">
              {snapshot.baseline.embeddingProvider} · {snapshot.baseline.embeddingModel} ({snapshot.baseline.embeddingDimensions}d)
            </p>
          </div>
          <div className="rounded-md border border-ws-line bg-background px-3 py-2 text-xs">
            <p className="text-ws-muted">Chunking, Auth &amp; Poppler</p>
            <p className="mt-0.5 font-mono text-foreground">
              {snapshot.baseline.chunkMaxChars}/{snapshot.baseline.chunkOverlapChars}c · FullCtx {snapshot.baseline.fullContextMaxTokens} · {snapshot.baseline.authMode}
            </p>
          </div>
        </div>
      </section>
    </>
  );
}
