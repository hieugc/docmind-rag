import { useCallback, useEffect, useMemo, useState } from "react";
import { fetchInspectorDocuments, fetchInspectorPage } from "./adminApi";
import type {
  AdminInspectedDocumentSummary,
  AdminInspectorNotebookOption,
  AdminInspectorPageResponse,
} from "./types";

interface UseInspectorPollingArgs {
  tenantFilter: string;
  notebookFilter: string;
  statusFilter: string;
  needsReviewOnly: boolean;
  initialDocumentId?: string;
  initialPage?: number;
  onPageSynced: (data: AdminInspectorPageResponse) => void;
}

export function useInspectorPolling({
  tenantFilter,
  notebookFilter,
  statusFilter,
  needsReviewOnly,
  initialDocumentId,
  initialPage,
  onPageSynced,
}: UseInspectorPollingArgs) {
  const [tenantIds, setTenantIds] = useState<string[]>([]);
  const [notebooks, setNotebooks] = useState<AdminInspectorNotebookOption[]>([]);
  const [documents, setDocuments] = useState<AdminInspectedDocumentSummary[]>([]);

  const [selectedDocId, setSelectedDocId] = useState(initialDocumentId ?? "");
  const [pageNumber, setPageNumber] = useState(initialPage && initialPage >= 1 ? initialPage : 1);
  const [pageData, setPageData] = useState<AdminInspectorPageResponse | null>(null);
  const [loadingList, setLoadingList] = useState(false);
  const [loadingPage, setLoadingPage] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [listTick, setListTick] = useState(0);
  const [pageTick, setPageTick] = useState(0);

  const refreshInspector = useCallback((includePage: boolean) => {
    setListTick((t) => t + 1);
    if (includePage) setPageTick((t) => t + 1);
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void fetchInspectorDocuments(
      {
        tenantId: tenantFilter || undefined,
        notebookId: notebookFilter || undefined,
        status: statusFilter || undefined,
        needsReview: needsReviewOnly || undefined,
      },
      controller.signal,
    )
      .then((res) => {
        if (controller.signal.aborted) return;
        setTenantIds(res.tenantIds);
        setNotebooks(res.notebooks);
        setDocuments(res.documents);
        setLoadingList(false);
        setError(null);
        setSelectedDocId((prev) => {
          if (prev && res.documents.some((d) => d.documentId === prev)) return prev;
          return res.documents[0]?.documentId ?? "";
        });
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setLoadingList(false);
          setError(err instanceof Error ? err.message : "Failed to load OCR inspector documents.");
        }
      });

    return () => controller.abort();
  }, [tenantFilter, notebookFilter, statusFilter, needsReviewOnly, listTick]);

  useEffect(() => {
    if (!selectedDocId) return;
    const controller = new AbortController();
    void fetchInspectorPage(selectedDocId, pageNumber, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setPageData(data);
        setLoadingPage(false);
        setError(null);
        onPageSynced(data);
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setLoadingPage(false);
          setError(err instanceof Error ? err.message : "Failed to load page diagnostics.");
        }
      });

    return () => controller.abort();
  }, [pageNumber, selectedDocId, pageTick, onPageSynced]);

  const selectedDoc = useMemo(
    () => pageData?.document ?? documents.find((d) => d.documentId === selectedDocId) ?? null,
    [documents, pageData, selectedDocId],
  );

  const selectedDocActive =
    selectedDoc?.jobStatus === "Queued" || selectedDoc?.jobStatus === "Processing";
  const anyDocActive =
    selectedDocActive ||
    documents.some((d) => d.jobStatus === "Queued" || d.jobStatus === "Processing");

  // Only refresh the inspected page payload when the selected document itself is still running,
  // preventing background jobs in other documents from clobbering active Markdown edits.
  // Pause polling while the tab is hidden.
  useEffect(() => {
    if (!anyDocActive) return;
    const tick = () => {
      if (typeof document === "undefined" || !document.hidden) {
        refreshInspector(selectedDocActive);
      }
    };
    const timer = window.setInterval(tick, 3000);
    const onVisibility = () => {
      if (!document.hidden) refreshInspector(selectedDocActive);
    };
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [anyDocActive, refreshInspector, selectedDocActive]);

  return {
    tenantIds,
    notebooks,
    documents,
    selectedDoc,
    selectedDocId,
    setSelectedDocId,
    pageNumber,
    setPageNumber,
    pageData,
    setPageData,
    loadingList,
    setLoadingList,
    loadingPage,
    setLoadingPage,
    error,
    setError,
    refreshInspector,
  };
}
