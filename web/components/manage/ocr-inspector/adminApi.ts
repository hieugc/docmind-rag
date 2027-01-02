import {
  API_URL as ADMIN_API_URL,
  AdminApiError,
  adminJson,
  adminRequest,
} from "../../../lib/httpClient.ts";
import type { AccountUsageTelemetry, UpdateAccountPatch } from "../accountUsage";
import type {
  AdminInspectorChunk,
  AdminInspectorListResponse,
  AdminInspectorPageResponse,
  AdminAiDiagnosticsResult,
  IngestionStageName,
  OcrGoldenDatasetExport,
  OcrLearningAnalytics,
  OcrPageDiagnostics,
  OverlayBox,
  PipelineStageCard,
  ReembedBatchResult,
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
  maxOcrPagesPerFile?: number | null;
  systemMaxOcrPagesPerFile?: number | null;
  effectiveMaxOcrPagesPerFile?: number | null;
  maxOcrPagesPerDay?: number | null;
  systemMaxOcrPagesPerDay?: number | null;
  effectiveMaxOcrPagesPerDay?: number | null;
  maxTotalOcrPages?: number | null;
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
  maxOcrPagesPerFile: number | null;
  maxOcrPagesPerDay: number | null;
  maxTotalOcrPages: number;
}

export { ADMIN_API_URL, AdminApiError, adminJson, adminRequest };

export async function fetchInspectorDocuments(
  filters: { tenantId?: string; notebookId?: string; status?: string; needsReview?: boolean },
  signal?: AbortSignal,
): Promise<AdminInspectorListResponse> {
  const params = new URLSearchParams();
  if (filters.tenantId) params.set("tenantId", filters.tenantId);
  if (filters.notebookId) params.set("notebookId", filters.notebookId);
  if (filters.status) params.set("status", filters.status);
  if (filters.needsReview) params.set("needsReview", "true");
  const query = params.toString();
  const res = await adminRequest(`/api/admin/ocr-inspector/documents${query ? `?${query}` : ""}`, { signal });
  return res.json();
}

export async function fetchInspectorPage(
  documentId: string,
  pageNumber: number,
  signal?: AbortSignal,
): Promise<AdminInspectorPageResponse> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/pages/${pageNumber}`,
    { signal },
  );
  return res.json();
}

export async function fetchPreviewBlob(
  documentId: string,
  pageNumber: number,
  signal?: AbortSignal,
): Promise<Blob> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/pages/${pageNumber}/preview`,
    { signal },
  );
  return res.blob();
}

export async function adminReOcrPage(
  documentId: string,
  pageNumber: number,
): Promise<{ confidence: number; chunks: AdminInspectorChunk[] }> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/pages/${pageNumber}/re-ocr`,
    { method: "POST" },
  );
  return res.json();
}

export async function adminReprocessDocument(
  documentId: string,
  fromStage: IngestionStageName = "auto",
): Promise<{ id: string; version: number; jobId: string; status: string; startStage?: string }> {
  const res = await adminRequest(
    `/api/admin/ocr-inspector/documents/${documentId}/reprocess?fromStage=${encodeURIComponent(fromStage)}`,
    { method: "POST" },
  );
  return res.json();
}

export async function adminSaveChunk(
  chunkId: string,
  content: string,
  options?: { rowVersion?: number; errorCategory?: string; reason?: string },
): Promise<AdminInspectorChunk> {
  const headers: Record<string, string> = { "Content-Type": "application/json" };
  if (options?.rowVersion != null) {
    headers["If-Match"] = `"${options.rowVersion}"`;
  }
  const res = await adminRequest(`/api/admin/ocr-inspector/chunks/${chunkId}`, {
    method: "PATCH",
    headers,
    body: JSON.stringify({
      content,
      markReviewed: true,
      errorCategory: options?.errorCategory || null,
      reason: options?.reason || null,
    }),
  });
  return res.json();
}

export async function adminApproveDocument(
  documentId: string,
  reason?: string,
): Promise<{ id: string; ocrQualityStatus: string; needsReviewPageCount: number; rowVersion: number }> {
  const res = await adminRequest(`/api/admin/ocr-inspector/documents/${documentId}/approve`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ reason: reason || null }),
  });
  return res.json();
}

export async function adminRejectDocument(
  documentId: string,
  reason?: string,
): Promise<{ id: string; ocrQualityStatus: string; rowVersion: number }> {
  const res = await adminRequest(`/api/admin/ocr-inspector/documents/${documentId}/reject`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ reason: reason || null }),
  });
  return res.json();
}

export async function fetchOcrAnalytics(
  tenantId?: string,
  signal?: AbortSignal,
): Promise<OcrLearningAnalytics> {
  const q = tenantId ? `?tenantId=${encodeURIComponent(tenantId)}` : "";
  const res = await adminRequest(`/api/admin/ocr-inspector/analytics${q}`, { signal });
  return res.json();
}

export async function exportOcrGoldenDataset(options?: {
  tenantId?: string;
  limit?: number;
  anonymized?: boolean;
}): Promise<OcrGoldenDatasetExport> {
  const params = new URLSearchParams();
  if (options?.tenantId) params.set("tenantId", options.tenantId);
  if (options?.limit) params.set("limit", String(options.limit));
  if (options?.anonymized) params.set("anonymized", "true");
  const q = params.toString();
  const res = await adminRequest(`/api/admin/ocr-inspector/golden-dataset${q ? `?${q}` : ""}`);
  return res.json();
}

export async function fetchAdminSettings(
  signal?: AbortSignal,
): Promise<SystemSettingsSnapshot> {
  const res = await adminRequest("/api/admin/settings", { signal });
  return res.json();
}

export async function updateAdminSettings(
  patch: Partial<SystemSettingsOverrides>,
): Promise<SystemSettingsSnapshot> {
  const res = await adminRequest("/api/admin/settings", {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(patch),
  });
  return res.json();
}

export async function resetAdminSettings(confirmReindex = false): Promise<SystemSettingsSnapshot> {
  const res = await adminRequest("/api/admin/settings/reset", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ confirmReindex }),
  });
  return res.json();
}

export async function reindexPendingDocuments(maxDocuments = 10): Promise<ReembedBatchResult> {
  const res = await adminRequest("/api/admin/settings/reindex-pending", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ maxDocuments }),
  });
  return res.json();
}

export async function testAdminAiConfig(): Promise<AdminAiDiagnosticsResult> {
  const res = await adminRequest("/api/admin/settings/test-ai", { method: "POST" });
  return res.json();
}

export async function adminPurgeDocument(documentId: string): Promise<void> {
  await adminRequest(`/api/admin/ocr-inspector/documents/${documentId}`, { method: "DELETE" });
}

export async function listProvisionedAccounts(
  signal?: AbortSignal,
): Promise<AdminProvisionedAccount[]> {
  const res = await adminRequest("/api/admin/accounts", { signal });
  return res.json();
}

export async function provisionAccount(
  payload: ProvisionAccountPayload,
): Promise<{ inviteToken: string }> {
  const res = await adminRequest("/api/admin/accounts", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
  return res.json();
}

export async function patchProvisionedAccount(
  id: string,
  patch: UpdateAccountPatch,
): Promise<AdminProvisionedAccount> {
  const res = await adminRequest(`/api/admin/accounts/${id}`, {
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(patch),
  });
  return res.json();
}

export async function purgeAccountData(
  id: string,
): Promise<{
  accountId: string;
  tenantId: string;
  deletedDocuments: number;
  deletedNotebooks: number;
  deletedSessions: number;
  revoked: boolean;
}> {
  const res = await adminRequest(`/api/admin/accounts/${id}/data`, {
    method: "DELETE",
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
  const isFullPage = pageDiag.extractionMethod === "FullPageVision";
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
      title: "2. Layout Detection",
      primary: isFullPage ? "Skipped (fullpage_v2)" : `${pageDiag.totalDetected} det · ${pageDiag.discardedNoiseCount} noise`,
      secondary: isFullPage ? "Full-page uncropped" : `${pageDiag.timings.onnxMs} ms · ${pageDiag.duplicateCount} dup`,
      status: isFullPage ? "idle" : pageDiag.totalDetected > 0 ? "pass" : "idle",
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
