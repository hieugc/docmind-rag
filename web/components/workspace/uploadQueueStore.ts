import { createNotebookUploadController } from "./notebookUpload.ts";
import type { UploadQueueItem } from "./types";
import type { UploadQueueController } from "./uploadQueue.ts";

export type UploadControllerFactory = (callbacks: {
  onChange: (items: UploadQueueItem[]) => void;
  onFileSettled?: (item: UploadQueueItem) => void | Promise<void>;
  autoClearDelayMs?: number;
}) => UploadQueueController;

export type UploadSettledListener = (notebookId: string, item: UploadQueueItem) => void | Promise<void>;

export interface ActiveNotebookUploadSummary {
  notebookId: string;
  notebookTitle?: string;
  activeCount: number;
  queuedCount: number;
  totalPending: number;
  currentFileName?: string;
  currentDetail?: string;
}

export interface GlobalUploadStore {
  enqueue: (notebookId: string, files: File[], notebookTitle?: string) => Promise<void>;
  dismissOrCancel: (notebookId: string, itemId: string) => void;
  clearSettled: (notebookId: string) => void;
  getItems: (notebookId: string) => UploadQueueItem[];
  getActiveUploadSummaries: () => ActiveNotebookUploadSummary[];
  getAllActiveCount: () => number;
  hasActiveUploads: () => boolean;
  stopAll: () => void;
  subscribeState: (listener: () => void) => () => void;
  subscribeSettled: (listener: UploadSettledListener) => () => void;
}

interface NotebookQueueEntry {
  controller: UploadQueueController;
  items: UploadQueueItem[];
  notebookTitle?: string;
}

export const EMPTY_UPLOAD_QUEUE: UploadQueueItem[] = [];
export const EMPTY_ACTIVE_UPLOAD_SUMMARIES: ActiveNotebookUploadSummary[] = [];

export function isActiveUploadStatus(status: UploadQueueItem["status"]): boolean {
  return status === "queued" || status === "uploading" || status === "processing";
}

export function createGlobalUploadStore(
  controllerFactory: UploadControllerFactory = createNotebookUploadController,
  autoClearDelayMs = 1500,
): GlobalUploadStore {
  const entries = new Map<string, NotebookQueueEntry>();
  const stateListeners = new Set<() => void>();
  const settledListeners = new Set<UploadSettledListener>();
  let activeSummaries = EMPTY_ACTIVE_UPLOAD_SUMMARIES;

  const rebuildActiveSummaries = () => {
    const next: ActiveNotebookUploadSummary[] = [];
    for (const [notebookId, entry] of entries.entries()) {
      let activeCount = 0;
      let queuedCount = 0;
      let currentRunning: UploadQueueItem | undefined;
      let firstQueued: UploadQueueItem | undefined;

      for (const item of entry.items) {
        if (item.status === "uploading" || item.status === "processing") {
          activeCount++;
          currentRunning ??= item;
        } else if (item.status === "queued") {
          queuedCount++;
          firstQueued ??= item;
        }
      }

      const totalPending = activeCount + queuedCount;
      if (totalPending === 0) continue;

      const focus = currentRunning ?? firstQueued;
      next.push({
        notebookId,
        notebookTitle: entry.notebookTitle,
        activeCount,
        queuedCount,
        totalPending,
        currentFileName: focus?.fileName,
        currentDetail: focus?.detail,
      });
    }

    activeSummaries = next.length ? next : EMPTY_ACTIVE_UPLOAD_SUMMARIES;
  };

  const notifyState = () => {
    rebuildActiveSummaries();
    for (const listener of [...stateListeners]) {
      listener();
    }
  };

  const getOrCreateEntry = (notebookId: string): NotebookQueueEntry => {
    const existing = entries.get(notebookId);
    if (existing) return existing;

    const entry: NotebookQueueEntry = {
      items: EMPTY_UPLOAD_QUEUE,
      controller: null as unknown as UploadQueueController,
    };

    entry.controller = controllerFactory({
      autoClearDelayMs,
      onChange: (items) => {
        if (entries.get(notebookId) !== entry) return;
        entry.items = items.length ? items : EMPTY_UPLOAD_QUEUE;
        notifyState();
      },
      onFileSettled: async (item) => {
        if (entries.get(notebookId) !== entry) return;
        for (const listener of [...settledListeners]) {
          await listener(notebookId, item);
        }
        if (item.status === "failed" && item.statusCode === 401) {
          stopAll();
        }
      },
    });

    entries.set(notebookId, entry);
    return entry;
  };

  const stopAll = () => {
    if (entries.size === 0) return;
    const active = [...entries.values()];
    entries.clear();
    for (const entry of active) {
      entry.controller.dispose();
    }
    notifyState();
  };

  const getAllActiveCount = (): number => {
    let count = 0;
    for (const entry of entries.values()) {
      for (const item of entry.items) {
        if (isActiveUploadStatus(item.status)) count++;
      }
    }
    return count;
  };

  return {
    enqueue: (notebookId, files, notebookTitle) => {
      if (!notebookId || !files.length) return Promise.resolve();
      const entry = getOrCreateEntry(notebookId);
      const trimmedTitle = notebookTitle?.trim();
      if (trimmedTitle && entry.notebookTitle !== trimmedTitle) {
        entry.notebookTitle = trimmedTitle;
      }
      return entry.controller.enqueue(files, notebookId);
    },
    dismissOrCancel: (notebookId, itemId) => {
      entries.get(notebookId)?.controller.dismissOrCancel(itemId);
    },
    clearSettled: (notebookId) => {
      entries.get(notebookId)?.controller.clearSettled();
    },
    getItems: (notebookId) => {
      if (!notebookId) return EMPTY_UPLOAD_QUEUE;
      return entries.get(notebookId)?.items ?? EMPTY_UPLOAD_QUEUE;
    },
    getActiveUploadSummaries: () => activeSummaries,
    getAllActiveCount,
    hasActiveUploads: () => getAllActiveCount() > 0,
    stopAll,
    subscribeState: (listener) => {
      stateListeners.add(listener);
      return () => {
        stateListeners.delete(listener);
      };
    },
    subscribeSettled: (listener) => {
      settledListeners.add(listener);
      return () => {
        settledListeners.delete(listener);
      };
    },
  };
}

export const globalUploadStore = createGlobalUploadStore();
