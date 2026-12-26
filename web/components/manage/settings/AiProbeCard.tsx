"use client";

import { Activity, Play } from "lucide-react";
import type { AdminAiDiagnosticsResult } from "../ocr-inspector/types";

interface AiProbeCardProps {
  aiProbe: AdminAiDiagnosticsResult | null;
  testingAi: boolean;
  disabled: boolean;
  onTestAi: () => void;
}

export function AiProbeCard({ aiProbe, testingAi, disabled, onTestAi }: AiProbeCardProps) {
  return (
    <section aria-label="AI and Embedding Diagnostics" className="dm-card flex flex-col gap-3 p-4 sm:p-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex flex-wrap items-center gap-3">
          <div className="flex items-center gap-2">
            <Activity className="size-4 text-tone-indigo" />
            <h3 className="text-sm font-semibold text-foreground">Test AI &amp; Embedding Configuration</h3>
          </div>
          {aiProbe && (
            <div className="flex flex-wrap items-center gap-2">
              <span
                role="status"
                className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                  aiProbe.pdfEngine.ready
                    ? "border border-emerald-500/40 bg-emerald-500/10 text-tone-emerald"
                    : "border border-rose-500/40 bg-rose-500/10 text-tone-rose"
                }`}
              >
                PDF Engine: {aiProbe.pdfEngine.ready ? "Ready" : "Unavailable"}
              </span>
              {aiProbe.ocr && (
                <span
                  role="status"
                  className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                    aiProbe.ocr.ok
                      ? "border border-emerald-500/40 bg-emerald-500/10 text-tone-emerald"
                      : "border border-rose-500/40 bg-rose-500/10 text-tone-rose"
                  }`}
                >
                  OCR: {aiProbe.ocr.provider}/{aiProbe.ocr.model} ({aiProbe.ocr.httpStatus ? `HTTP ${aiProbe.ocr.httpStatus}` : aiProbe.ocr.status})
                </span>
              )}
              <span
                role="status"
                className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                  aiProbe.chat.ok
                    ? "border border-emerald-500/40 bg-emerald-500/10 text-tone-emerald"
                    : "border border-rose-500/40 bg-rose-500/10 text-tone-rose"
                }`}
              >
                Chat: {aiProbe.chat.provider}/{aiProbe.chat.model} ({aiProbe.chat.httpStatus ? `HTTP ${aiProbe.chat.httpStatus}` : aiProbe.chat.status})
              </span>
              <span
                role="status"
                className={`inline-flex items-center gap-1.5 rounded px-2 py-0.5 font-mono text-[11px] ${
                  aiProbe.embedding.ok
                    ? "border border-indigo-500/40 bg-indigo-500/15 text-tone-indigo"
                    : "border border-rose-500/40 bg-rose-500/10 text-tone-rose"
                }`}
              >
                Embedding: {aiProbe.embedding.provider}/{aiProbe.embedding.model} ({aiProbe.embedding.dimensions ?? 0}d · {aiProbe.embedding.httpStatus ? `HTTP ${aiProbe.embedding.httpStatus}` : aiProbe.embedding.status})
              </span>
            </div>
          )}
        </div>

        <button type="button" disabled={testingAi || disabled} onClick={onTestAi} className="dm-button">
          <Play className="size-3.5 text-tone-indigo" />
          {testingAi ? "Testing…" : "Test AI & Embedding"}
        </button>
      </div>
      {aiProbe && (
        <div className="grid grid-cols-1 gap-2 border-t border-ws-line pt-2.5 text-xs sm:grid-cols-2 lg:grid-cols-4">
          <p className={aiProbe.pdfEngine.ready ? "text-ws-muted" : "text-tone-rose"}>
            <strong>PDF:</strong> {aiProbe.pdfEngine.ready ? "ONNX + Poppler + Vision ready" : aiProbe.pdfEngine.reason ?? "Unavailable"}
          </p>
          {aiProbe.ocr && (
            <p className={aiProbe.ocr.ok ? "text-ws-muted" : "text-tone-rose"}>
              <strong>OCR:</strong> {aiProbe.ocr.detail}{aiProbe.ocr.latencyMs > 0 ? ` (${aiProbe.ocr.latencyMs} ms)` : ""}
            </p>
          )}
          <p className={aiProbe.chat.ok ? "text-ws-muted" : "text-tone-rose"}>
            <strong>Chat:</strong> {aiProbe.chat.detail}{aiProbe.chat.latencyMs > 0 ? ` (${aiProbe.chat.latencyMs} ms)` : ""}
          </p>
          <p className={aiProbe.embedding.ok ? "text-ws-muted" : "text-tone-rose"}>
            <strong>Embedding:</strong> {aiProbe.embedding.detail}{aiProbe.embedding.latencyMs > 0 ? ` (${aiProbe.embedding.latencyMs} ms)` : ""}
          </p>
        </div>
      )}
    </section>
  );
}
