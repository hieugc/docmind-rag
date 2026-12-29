import {
  API_URL,
  ApiError,
  apiJson,
  apiRequest,
  HttpError,
  jsonBody,
} from "../../lib/httpClient.ts";
import type {
  Citation,
  EngineStatus,
  IngestionStageName,
  LayoutStats,
  Message,
  PdfStageSummary,
  WorkspaceFailure,
} from "./types";

export { API_URL, apiJson, apiRequest, jsonBody };

export async function checkEngineReadiness(signal?: AbortSignal): Promise<EngineStatus> {
  try {
    await apiRequest("/health/ready", { signal });
    return { ready: true };
  } catch (error) {
    if (error instanceof DOMException && error.name === "AbortError") throw error;
    if (error instanceof HttpError) {
      return {
        ready: false,
        code: error.code,
        error: error.message,
        reason: error.reason,
      };
    }
    return { ready: true };
  }
}

export function failureFrom(error: unknown): WorkspaceFailure {
  return error instanceof ApiError
    ? {
        status: error.status,
        message: error.message,
        resetAtUtc: error.resetAtUtc,
        code: error.code,
        contactEmail: error.contactEmail,
      }
    : { message: error instanceof Error ? error.message : "The request could not be completed." };
}

export function messagesAfterChatError(messages: Message[], userId: string, assistantId: string, error: unknown) {
  if (error instanceof ApiError && (error.code === "session_notebook_mismatch" || error.code === "session_unavailable")) {
    return messages.filter((message) => message.id !== userId && message.id !== assistantId);
  }
  return messages.filter((message) => message.id !== assistantId || message.content.length > 0);
}

export function formatCitation(citation: import("./types").Citation): string {
  const meta = citation.sourceMeta;
  if (meta?.sheet) return `${meta.sheet}${meta.rowStart ? ` · rows ${meta.rowStart}–${meta.rowEnd ?? meta.rowStart}` : ""}`;
  if (meta?.xpath) return meta.xpath;
  const page = meta?.page ?? citation.pageNumber;
  return page ? `PDF p.${page}${meta?.figureIndex ? ` · Figure ${meta.figureIndex}` : ""}` : citation.fileName;
}

export function formatCitationLabel(citation: Citation): string {
  const meta = citation.sourceMeta;
  if (meta?.sheet) {
    return `${citation.fileName} · ${meta.sheet}${meta.rowStart ? ` · rows ${meta.rowStart}–${meta.rowEnd ?? meta.rowStart}` : ""}`;
  }
  if (meta?.xpath) return `${citation.fileName} · ${meta.xpath}`;
  const page = meta?.page ?? citation.pageNumber;
  if (page) return `${citation.fileName} · p.${page}${meta?.figureIndex ? ` · Figure ${meta.figureIndex}` : ""}`;

  const section = citation.sectionTitle?.trim();
  const baseName = citation.fileName.replace(/\.[^.]+$/, "");
  if (
    section
    && section.toLowerCase() !== citation.fileName.toLowerCase()
    && section.toLowerCase() !== baseName.toLowerCase()
  ) {
    return `${citation.fileName} · ${section}`;
  }
  return citation.fileName;
}

type IngestionJob = {
  status: string;
  errorMessage?: string;
  processedPages?: number;
  totalPages?: number;
  startStage?: string | null;
  currentStage?: string | null;
  stages?: PdfStageSummary | null;
  routes?: Record<string, number>;
  reviewPages?: number[];
  layoutStats?: LayoutStats | null;
};

const STAGE_LABEL_PREFIX: Record<string, string> = {
  Render: "S1 Render",
  Layout: "S2 Layout",
  Ocr: "S3 OCR",
  Embed: "S4 Embed",
};

export function formatJobProgress(job: IngestionJob): string {
  const parts: string[] = [];
  if (job.currentStage) {
    const label = STAGE_LABEL_PREFIX[job.currentStage] ?? job.currentStage;
    const key = job.currentStage.toLowerCase() as keyof PdfStageSummary;
    const metric = job.stages?.[key];
    if (metric && metric.total > 0) {
      parts.push(`${label} ${metric.completed}/${metric.total}`);
    } else {
      parts.push(label);
    }
  }
  if (!job.totalPages && !job.layoutStats) {
    return parts.length > 0 ? parts.join(" · ") : job.status;
  }
  if (job.totalPages) {
    parts.push(`${job.processedPages ?? 0}/${job.totalPages} pages`);
    for (const [route, count] of Object.entries(job.routes ?? {})) parts.push(`${route} ${count}`);
    if (job.reviewPages?.length) parts.push(`review ${job.reviewPages.length}`);
  }
  if (job.layoutStats) {
    parts.push(`${job.layoutStats.ocrRegionsProcessed} regions`);
    if (job.layoutStats.discardedNoiseRegions > 0) parts.push(`${job.layoutStats.discardedNoiseRegions} noise`);
    if (job.layoutStats.ocrCacheHits > 0) parts.push(`${job.layoutStats.ocrCacheHits} cached`);
    if (job.layoutStats.duplicateSegments > 0) parts.push(`${job.layoutStats.duplicateSegments} dupes`);
  }
  return parts.join(" · ");
}

export async function reprocessDocument(
  documentId: string,
  fromStage: IngestionStageName = "auto",
): Promise<{ id: string; version: number; jobId: string; status: string; startStage?: string }> {
  return apiJson(`/api/documents/${documentId}/reprocess?fromStage=${encodeURIComponent(fromStage)}`, {
    method: "POST",
  });
}

export function partitionCitations(content: string, citations: Citation[], maxDefault = 8): {
  visible: Citation[];
  hiddenCount: number;
} {
  if (citations.length <= maxDefault) {
    return { visible: citations, hiddenCount: 0 };
  }
  const citedIndices: number[] = [];
  const seen = new Set<number>();
  for (const match of content.matchAll(/\[(\d+)\]/g)) {
    const idx = Number(match[1]);
    if (!seen.has(idx)) {
      seen.add(idx);
      citedIndices.push(idx);
    }
  }
  const byIndex = new Map(citations.map((c) => [c.index, c]));
  const prioritized: Citation[] = [];
  const added = new Set<number>();
  for (const idx of citedIndices) {
    const item = byIndex.get(idx);
    if (item && !added.has(item.index)) {
      prioritized.push(item);
      added.add(item.index);
    }
  }
  for (const item of citations) {
    if (prioritized.length >= maxDefault) break;
    if (!added.has(item.index)) {
      prioritized.push(item);
      added.add(item.index);
    }
  }
  const visible = prioritized.slice(0, maxDefault);
  return { visible, hiddenCount: Math.max(0, citations.length - visible.length) };
}

export interface ReferencedCitationPartition {
  visible: Citation[];
  uncitedCount: number;
  citedIndices: Set<number>;
  hasExplicitCitations: boolean;
}

export function partitionReferencedCitations(content: string, citations: Citation[]): ReferencedCitationPartition {
  const citedIndices = new Set<number>();
  const referenced: Citation[] = [];
  const byIndex = new Map(citations.map((c) => [c.index, c]));

  for (const match of content.matchAll(/\[(\d+)\]/g)) {
    const idx = Number(match[1]);
    const item = byIndex.get(idx);
    if (item && !citedIndices.has(idx)) {
      citedIndices.add(idx);
      referenced.push(item);
    }
  }

  if (referenced.length > 0) {
    return {
      visible: referenced,
      uncitedCount: Math.max(0, citations.length - referenced.length),
      citedIndices,
      hasExplicitCitations: true,
    };
  }

  const fallback = partitionCitations(content, citations, 8);
  return {
    visible: fallback.visible,
    uncitedCount: fallback.hiddenCount,
    citedIndices,
    hasExplicitCitations: false,
  };
}

export async function dismissWorkspaceDocument(documentId: string): Promise<void> {
  await apiRequest(`/api/documents/${documentId}?preserveLogs=true`, { method: "DELETE" });
}

async function waitWhileHidden(signal?: AbortSignal): Promise<void> {
  if (typeof document === "undefined" || !document.hidden) return;
  await new Promise<void>((resolve, reject) => {
    const onVisibility = () => {
      if (!document.hidden) {
        cleanup();
        resolve();
      }
    };
    const onAbort = () => {
      cleanup();
      reject(signal?.reason ?? new DOMException("Aborted", "AbortError"));
    };
    const cleanup = () => {
      document.removeEventListener("visibilitychange", onVisibility);
      signal?.removeEventListener("abort", onAbort);
    };
    document.addEventListener("visibilitychange", onVisibility);
    signal?.addEventListener("abort", onAbort, { once: true });
  });
}

export async function waitForJob(
  jobId: string,
  update: (label: string) => void,
  signal?: AbortSignal,
  attempts = Number.POSITIVE_INFINITY,
  intervalMs?: number,
) {
  let transientFailures = 0;
  for (let attempt = 0; attempt < attempts; attempt++) {
    signal?.throwIfAborted();
    await waitWhileHidden(signal);
    const baseDelay = intervalMs ?? (attempt < 15 ? 500 : 1500);
    const delayMs = transientFailures > 0
      ? Math.min(baseDelay * (2 ** transientFailures), 10_000)
      : baseDelay;
    await new Promise((resolve) => setTimeout(resolve, delayMs));
    signal?.throwIfAborted();
    await waitWhileHidden(signal);
    try {
      const job = await apiJson<IngestionJob>(`/api/jobs/${jobId}`, { signal });
      transientFailures = 0;
      signal?.throwIfAborted();
      if (job.status === "Failed") throw new Error(job.errorMessage ?? "Ingestion failed.");
      const label = formatJobProgress(job);
      if (job.status === "Ready") return label;
      update(label);
    } catch (error) {
      if (signal?.aborted) throw error;
      const status = (error as { status?: number } | undefined)?.status;
      const isTransient = error instanceof TypeError || (typeof status === "number" && (status >= 500 || status === 429));
      if (!isTransient || transientFailures >= 5) throw error;
      transientFailures++;
    }
  }
  throw new Error("The source is still processing. Refresh later to check its status.");
}
