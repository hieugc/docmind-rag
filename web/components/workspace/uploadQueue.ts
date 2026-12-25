import type { UploadQueueItem, WorkspaceFailure } from "./types";

export interface EnqueueDocumentResponse {
  id?: string;
  jobId?: string;
  status?: string;
  deduplicated?: boolean;
}

export interface EnqueueFilesOptions {
  signal?: AbortSignal;
  onUpdate: (item: UploadQueueItem) => void;
  onSettled?: (item: UploadQueueItem) => void | Promise<void>;
  enqueueFile: (file: File, notebookId: string, signal?: AbortSignal) => Promise<EnqueueDocumentResponse>;
  pollJob: (jobId: string, onProgress: (detail: string) => void, signal?: AbortSignal) => Promise<string>;
  extractFailure?: (error: unknown) => WorkspaceFailure;
}

function defaultExtractFailure(error: unknown): WorkspaceFailure {
  if (error instanceof Error) {
    const withStatus = error as { status?: number };
    return { status: typeof withStatus.status === "number" ? withStatus.status : undefined, message: error.message };
  }
  return { message: "Request failed." };
}

function makeQueueId(file: File, index: number): string {
  const rand = typeof crypto !== "undefined" && typeof crypto.randomUUID === "function"
    ? crypto.randomUUID()
    : `${Date.now()}-${Math.random().toString(16).slice(2)}`;
  return `${rand}-${index}-${file.name}`;
}

export async function enqueueFilesInQueue(
  files: File[],
  notebookId: string,
  options: EnqueueFilesOptions,
): Promise<UploadQueueItem[]> {
  const extractFailure = options.extractFailure ?? defaultExtractFailure;

  const items: UploadQueueItem[] = files.map((file, index) => ({
    id: makeQueueId(file, index),
    fileName: file.name,
    status: "queued",
    detail: "Waiting in queue",
  }));

  for (const item of items) options.onUpdate(item);

  const pollTasks: Promise<void>[] = [];

  for (let i = 0; i < files.length; i++) {
    if (options.signal?.aborted) break;
    const file = files[i];
    let current: UploadQueueItem = { ...items[i], status: "uploading", detail: "Uploading…" };
    items[i] = current;
    options.onUpdate(current);

    try {
      const response = await options.enqueueFile(file, notebookId, options.signal);
      if (options.signal?.aborted) break;

      if (!response.jobId) {
        current = {
          ...current,
          documentId: response.id,
          status: "ready",
          detail: response.deduplicated ? "Ready (already indexed)" : "Ready",
        };
        items[i] = current;
        options.onUpdate(current);
        if (options.onSettled) await options.onSettled(current);
        continue;
      }

      current = {
        ...current,
        documentId: response.id,
        jobId: response.jobId,
        status: "processing",
        detail: "Queued for processing…",
      };
      items[i] = current;
      options.onUpdate(current);
      if (options.onSettled) await options.onSettled(current);

      const itemIndex = i;
      const task = options.pollJob(
        response.jobId,
        (progress) => {
          if (options.signal?.aborted) return;
          const nextItem: UploadQueueItem = {
            ...items[itemIndex],
            status: "processing",
            detail: progress || "Processing…",
          };
          items[itemIndex] = nextItem;
          options.onUpdate(nextItem);
        },
        options.signal,
      )
        .then(async (summary) => {
          if (options.signal?.aborted) return;
          const readyItem: UploadQueueItem = {
            ...items[itemIndex],
            status: "ready",
            detail: summary || "Ready",
          };
          items[itemIndex] = readyItem;
          options.onUpdate(readyItem);
          if (options.onSettled) await options.onSettled(readyItem);
        })
        .catch(async (error) => {
          if (options.signal?.aborted || (error instanceof DOMException && error.name === "AbortError")) return;
          const failure = extractFailure(error);
          const failedItem: UploadQueueItem = {
            ...items[itemIndex],
            status: "failed",
            detail: failure.message,
            error: failure.message,
            statusCode: failure.status,
          };
          items[itemIndex] = failedItem;
          options.onUpdate(failedItem);
          if (options.onSettled) await options.onSettled(failedItem);
        });

      pollTasks.push(task);
    } catch (error) {
      if (options.signal?.aborted || (error instanceof DOMException && error.name === "AbortError")) break;
      const failure = extractFailure(error);
      const failedItem: UploadQueueItem = {
        ...items[i],
        status: "failed",
        detail: failure.message,
        error: failure.message,
        statusCode: failure.status,
      };
      items[i] = failedItem;
      options.onUpdate(failedItem);
      if (options.onSettled) await options.onSettled(failedItem);
    }
  }

  await Promise.allSettled(pollTasks);
  return items;
}
