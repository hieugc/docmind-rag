"use client";

import { useCallback, useEffect, useRef, useSyncExternalStore } from "react";
import type { UploadQueueItem } from "./types";
import {
  EMPTY_ACTIVE_UPLOAD_SUMMARIES,
  EMPTY_UPLOAD_QUEUE,
  globalUploadStore,
  type ActiveNotebookUploadSummary,
} from "./uploadQueueStore";

export function useGlobalUploadQueue(
  notebookId: string,
  onFileSettled?: (settledNotebookId: string, item: UploadQueueItem) => void | Promise<void>,
  notebookTitle?: string,
) {
  const settledRef = useRef(onFileSettled);
  useEffect(() => {
    settledRef.current = onFileSettled;
  }, [onFileSettled]);

  useEffect(() => {
    return globalUploadStore.subscribeSettled((settledNotebookId, item) => {
      return settledRef.current?.(settledNotebookId, item);
    });
  }, []);

  const getSnapshot = useCallback(
    () => (notebookId ? globalUploadStore.getItems(notebookId) : EMPTY_UPLOAD_QUEUE),
    [notebookId],
  );

  const uploadQueue = useSyncExternalStore(
    globalUploadStore.subscribeState,
    getSnapshot,
    () => EMPTY_UPLOAD_QUEUE,
  );

  const active = uploadQueue.find((item) => item.status === "processing" || item.status === "uploading");
  const uploadProgress = active ? `${active.fileName}: ${active.detail}` : "";

  const enqueue = useCallback(
    (files: File[], targetNotebookId = notebookId, targetTitle = notebookTitle) =>
      globalUploadStore.enqueue(targetNotebookId, files, targetTitle),
    [notebookId, notebookTitle],
  );

  const dismissQueueItem = useCallback(
    (itemId: string) => {
      if (notebookId) globalUploadStore.dismissOrCancel(notebookId, itemId);
    },
    [notebookId],
  );

  const clearSettledQueue = useCallback(() => {
    if (notebookId) globalUploadStore.clearSettled(notebookId);
  }, [notebookId]);

  return {
    uploadQueue,
    uploadProgress,
    enqueue,
    dismissQueueItem,
    clearSettledQueue,
  };
}

export function useActiveUploadCount(): number {
  return useSyncExternalStore(
    globalUploadStore.subscribeState,
    globalUploadStore.getAllActiveCount,
    () => 0,
  );
}

export function useActiveUploadSummaries(): ActiveNotebookUploadSummary[] {
  return useSyncExternalStore(
    globalUploadStore.subscribeState,
    globalUploadStore.getActiveUploadSummaries,
    () => EMPTY_ACTIVE_UPLOAD_SUMMARIES,
  );
}
