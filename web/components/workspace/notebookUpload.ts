import { apiJson, failureFrom, waitForJob } from "./api";
import type { UploadQueueItem } from "./types";
import { enqueueFilesInQueue, type EnqueueDocumentResponse } from "./uploadQueue";

export function uploadNotebookFiles(
  files: File[],
  notebookId: string,
  callbacks: {
    signal?: AbortSignal;
    onUpdate: (item: UploadQueueItem) => void;
    onSettled?: (item: UploadQueueItem) => void | Promise<void>;
  },
): Promise<UploadQueueItem[]> {
  return enqueueFilesInQueue(files, notebookId, {
    signal: callbacks.signal,
    onUpdate: callbacks.onUpdate,
    onSettled: callbacks.onSettled,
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
