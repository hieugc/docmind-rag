export interface Notebook {
  id: string;
  title: string;
  description?: string | null;
  agentPrompt?: string | null;
  agentPromptHash?: string | null;
}

export type IngestionStageName = "auto" | "render" | "layout" | "ocr" | "embed";

export interface PdfStageMetric {
  status: string;
  completed: number;
  total: number;
  cached: number;
  durationMs: number;
  error?: string | null;
}

export interface PdfStageSummary {
  render: PdfStageMetric;
  layout: PdfStageMetric;
  ocr: PdfStageMetric;
  embed: PdfStageMetric;
}

export interface SourceDocument {
  id: string;
  notebookId: string;
  ownerUserId?: string;
  visibility?: string;
  fileName: string;
  fileSizeBytes: number;
  contentType: string;
  status: string;
  lifecycleStatus?: string;
  ocrQualityStatus?: string;
  ocrPipelineMode?: string | null;
  needsReviewPageCount?: number;
  rowVersion?: number;
  isSelected: boolean;
  isActive: boolean;
  version: number;
  chunkCount: number;
  originalPageCount?: number | null;
  indexedPageCount?: number | null;
  errorMessage?: string | null;
  jobId?: string | null;
  jobStatus?: string | null;
  processedPages?: number | null;
  totalPages?: number | null;
  startStage?: string | null;
  currentStage?: string | null;
  stages?: PdfStageSummary | null;
}

export interface SourceMeta {
  page?: number | null;
  bbox?: number[] | null;
  figureIndex?: number | null;
  figureUrl?: string | null;
  sheet?: string | null;
  rowStart?: number | null;
  rowEnd?: number | null;
  xpath?: string | null;
}

export interface TreeNode {
  id: string;
  parentId: string | null;
  path: string;
  nodeType: string;
  title: string;
  sourceMeta?: SourceMeta | null;
}

export interface SourceTree {
  nodes: TreeNode[];
  documentId: string;
}

export interface Citation {
  index: number;
  chunkId: string;
  documentId: string;
  fileName: string;
  pageNumber?: number | null;
  sectionTitle?: string | null;
  snippet: string;
  score: number;
  isOcr?: boolean;
  ocrConfidence?: number | null;
  needsReview?: boolean;
  sourceMeta?: SourceMeta | null;
}

export type RetrievalMode = "Fast" | "Auto";

export type EvidenceFactStatus =
  | "Verified"
  | "Missing"
  | "Conflicting"
  | "Uncertain"
  | "OutsideIndexedPages";

export interface EvidenceLocation {
  documentId: string;
  documentVersion?: number | null;
  fileName: string;
  chunkId: string;
  page?: number | null;
  regionType?: string | null;
  row?: number | null;
  sheet?: string | null;
}

export interface EvidenceFactFinding {
  factType: string;
  subject: string;
  status: EvidenceFactStatus;
  summary?: string | null;
  locations: EvidenceLocation[];
}

export interface ClaimGroundingSummary {
  totalClaims: number;
  groundedClaims: number;
  groundedRatio?: number | null;
  gradable: boolean;
  citedClaims?: number;
  contradictedClaims?: number;
}

export interface EvidenceAssessment {
  findings: EvidenceFactFinding[];
  verifiedRequiredCount: number;
  applicableRequiredCount: number;
  evidenceCoverage?: number | null;
  hasConflicts: boolean;
  hasUnindexedGap: boolean;
  missingFacts: string[];
  conflictingFacts: string[];
}

export interface EntityLookupHit {
  linkId: string;
  documentId: string;
  documentVersion: number;
  fileName: string;
  chunkId: string;
  nodeId?: string | null;
  entityType: "Sku" | "Vendor" | "Contract" | string;
  normalizedKey: string;
  displayValue: string;
  vendorHint?: string | null;
  pageNumber?: number | null;
  sectionPath?: string | null;
}

export interface ExternalSyncSourceItem {
  id: string;
  externalUrl: string;
  documentId?: string | null;
  contentVersion: number;
  status: string;
  lastSyncedAtUtc?: string | null;
  lastError?: string | null;
}

export interface ExternalSyncSourceRecord {
  id: string;
  notebookId: string;
  kind: string;
  rootUrl: string;
  allowedHost: string;
  status: string;
  checkpointUrl?: string | null;
  lastSyncedAtUtc?: string | null;
  syncIntervalMinutes: number;
  retentionDays: number;
  lastError?: string | null;
  items: ExternalSyncSourceItem[];
}

export interface RetrievalMetrics {
  retrievalMs: number;
  candidateCount: number;
  provider: string;
  rerankMs?: number;
  reranked?: boolean;
  rerankFallback?: boolean;
  rewrittenQuery?: string | null;
  fullContextUsed?: boolean;
  abstained?: boolean;
  topRerankScore?: number | null;
  filteredByCutoffCount?: number;
  cachedInputTokens?: number | null;
  truncatedSources?: TruncatedSourceNotice[] | null;
  ttftMs?: number | null;
  generationMs?: number | null;
  tableCalculationUsed?: boolean;
  contextStrategy?: string | null;
  evidenceAssessment?: EvidenceAssessment | null;
  claimGrounding?: ClaimGroundingSummary | null;
  retrievalMode?: RetrievalMode | string | null;
  retrievalRounds?: number | null;
  toolCallsExecuted?: number | null;
  supplementaryStopReason?: string | null;
  plannerMs?: number | null;
  rewriteMs?: number | null;
  tableQueryMs?: number | null;
  rerankQueueMs?: number | null;
  inputTokens?: number | null;
  outputTokens?: number | null;
  agentPromptHash?: string | null;
}

export interface DocumentDiagnostic {
  documentId: string;
  fileName: string;
  lifecycleStatus: string;
  ocrQualityStatus: string;
  needsReviewPageCount: number;
  message?: string | null;
}

export interface TruncatedSourceNotice {
  documentId: string;
  fileName: string;
  originalPageCount: number;
  indexedPageCount: number;
}

export interface LayoutStats {
  totalRegionsDetected: number;
  discardedNoiseRegions: number;
  ocrRegionsProcessed: number;
  ocrCacheHits: number;
  duplicateSegments: number;
}

export interface EngineStatus {
  ready: boolean;
  code?: string;
  error?: string;
  reason?: string;
}

export interface Message {
  id: string;
  role: "user" | "assistant";
  content: string;
  citations?: Citation[];
  metrics?: RetrievalMetrics;
  feedback?: { id?: string; vote: "up" | "down"; comment?: string | null };
}

export interface ChatSession {
  id: string;
  title: string;
}

export interface Quota {
  tenantId?: string;
  role: string;
  label: string;
  requestsUsedToday: number;
  maxRequestsPerDay: number;
  maxNotebooks?: number;
  maxDocuments?: number;
  documentsUsed?: number;
  maxFileSizeBytes?: number;
  maxOcrPagesPerFile?: number;
  maxOcrPagesPerDay?: number;
  systemMaxOcrPagesPerFile?: number | null;
  accountMaxOcrPagesPerFile?: number | null;
  systemMaxOcrPagesPerDay?: number | null;
  accountMaxOcrPagesPerDay?: number | null;
  maxTotalOcrPages?: number;
  totalOcrPagesUsed?: number;
  expiresAtUtc: string;
  isBypass: boolean;
}

export type UploadQueueState = "queued" | "uploading" | "processing" | "ready" | "failed";

export interface UploadQueueItem {
  id: string;
  fileName: string;
  status: UploadQueueState;
  detail: string;
  documentId?: string;
  jobId?: string;
  error?: string;
  statusCode?: number;
}

export interface WorkspaceNote {
  id: string;
  title: string;
  content: string;
  isPinnedAsSource: boolean;
}

export interface StudioArtifact {
  id: string;
  type: string;
  title: string;
  content: string;
  createdAtUtc: string;
}

export interface AudioOverview {
  title: string;
  mode: string;
  audioUrl?: string | null;
  fallbackReason?: string | null;
  script: { speaker: string; text: string; audioUrl?: string | null }[];
}

export type SourceScope = { documentIds: string[]; selectedNodeIds?: string[] };
export type WorkspaceFailure = { status?: number; message: string; resetAtUtc?: string; code?: string; contactEmail?: string };
