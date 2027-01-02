import type { PdfStageSummary } from "../../workspace/types";

export interface ManageNotebook {
  id: string;
  title: string;
  description?: string | null;
  agentPrompt?: string | null;
  agentPromptHash?: string | null;
}

export interface ManageDocItem {
  id: string;
  notebookId: string;
  fileName: string;
  fileSizeBytes: number;
  status: string;
  isSelected: boolean;
  chunkCount: number;
  errorMessage?: string | null;
  createdAtUtc: string;
  jobId?: string | null;
  jobStatus?: string | null;
  processedPages?: number | null;
  totalPages?: number | null;
  startStage?: string | null;
  currentStage?: string | null;
  stages?: PdfStageSummary | null;
}

export interface ManageChunkItem {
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
}
