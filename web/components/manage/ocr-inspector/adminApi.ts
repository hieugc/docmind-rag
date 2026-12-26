import { API_URL as ADMIN_API_URL } from "../../../lib/apiOrigin.mjs";
import type { AccountUsageTelemetry, UpdateAccountPatch } from "../accountUsage";
import type {
  AdminInspectorChunk,
  AdminInspectorListResponse,
  AdminInspectorPageResponse,
  AdminAiDiagnosticsResult,
  IngestionStageName,
  OcrPageDiagnostics,
  OverlayBox,
  PipelineStageCard,
  SystemSettingsOverrides,
  SystemSettingsSnapshot,
} from "./types";

export interface AdminProvisionedAccount {
  id: string;
  label: string;
  email?: string | null;
  hasPassword?: boolean;
  role: string;
  tenantId: string;
  maxNotebooks: number;
  maxDocuments: number;
  maxFileSizeBytes: number;
  maxRequestsPerDay: number;
  maxOcrPagesPerFile?: number;
  maxOcrPagesPerDay?: number;
  maxTotalOcrPages?: number;
  totalOcrPagesUsed?: number;
  requestsUsedToday: number;
  quotaResetAtUtc: string;
  expiresAtUtc: string;
  isRevoked: boolean;
  inviteRedeemedAtUtc?: string | null;
  createdAtUtc: string;
  usage?: AccountUsageTelemetry | null;
}

export interface ProvisionAccountPayload {
  label: string;
  email: string | null;
  password: string | null;
  maxNotebooks: number;
  maxDocuments: number;
  maxRequestsPerDay: number;
  ttlHours: number;
  seedSampleDocs: boolean;
  maxOcrPagesPerFile: number;
  maxOcrPagesPerDay: number;
  maxTotalOcrPages: number;
}

export { ADMIN_API_URL };

export class AdminApiError extends Error {
  readonly status: number;
  readonly resetAtUtc?: string;
  readonly code?: string;

  constructor(status: number, message: string, resetAtUtc?: string, code?: string) {
    super(message);
    this.status = status;
    this.resetAtUtc = resetAtUtc;
    this.code = code;
  }
}

export function adminHeaders(adminKey: string, extra?: HeadersInit): Headers {
  const headers = new Headers(extra);
  if (adminKey.trim()) headers.set("X-Admin-Key", adminKey.trim());
  return headers;
}

export async function adminRequest(path: string, adminKey: string, init: RequestInit = {}): Promise<Response> {
  const response = await fetch(`${ADMIN_API_URL}${path}`, {
    ...init,
    headers: adminHeaders(adminKey, init.headers),
    credentials: "include",
  });
  if (response.ok) return response;

  const detail = await response.json().catch(() => null);
  const message =
    response.status === 401
      ? "Admin authentication required. Enter X-Admin-Key or sign in."
      : response.status === 403
        ? "Admin role required to inspect cross-tenant OCR diagnostics."
        : detail?.error ??
          (response.status === 429
            ? "OCR or request rate limit reached."
            : `Inspector request failed (${response.status}).`);
  throw new AdminApiError(response.status, message, detail?.resetAtUtc, detail?.code);
}

export async function fetchInspectorDocuments(
  adminKey: string,
  filters: { tenantId?: string; notebookId?: string; status?: string },
  signal?: AbortSignal,
): Promise<AdminInspectorListResponse> {
  const params = new URLSearchParams();
  if (filters.tenantId) params.set("tenantId", filters.tenantId);
  if (filters.notebookId) params.set("notebookId", filters.notebookId);
  if (filters.status) params.set("status", filters.status);
  const query = params.toString();
  const res = await adminRequest(`/api/admin/ocr-inspector/documents${query ? `?${query}` : ""}`, adminKey, { signal });
  return res.json();
}

export async function fetchInspectorPage(
  adminKey: string,
  documentId: string,
  pageNumber: number,
  signal?: AbortSignal,
): Promise<AdminInspectorPageResponse> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/pages/${pageNumber}`,
    adminKey,
    { signal },
  );
  return res.json();
}

export async function fetchPreviewBlob(
  adminKey: string,
  documentId: string,
  pageNumber: number,
  signal?: AbortSignal,
): Promise<Blob> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/pages/${pageNumber}/preview`,
    adminKey,
    { signal },
  );
  return res.blob();
}

export async function adminReOcrPage(
  adminKey: string,
  documentId: string,
  pageNumber: number,
): Promise<{ confidence: number; chunks: AdminInspectorChunk[] }> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/pages/${pageNumber}/re-ocr`,
    adminKey,
    { method: "POST" },
  );
  return res.json();
}

export async function adminReprocessDocument(
  adminKey: string,
  documentId: string,
  fromStage: IngestionStageName = "auto",
): Promise<{ id: string; version: number; jobId: string; status: string; startStage?: string }> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/reprocess?fromStage=${encodeURIComponent(fromStage)}`,
    adminKey,
    { method: "POST" },
  );
  return res.json();
}

export async function adminSaveChunk(
  adminKey: string,
  chunkId: string,
  content: string,
): Promise<AdminInspectorChunk> {
  const res = await adminRequest(`/api/admin/ocr-inspector/chunks/${chunkId}`, adminKey, {
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ content, markReviewed: true }),
  });
  return res.json();
}

export async function fetchAdminSettings(
  adminKey: string,
  signal?: AbortSignal,
): Promise<SystemSettingsSnapshot> {
  const res = await adminRequest("/api/admin/settings", adminKey, { signal });
  return res.json();
}

export async function updateAdminSettings(
  adminKey: string,
  patch: Partial<SystemSettingsOverrides>,
): Promise<SystemSettingsSnapshot> {
  const res = await adminRequest("/api/admin/settings", adminKey, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(patch),
  });
  return res.json();
}

export async function resetAdminSettings(adminKey: string): Promise<SystemSettingsSnapshot> {
  const res = await adminRequest("/api/admin/settings/reset", adminKey, { method: "POST" });
  return res.json();
}

export async function testAdminAiConfig(adminKey: string): Promise<AdminAiDiagnosticsResult> {
  const res = await adminRequest("/api/admin/settings/test-ai", adminKey, { method: "POST" });
  return res.json();
}

export async function adminPurgeDocument(adminKey: string, documentId: string): Promise<void> {
  await adminRequest(`/api/admin/ocr-inspector/documents/${documentId}`, adminKey, { method: "DELETE" });
}

export async function listProvisionedAccounts(
  adminKey: string,
  signal?: AbortSignal,
): Promise<AdminProvisionedAccount[]> {
  const res = await adminRequest("/api/admin/accounts", adminKey, { signal });
  return res.json();
}

export async function provisionAccount(
  adminKey: string,
  payload: ProvisionAccountPayload,
): Promise<{ inviteToken: string }> {
  const res = await adminRequest("/api/admin/accounts", adminKey, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
  return res.json();
}

export async function patchProvisionedAccount(
  adminKey: string,
  id: string,
  patch: UpdateAccountPatch,
): Promise<AdminProvisionedAccount> {
  const res = await adminRequest(`/api/admin/accounts/${id}`, adminKey, {
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(patch),
  });
  return res.json();
}

export function buildOverlayBoxes(
  diagnostics: OcrPageDiagnostics,
  options: { showAbandon: boolean; orderMode: "xycut" | "onnx" },
): OverlayBox[] {
  const width = diagnostics.imageWidth;
  const height = diagnostics.imageHeight;
  if (width <= 0 || height <= 0) return [];

  const regionByOrder = new Map(diagnostics.regions.map((region) => [region.orderIndex, region]));
  const items: OverlayBox[] = [];

  if (options.orderMode === "onnx" && diagnostics.rawDetections.length > 0) {
    for (const raw of diagnostics.rawDetections) {
      if ((raw.isNoise || raw.isDuplicate) && !options.showAbandon) continue;
      const kept = raw.keptOrderIndex != null ? regionByOrder.get(raw.keptOrderIndex) : undefined;
      items.push({
        key: `raw-${raw.rawIndex}`,
        labelIndex: raw.rawIndex + 1,
        orderIndex: raw.keptOrderIndex ?? null,
        rawIndex: raw.rawIndex,
        regionType: raw.regionType,
        confidence: raw.confidence,
        leftPct: clampPct((raw.left / width) * 100),
        topPct: clampPct((raw.top / height) * 100),
        widthPct: clampPct(((raw.right - raw.left) / width) * 100),
        heightPct: clampPct(((raw.bottom - raw.top) / height) * 100),
        isNoise: raw.isNoise,
        isDuplicate: raw.isDuplicate,
        batchIndex: kept?.batchIndex ?? null,
        outcome: raw.isNoise ? "Discarded" : raw.isDuplicate ? "Duplicate" : (kept?.outcome ?? "Pass"),
        cacheHit: kept?.cacheHit ?? false,
      });
    }
    return items;
  }

  for (const reg of diagnostics.regions) {
    items.push({
      key: `ord-${reg.orderIndex}`,
      labelIndex: reg.orderIndex + 1,
      orderIndex: reg.orderIndex,
      rawIndex: reg.rawIndex,
      regionType: reg.regionType,
      confidence: reg.confidence,
      leftPct: clampPct((reg.left / width) * 100),
      topPct: clampPct((reg.top / height) * 100),
      widthPct: clampPct(((reg.right - reg.left) / width) * 100),
      heightPct: clampPct(((reg.bottom - reg.top) / height) * 100),
      isNoise: false,
      isDuplicate: false,
      batchIndex: reg.batchIndex,
      outcome: reg.outcome,
      cacheHit: reg.cacheHit,
    });
  }

  if (options.showAbandon) {
    for (const raw of diagnostics.rawDetections) {
      if (!raw.isNoise && !raw.isDuplicate) continue;
      items.push({
        key: `noise-${raw.rawIndex}`,
        labelIndex: raw.rawIndex + 1,
        orderIndex: null,
        rawIndex: raw.rawIndex,
        regionType: raw.regionType,
        confidence: raw.confidence,
        leftPct: clampPct((raw.left / width) * 100),
        topPct: clampPct((raw.top / height) * 100),
        widthPct: clampPct(((raw.right - raw.left) / width) * 100),
        heightPct: clampPct(((raw.bottom - raw.top) / height) * 100),
        isNoise: raw.isNoise,
        isDuplicate: raw.isDuplicate,
        batchIndex: null,
        outcome: raw.isNoise ? "Discarded" : "Duplicate",
        cacheHit: false,
      });
    }
  }

  return items;
}

export function buildPipelineStages(
  pageDiag: OcrPageDiagnostics,
  chunks: AdminInspectorChunk[],
  isSynthesized: boolean,
): PipelineStageCard[] {
  const hasRaster = pageDiag.imageWidth > 0 && pageDiag.imageHeight > 0;
  const ocrFailed = pageDiag.pageOutcome === "Failed" || pageDiag.batches.some((b) => b.outcome === "Failed");
  const hasUnstructured = pageDiag.regions.some((r) => r.outcome === "Unstructured");
  const needsReviewCount = chunks.filter((c) => c.needsReview).length;

  return [
    {
      id: "poppler",
      title: "1. Poppler Raster",
      primary: hasRaster ? `${pageDiag.imageWidth}×${pageDiag.imageHeight}` : pageDiag.extractionMethod,
      secondary: isSynthesized ? "No raster stored" : `${pageDiag.timings.popplerMs} ms · Pass`,
      status: hasRaster ? "pass" : "idle",
    },
    {
      id: "onnx",
      title: "2. DocLayout-YOLO",
      primary: `${pageDiag.totalDetected} det · ${pageDiag.discardedNoiseCount} noise`,
      secondary: `${pageDiag.timings.onnxMs} ms · ${pageDiag.duplicateCount} dup`,
      status: pageDiag.totalDetected > 0 ? "pass" : "idle",
    },
    {
      id: "xycut",
      title: "3. XyCut Order",
      primary: pageDiag.keptRegionCount > 0 ? `Sorted 01..${String(pageDiag.keptRegionCount).padStart(2, "0")}` : "0 regions",
      secondary: `${pageDiag.timings.xyCutMs} ms · Pass`,
      status: pageDiag.keptRegionCount > 0 ? "pass" : "idle",
    },
    {
      id: "crop",
      title: "4. Crop & Bbox",
      primary: `+${pageDiag.regionCropPaddingPx}px · ${pageDiag.keptRegionCount} crops`,
      secondary: `${pageDiag.timings.cropMs} ms · Pass`,
      status: pageDiag.keptRegionCount > 0 ? "pass" : "idle",
    },
    {
      id: "ocr",
      title: "5. Vision OCR",
      primary: `${pageDiag.cacheHits} HIT / ${pageDiag.cacheMisses} MISS`,
      secondary: `${pageDiag.timings.visionOcrMs} ms · ${ocrFailed ? "Err" : hasUnstructured ? "Warn" : "Pass"}`,
      status: ocrFailed ? "error" : hasUnstructured ? "warning" : "pass",
    },
    {
      id: "chunker",
      title: "6. Chunker/Vector",
      primary: `${chunks.length} chunks`,
      secondary: ocrFailed ? "Blocked by OCR err" : `${needsReviewCount} needsReview`,
      status: ocrFailed ? "warning" : needsReviewCount > 0 ? "warning" : chunks.length > 0 ? "pass" : "idle",
    },
  ];
}

function clampPct(value: number): number {
  if (!Number.isFinite(value)) return 0;
  return Math.max(0, Math.min(100, Number(value.toFixed(3))));
}
