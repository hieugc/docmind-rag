import { useCallback, useEffect, useMemo, useState } from "react";
import { fetchInspectorDocuments, fetchInspectorPage } from "./adminApi";
import type {
  AdminInspectedDocumentSummary,
  AdminInspectorNotebookOption,
  AdminInspectorPageResponse,
} from "./types";

interface UseInspectorPollingArgs {
  adminKey: string;
  tenantFilter: string;
  notebookFilter: string;
  statusFilter: string;
  initialDocumentId?: string;
  initialPage?: number;
  onPageSynced: (data: AdminInspectorPageResponse) => void;
}

export function useInspectorPolling({
  adminKey,
  tenantFilter,
  notebookFilter,
  statusFilter,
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
      adminKey,
      {
        tenantId: tenantFilter || undefined,
        notebookId: notebookFilter || undefined,
        status: statusFilter || undefined,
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
  }, [adminKey, tenantFilter, notebookFilter, statusFilter, listTick]);

  useEffect(() => {
    if (!selectedDocId) return;
    const controller = new AbortController();
    void fetchInspectorPage(adminKey, selectedDocId, pageNumber, controller.signal)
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
  }, [adminKey, pageNumber, selectedDocId, pageTick, onPageSynced]);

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
  useEffect(() => {
    if (!anyDocActive) return;
    const timer = window.setInterval(() => refreshInspector(selectedDocActive), 3000);
    return () => window.clearInterval(timer);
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
