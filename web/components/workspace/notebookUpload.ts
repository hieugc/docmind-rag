import { apiJson, failureFrom, waitForJob } from "./api.ts";
import type { UploadQueueItem } from "./types";
import {
  createUploadQueueController,
  type EnqueueDocumentResponse,
  type UploadQueueController,
} from "./uploadQueue.ts";

export const ACCEPTED_UPLOAD_EXTENSIONS = [
  ".pdf",
  ".doc",
  ".docx",
  ".xlsx",
  ".csv",
  ".xml",
  ".md",
  ".markdown",
  ".txt",
  ".png",
  ".jpg",
  ".jpeg",
  ".webp",
] as const;

export const ACCEPTED_UPLOAD_ACCEPT = ACCEPTED_UPLOAD_EXTENSIONS.join(",");
export const DEFAULT_MAX_UPLOAD_BYTES = 50 * 1024 * 1024;

export interface RejectedUploadFile {
  fileName: string;
  reason: string;
}

export function validateUploadFiles(
  files: File[],
  maxFileSizeBytes = DEFAULT_MAX_UPLOAD_BYTES,
): { valid: File[]; rejected: RejectedUploadFile[] } {
  const allowed = new Set<string>(ACCEPTED_UPLOAD_EXTENSIONS);
  const limit = maxFileSizeBytes > 0 ? maxFileSizeBytes : DEFAULT_MAX_UPLOAD_BYTES;
  const limitMb = Math.max(1, Math.round((limit / (1024 * 1024)) * 10) / 10);
  const valid: File[] = [];
  const rejected: RejectedUploadFile[] = [];

  for (const file of files) {
    const dotIdx = file.name.lastIndexOf(".");
    const ext = dotIdx >= 0 ? file.name.slice(dotIdx).toLowerCase() : "";
    if (!ext || !allowed.has(ext)) {
      rejected.push({
        fileName: file.name,
        reason: `Unsupported file type (${ext || "no extension"}).`,
      });
      continue;
    }
    if (file.size <= 0) {
      rejected.push({ fileName: file.name, reason: "File is empty (0 bytes)." });
      continue;
    }
    if (file.size > limit) {
      rejected.push({
        fileName: file.name,
        reason: `Exceeds the ${limitMb} MB file size limit.`,
      });
      continue;
    }
    valid.push(file);
  }

  return { valid, rejected };
}

export function createNotebookUploadController(callbacks: {
  onChange: (items: UploadQueueItem[]) => void;
  onFileSettled?: (item: UploadQueueItem) => void | Promise<void>;
  autoClearDelayMs?: number;
}): UploadQueueController {
  return createUploadQueueController({
    autoClearDelayMs: callbacks.autoClearDelayMs ?? 1500,
    onChange: callbacks.onChange,
    onFileSettled: callbacks.onFileSettled,
    extractFailure: failureFrom,
    enqueueFile: async (file, targetNotebookId, sig) => {
      const body = new FormData();
      body.append("file", file);
      return apiJson<EnqueueDocumentResponse>(`/api/documents?notebookId=${targetNotebookId}`, {
        method: "POST",
        body,
        signal: sig,
      });
    },
    pollJob: (jobId, onProgress, sig) => waitForJob(jobId, onProgress, sig),
  });
}
