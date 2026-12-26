import { API_URL } from "../../lib/apiOrigin.mjs";
import type {
  Citation,
  EngineStatus,
  IngestionStageName,
  LayoutStats,
  Message,
  PdfStageSummary,
  WorkspaceFailure,
} from "./types";

export { API_URL };

class ApiError extends Error {
  constructor(readonly status: number, message: string, readonly resetAtUtc?: string, readonly code?: string) {
    super(message);
  }
}

export async function apiRequest(path: string, init: RequestInit = {}) {
  const response = await fetch(`${API_URL}${path}`, { ...init, credentials: "include" });
  if (response.ok) return response;
  const detail = await response.json().catch(() => null);
  const message = response.status === 401 ? "Session expired or invalid — please sign in at /login to continue."
    : response.status === 403 ? "Your account cannot access this workspace."
    : detail?.error ?? (response.status === 429 ? "Your daily quota has been reached." : `Request failed (${response.status}).`);
  throw new ApiError(response.status, message, detail?.resetAtUtc, detail?.code);
}

export async function apiJson<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await apiRequest(path, init);
  if (response.status === 204 || response.headers.get("content-length") === "0") {
    return undefined as T;
  }
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

export async function checkEngineReadiness(signal?: AbortSignal): Promise<EngineStatus> {
  try {
    const response = await fetch(`${API_URL}/health/ready`, { credentials: "include", signal });
    if (response.ok) return { ready: true };
    const detail = await response.json().catch(() => null);
    return {
      ready: false,
      code: detail?.code,
      error: detail?.error ?? `Readiness check returned HTTP ${response.status}.`,
      reason: detail?.reason,
    };
  } catch (error) {
    if (error instanceof DOMException && error.name === "AbortError") throw error;
    return { ready: true };
  }
}

export function jsonBody(body: unknown, method = "POST"): RequestInit {
  return { method, headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) };
}

export function failureFrom(error: unknown): WorkspaceFailure {
  return error instanceof ApiError ? { status: error.status, message: error.message, resetAtUtc: error.resetAtUtc }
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

export async function dismissWorkspaceDocument(documentId: string): Promise<void> {
  await apiRequest(`/api/documents/${documentId}?preserveLogs=true`, { method: "DELETE" });
}

export async function waitForJob(
  jobId: string,
  update: (label: string) => void,
  signal?: AbortSignal,
  attempts = Number.POSITIVE_INFINITY,
  intervalMs?: number,
) {
  for (let attempt = 0; attempt < attempts; attempt++) {
    signal?.throwIfAborted();
    const delayMs = intervalMs ?? (attempt < 15 ? 500 : 1500);
    await new Promise((resolve) => setTimeout(resolve, delayMs));
    signal?.throwIfAborted();
    const job = await apiJson<IngestionJob>(`/api/jobs/${jobId}`, { signal });
    signal?.throwIfAborted();
    if (job.status === "Failed") throw new Error(job.errorMessage ?? "Ingestion failed.");
    const label = formatJobProgress(job);
    if (job.status === "Ready") return label;
    update(label);
  }
  throw new Error("The source is still processing. Refresh later to check its status.");
}
