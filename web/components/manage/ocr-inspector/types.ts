import type { IngestionStageName, PdfStageSummary } from "../../workspace/types";

export type { IngestionStageName, PdfStageSummary };

export interface PdfLayoutStats {
  totalRegionsDetected: number;
  discardedNoiseRegions: number;
  ocrRegionsProcessed: number;
  ocrCacheHits: number;
  duplicateSegments: number;
}

export interface AdminInspectorNotebookOption {
  id: string;
  tenantId: string;
  title: string;
}

export interface AdminInspectedDocumentSummary {
  documentId: string;
  tenantId: string;
  notebookId: string;
  notebookTitle: string;
  fileName: string;
  contentType: string;
  fileSizeBytes: number;
  documentStatus: string;
  version: number;
  isActive: boolean;
  chunkCount: number;
  createdAtUtc: string;
  jobId?: string | null;
  jobStatus?: string | null;
  attempts: number;
  processedPages: number;
  totalPages: number;
  errorMessage?: string | null;
  routes?: Record<string, number> | null;
  layoutStats?: PdfLayoutStats | null;
  jobCompletedAtUtc?: string | null;
  startStage?: string | null;
  currentStage?: string | null;
  stages?: PdfStageSummary | null;
  isWorkspaceDeleted?: boolean;
  deletedFromWorkspaceAtUtc?: string | null;
  ownerUserId?: string;
  ocrQualityStatus?: string;
  needsReviewPageCount?: number;
  ocrPipelineMode?: string | null;
  rowVersion?: number;
}

export interface AdminInspectorListResponse {
  tenantIds: string[];
  notebooks: AdminInspectorNotebookOption[];
  documents: AdminInspectedDocumentSummary[];
}

export interface OcrRawDetection {
  rawIndex: number;
  regionType: string;
  left: number;
  top: number;
  right: number;
  bottom: number;
  confidence: number;
  isNoise: boolean;
  isDuplicate: boolean;
  keptOrderIndex?: number | null;
}

export interface OcrInspectedRegion {
  orderIndex: number;
  rawIndex: number;
  regionType: string;
  left: number;
  top: number;
  right: number;
  bottom: number;
  bbox?: number[] | null;
  confidence: number;
  batchIndex: number;
  promptTask?: string | null;
  promptVersion?: number | null;
  promptHash?: string | null;
  cacheHit: boolean;
  attempts: number;
  outcome: string;
  errorMessage?: string | null;
  markdownText?: string | null;
  needsReview: boolean;
  assetName?: string | null;
}

export interface OcrBatchDiagnostic {
  batchIndex: number;
  attempts: number;
  outcome: string;
  cacheHits: number;
  cacheMisses: number;
  regionOrderIndices: number[];
  errorMessage?: string | null;
}

export interface OcrPipelineTimings {
  popplerMs: number;
  onnxMs: number;
  xyCutMs: number;
  cropMs: number;
  visionOcrMs: number;
}

export interface OcrPageDiagnostics {
  pageNumber: number;
  imageWidth: number;
  imageHeight: number;
  extractionMethod: string;
  layoutModelPath: string;
  regionCropPaddingPx: number;
  maxRegionsPerBatch: number;
  totalDetected: number;
  discardedNoiseCount: number;
  duplicateCount: number;
  keptRegionCount: number;
  cacheHits: number;
  cacheMisses: number;
  pageOutcome: string;
  errorMessage?: string | null;
  timings: OcrPipelineTimings;
  rawDetections: OcrRawDetection[];
  regions: OcrInspectedRegion[];
  batches: OcrBatchDiagnostic[];
  capturedAtUtc: string;
  renderScalePx?: number | null;
  extractedCodes?: ExtractedVisualCode[] | null;
}

export interface ExtractedVisualCode {
  format: string;
  value: string;
}

export interface OcrPipelineModeBreakdown {
  pipelineMode: string;
  documents: number;
  needsReviewDocuments: number;
}

export interface OcrCategoryBreakdown {
  errorCategory: string;
  count: number;
  averageCer: number;
}

export interface OcrModelBreakdown {
  ocrProvider: string;
  ocrModel: string;
  count: number;
  averageCer: number;
}

export interface OcrLearningAnalytics {
  totalOcrDocuments: number;
  verifiedDocuments: number;
  needsReviewDocuments: number;
  rejectedDocuments: number;
  needsReviewRate: number;
  totalCorrections: number;
  averageCer?: number | null;
  byPipelineMode: OcrPipelineModeBreakdown[];
  correctionsByCategory: OcrCategoryBreakdown[];
  correctionsByModel: OcrModelBreakdown[];
}

export interface OcrGoldenSample {
  correctionId: string;
  documentId?: string | null;
  fileName?: string | null;
  contentHash: string;
  pageNumber: number;
  ocrPipelineMode: string;
  ocrProvider: string;
  ocrModel: string;
  promptHash?: string | null;
  errorCategory: string;
  beforeText: string;
  expectedText: string;
  characterErrorRate: number;
  createdAtUtc: string;
}

export interface OcrGoldenDatasetExport {
  schemaVersion: string;
  exportedAtUtc: string;
  sampleCount: number;
  averageCer?: number | null;
  samples: OcrGoldenSample[];
}

export interface EffectiveOcrSettings {
  renderScalePx: number;
  popplerTimeoutSeconds: number;
  layoutConfidenceThreshold: number;
  regionCropPaddingPx: number;
  maxRegionsPerBatch: number;
  maxRegionsPerPage: number;
  needsReviewThreshold: number;
  visionOcrTimeoutSeconds: number;
  maxOcrParallelism: number;
  maxOcrPagesPerFile: number;
  maxOcrPagesPerDay: number;
  inspectorListLimit: number;
  maxDiagnosticsBytes: number;
  defaultMaxDocumentsPerAccount: number;
  ocrProvider: string;
  ocrModel: string;
  chatProvider: string;
  chatModel: string;
  chatContextWindowTokens: number;
  chatMaxOutputTokens?: number | null;
  fullContextMaxTokens: number;
  effectiveFullContextMaxTokens: number;
  embeddingProvider: string;
  embeddingModel: string;
}

export interface SystemSettingsOverrides {
  renderScalePx?: number | null;
  popplerTimeoutSeconds?: number | null;
  layoutConfidenceThreshold?: number | null;
  regionCropPaddingPx?: number | null;
  maxRegionsPerBatch?: number | null;
  maxRegionsPerPage?: number | null;
  needsReviewThreshold?: number | null;
  visionOcrTimeoutSeconds?: number | null;
  maxOcrParallelism?: number | null;
  maxOcrPagesPerFile?: number | null;
  maxOcrPagesPerDay?: number | null;
  inspectorListLimit?: number | null;
  maxDiagnosticsBytes?: number | null;
  defaultMaxDocumentsPerAccount?: number | null;
  ocrProvider?: string | null;
  ocrModel?: string | null;
  chatProvider?: string | null;
  chatModel?: string | null;
  chatContextWindowTokens?: number | null;
  chatMaxOutputTokens?: number | null;
  fullContextMaxTokens?: number | null;
  embeddingProvider?: string | null;
  embeddingModel?: string | null;
  confirmReindex?: boolean;
}

export interface ProviderCapabilityStatus {
  provider: string;
  configured: boolean;
  reachable: boolean;
  baseUrlHint?: string | null;
  models: string[];
  embeddingModels?: string[] | null;
  embeddingConfigured?: boolean | null;
}

export interface SystemSettingsCapabilities {
  providers: ProviderCapabilityStatus[];
  requiredEmbeddingDimensions: number;
}

export interface AiServiceProbeResult {
  ok: boolean;
  mode: string;
  provider: string;
  model: string;
  status: string;
  httpStatus?: number | null;
  latencyMs: number;
  detail: string;
  dimensions?: number | null;
}

export interface AdminAiDiagnosticsResult {
  pdfEngine: {
    ready: boolean;
    reason?: string | null;
  };
  ocr?: AiServiceProbeResult;
  chat: AiServiceProbeResult;
  embedding: AiServiceProbeResult;
}

export interface SystemSettingsBaseline {
  aiProvider: string;
  chatModel: string;
  embeddingProvider: string;
  embeddingModel: string;
  embeddingDimensions: number;
  contextualPrefix: boolean;
  chunkMaxChars: number;
  chunkOverlapChars: number;
  fullContextMaxTokens: number;
  layoutModelPath: string;
  authMode: string;
  maxUploadBytes: number;
  popplerConcurrency: number;
  ocrProvider?: string;
  ocrModel?: string;
  chatProvider?: string;
  chatContextWindowTokens?: number;
  chatMaxOutputTokens?: number | null;
}

export interface SystemSettingsSnapshot {
  settings: EffectiveOcrSettings;
  defaults: EffectiveOcrSettings;
  overrides: SystemSettingsOverrides;
  baseline: SystemSettingsBaseline;
  updatedAtUtc?: string | null;
  capabilities?: SystemSettingsCapabilities | null;
  activeEmbeddingSignature?: string | null;
  pendingReindexCount?: number;
}

export interface ReembedBatchResult {
  activeEmbeddingSignature: string;
  processedDocuments: number;
  updatedDocuments: number;
  skippedDocuments: number;
  failedDocuments: number;
  remainingPendingCount: number;
  errors: string[];
}

export interface AdminSourceMeta {
  page?: number | null;
  bbox?: number[] | null;
  figureUrl?: string | null;
  figureIndex?: number | null;
  extractionMethod?: string | null;
  regionType?: string | null;
}

export interface AdminInspectorChunk {
  id: string;
  documentId: string;
  chunkIndex: number;
  content: string;
  sectionTitle?: string | null;
  pageNumber?: number | null;
  tokenEstimate: number;
  isOcr: boolean;
  ocrConfidence?: number | null;
  needsReview: boolean;
  rowVersion?: number;
  sourceMeta?: AdminSourceMeta | null;
}

export const OCR_ERROR_CATEGORIES = [
  { value: "", label: "Category (optional)" },
  { value: "digit_strikethrough", label: "Digit / Strikethrough" },
  { value: "missing_margin", label: "Missing Margin / Footnote" },
  { value: "table_misaligned", label: "Table Misaligned" },
  { value: "formula_error", label: "Formula / LaTeX" },
  { value: "language_diacritic", label: "Diacritic / Language" },
  { value: "truncation", label: "Output Truncation" },
  { value: "other", label: "Other" },
] as const;

export interface AdminInspectorPageResponse {
  document: AdminInspectedDocumentSummary & {
    reviewPages?: number[] | null;
  };
  pageNumber: number;
  availablePages: number[];
  hasPreview: boolean;
  isSynthesized: boolean;
  pageDiagnostics: OcrPageDiagnostics;
  chunks: AdminInspectorChunk[];
}

export interface OverlayBox {
  key: string;
  labelIndex: number;
  orderIndex: number | null;
  rawIndex: number;
  regionType: string;
  confidence: number;
  leftPct: number;
  topPct: number;
  widthPct: number;
  heightPct: number;
  isNoise: boolean;
  isDuplicate: boolean;
  batchIndex: number | null;
  outcome: string;
  cacheHit: boolean;
}

export interface PipelineStageCard {
  id: string;
  title: string;
  primary: string;
  secondary: string;
  status: "pass" | "warning" | "error" | "idle";
}
