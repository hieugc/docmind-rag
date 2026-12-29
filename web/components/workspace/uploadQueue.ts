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

export interface UploadQueueSummary {
  active: number;
  queued: number;
  ready: number;
  failed: number;
}

export interface UploadQueueController {
  enqueue: (files: File[], notebookId: string) => Promise<void>;
  dismissOrCancel: (id: string) => void;
  clearSettled: () => void;
  dispose: () => void;
  getItems: () => UploadQueueItem[];
}

export interface UploadQueueControllerOptions {
  autoClearDelayMs?: number;
  onChange: (items: UploadQueueItem[]) => void;
  onFileSettled?: (item: UploadQueueItem) => void | Promise<void>;
  enqueueFile: (file: File, notebookId: string, signal?: AbortSignal) => Promise<EnqueueDocumentResponse>;
  pollJob: (jobId: string, onProgress: (detail: string) => void, signal?: AbortSignal) => Promise<string>;
  extractFailure?: (error: unknown) => WorkspaceFailure;
}

export function summarizeUploadQueue(items: UploadQueueItem[]): UploadQueueSummary {
  let active = 0;
  let queued = 0;
  let ready = 0;
  let failed = 0;
  for (const item of items) {
    if (item.status === "uploading" || item.status === "processing") active++;
    else if (item.status === "queued") queued++;
    else if (item.status === "ready") ready++;
    else if (item.status === "failed") failed++;
  }
  return { active, queued, ready, failed };
}

export function formatUploadQueueHeader(items: UploadQueueItem[]): string {
  const s = summarizeUploadQueue(items);
  const parts: string[] = [];
  if (s.active > 0) parts.push(`${s.active} active`);
  if (s.queued > 0) parts.push(`${s.queued} queued`);
  if (s.ready > 0) parts.push(`${s.ready} ready`);
  if (s.failed > 0) parts.push(`${s.failed} failed`);
  return parts.length ? `Upload Queue · ${parts.join(" · ")}` : "Upload Queue";
}

export function createUploadQueueController(options: UploadQueueControllerOptions): UploadQueueController {
  const extractFailure = options.extractFailure ?? defaultExtractFailure;
  const autoClearDelayMs = options.autoClearDelayMs ?? 1500;
  let items: UploadQueueItem[] = [];
  const pendingFiles = new Map<string, { file: File; notebookId: string }>();
  const timers = new Map<string, ReturnType<typeof setTimeout>>();
  const pollAborts = new Map<string, AbortController>();
  const pollTasks = new Map<string, Promise<void>>();
  let activeUploadId: string | null = null;
  let activeAbort: AbortController | null = null;
  let drainingPromise: Promise<void> | null = null;
  let disposed = false;

  const emit = () => {
    if (!disposed) options.onChange([...items]);
  };

  const clearTimer = (id: string) => {
    const timer = timers.get(id);
    if (timer) {
      clearTimeout(timer);
      timers.delete(id);
    }
  };

  const removeItem = (id: string) => {
    clearTimer(id);
    pendingFiles.delete(id);
    const next = items.filter((item) => item.id !== id);
    if (next.length !== items.length) {
      items = next;
      emit();
    }
  };

  const updateItem = (id: string, patch: Partial<UploadQueueItem>): UploadQueueItem | undefined => {
    let updated: UploadQueueItem | undefined;
    items = items.map((item) => {
      if (item.id !== id) return item;
      updated = { ...item, ...patch };
      return updated;
    });
    emit();
    return updated;
  };

  const scheduleAutoClear = (id: string) => {
    if (disposed || !Number.isFinite(autoClearDelayMs)) return;
    if (autoClearDelayMs <= 0) {
      removeItem(id);
      return;
    }
    clearTimer(id);
    const timer = setTimeout(() => {
      timers.delete(id);
      if (!disposed) removeItem(id);
    }, autoClearDelayMs);
    timers.set(id, timer);
  };

  const drainLoop = async () => {
    try {
      while (!disposed) {
        const next = items.find((item) => item.status === "queued");
        if (!next) break;
        const payload = pendingFiles.get(next.id);
        if (!payload) {
          removeItem(next.id);
          continue;
        }

        const abort = new AbortController();
        activeUploadId = next.id;
        activeAbort = abort;
        updateItem(next.id, { status: "uploading", detail: "Uploading…" });

        try {
          const response = await options.enqueueFile(payload.file, payload.notebookId, abort.signal);
          if (disposed || abort.signal.aborted) continue;

          if (!response.jobId) {
            pendingFiles.delete(next.id);
            const settled = updateItem(next.id, {
              documentId: response.id,
              status: "ready",
              detail: response.deduplicated ? "Ready (already indexed)" : "Ready",
            });
            if (settled && options.onFileSettled) {
              await Promise.resolve(options.onFileSettled(settled)).catch(() => {});
            }
            scheduleAutoClear(next.id);
            continue;
          }

          updateItem(next.id, {
            documentId: response.id,
            jobId: response.jobId,
            status: "processing",
            detail: "Processing…",
          });

          const itemId = next.id;
          const jobId = response.jobId;
          const pollAbort = new AbortController();
          pollAborts.set(itemId, pollAbort);
          const pollTask = options.pollJob(
            jobId,
            (progress) => {
              if (!disposed && !pollAbort.signal.aborted) {
                updateItem(itemId, { status: "processing", detail: progress || "Processing…" });
              }
            },
            pollAbort.signal,
          )
            .then(async (summary) => {
              if (disposed || pollAbort.signal.aborted) return;
              pendingFiles.delete(itemId);
              const readyItem = updateItem(itemId, {
                status: "ready",
                detail: summary || "Ready",
              });
              if (readyItem && options.onFileSettled) {
                await Promise.resolve(options.onFileSettled(readyItem)).catch(() => {});
              }
              scheduleAutoClear(itemId);
            })
            .catch(async (error) => {
              if (disposed || pollAbort.signal.aborted || (error instanceof DOMException && error.name === "AbortError")) {
                return;
              }
              pendingFiles.delete(itemId);
              const failure = extractFailure(error);
              const failedItem = updateItem(itemId, {
                status: "failed",
                detail: failure.message,
                error: failure.message,
                statusCode: failure.status,
              });
              if (failedItem && options.onFileSettled) {
                await Promise.resolve(options.onFileSettled(failedItem)).catch(() => {});
              }
            })
            .finally(() => {
              pollAborts.delete(itemId);
              pollTasks.delete(itemId);
            });
          pollTasks.set(itemId, pollTask);
        } catch (error) {
          if (disposed || abort.signal.aborted || (error instanceof DOMException && error.name === "AbortError")) {
            continue;
          }
          pendingFiles.delete(next.id);
          const failure = extractFailure(error);
          const failedItem = updateItem(next.id, {
            status: "failed",
            detail: failure.message,
            error: failure.message,
            statusCode: failure.status,
          });
          if (failedItem && options.onFileSettled) {
            await Promise.resolve(options.onFileSettled(failedItem)).catch(() => {});
          }
        } finally {
          if (activeAbort === abort) {
            activeAbort = null;
            activeUploadId = null;
          }
        }
      }
    } finally {
      drainingPromise = null;
      if (!disposed && items.some((item) => item.status === "queued")) {
        drainingPromise = drainLoop();
      }
    }
  };

  return {
    enqueue: async (files: File[], notebookId: string) => {
      if (disposed || !files.length) return;
      const added: UploadQueueItem[] = files.map((file, index) => {
        const id = makeQueueId(file, index);
        pendingFiles.set(id, { file, notebookId });
        return {
          id,
          fileName: file.name,
          status: "queued",
          detail: "Queued",
        };
      });
      items = [...items, ...added];
      emit();
      if (!drainingPromise) {
        drainingPromise = drainLoop();
      }
      await drainingPromise;
      if (pollTasks.size > 0) {
        await Promise.allSettled([...pollTasks.values()]);
      }
    },
    dismissOrCancel: (id: string) => {
      const target = items.find((item) => item.id === id);
      if (!target) return;
      if (target.status === "uploading") {
        if (activeUploadId === id) {
          activeAbort?.abort();
          activeAbort = null;
          activeUploadId = null;
        }
        removeItem(id);
        return;
      }
      if (target.status === "processing") {
        pollAborts.get(id)?.abort();
        pollAborts.delete(id);
        pollTasks.delete(id);
        removeItem(id);
        return;
      }
      if (target.status === "queued" || target.status === "ready" || target.status === "failed") {
        removeItem(id);
      }
    },
    clearSettled: () => {
      const settledIds = items.filter((item) => item.status === "ready" || item.status === "failed").map((i) => i.id);
      if (!settledIds.length) return;
      for (const id of settledIds) {
        clearTimer(id);
        pendingFiles.delete(id);
      }
      const removeSet = new Set(settledIds);
      items = items.filter((item) => !removeSet.has(item.id));
      emit();
    },
    dispose: () => {
      disposed = true;
      activeAbort?.abort();
      activeAbort = null;
      activeUploadId = null;
      for (const abort of pollAborts.values()) abort.abort();
      pollAborts.clear();
      pollTasks.clear();
      for (const timer of timers.values()) clearTimeout(timer);
      timers.clear();
      pendingFiles.clear();
      items = [];
    },
    getItems: () => [...items],
  };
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
