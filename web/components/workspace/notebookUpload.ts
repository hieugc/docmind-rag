import { apiJson, failureFrom, waitForJob } from "./api.ts";
import type { UploadQueueItem } from "./types";
import {
  createUploadQueueController,
  type EnqueueDocumentResponse,
  type UploadQueueController,
} from "./uploadQueue.ts";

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
