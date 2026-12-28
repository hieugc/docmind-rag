"use client";

import { useEffect, useRef, useState, type CSSProperties } from "react";
import { ArrowUpRight, FolderOpen, Loader2 } from "lucide-react";
import { useActiveUploadSummaries } from "./useGlobalUploadQueue";

interface NotebookLabel {
  id: string;
  title: string;
}

interface GlobalUploadBadgeProps {
  activeNotebookId?: string;
  notebooks?: readonly NotebookLabel[];
  buttonClassName?: string;
  onSelectNotebook: (notebookId: string) => void;
}

export function GlobalUploadBadge({
  activeNotebookId,
  notebooks,
  buttonClassName = "ws-button",
  onSelectNotebook,
}: GlobalUploadBadgeProps) {
  const summaries = useActiveUploadSummaries();
  const [open, setOpen] = useState(false);
  const [mobileTopPx, setMobileTopPx] = useState(96);
  const containerRef = useRef<HTMLDivElement | null>(null);
  const effectiveOpen = open && summaries.length > 0;

  useEffect(() => {
    if (!effectiveOpen) return;

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        setOpen(false);
      }
    };

    const handlePointerDown = (event: PointerEvent) => {
      if (containerRef.current && event.target instanceof Node && !containerRef.current.contains(event.target)) {
        setOpen(false);
      }
    };

    window.addEventListener("keydown", handleKeyDown);
    document.addEventListener("pointerdown", handlePointerDown);
    return () => {
      window.removeEventListener("keydown", handleKeyDown);
      document.removeEventListener("pointerdown", handlePointerDown);
    };
  }, [effectiveOpen]);

  if (summaries.length === 0) return null;

  const totalPending = summaries.reduce((sum, item) => sum + item.totalPending, 0);

  return (
    <div ref={containerRef} className="sm:relative">
      <button
        type="button"
        data-testid="global-upload-badge"
        aria-expanded={effectiveOpen}
        aria-haspopup="dialog"
        onClick={() => {
          if (!effectiveOpen && containerRef.current) {
            setMobileTopPx(Math.round(containerRef.current.getBoundingClientRect().bottom + 6));
          }
          setOpen((current) => !current);
        }}
        className={`${buttonClassName} border-indigo-500/45 bg-indigo-500/10 text-tone-indigo hover:border-indigo-500/70 tabular-nums`}
        title="View active background upload queues"
      >
        <Loader2 size={13} className="shrink-0 animate-spin" />
        <span>Uploading · {totalPending}</span>
      </button>

      {effectiveOpen && (
        <div
          role="dialog"
          aria-label="Background upload queues"
          data-testid="global-upload-popover"
          style={{ "--badge-mobile-top": `${mobileTopPx}px` } as CSSProperties}
          className="fixed inset-x-3 z-40 rounded-xl border border-ws-line bg-background p-2.5 shadow-xl [top:var(--badge-mobile-top)] sm:absolute sm:inset-x-auto sm:right-0 sm:top-full sm:mt-1.5 sm:w-80"
        >
          <div className="mb-2 flex items-center justify-between gap-2 border-b border-ws-line px-1 pb-2">
            <span className="text-xs font-semibold text-foreground">
              Background Uploads ({totalPending} {totalPending === 1 ? "file" : "files"})
            </span>
            <span className="text-[11px] text-ws-muted tabular-nums">
              {summaries.length} {summaries.length === 1 ? "notebook" : "notebooks"}
            </span>
          </div>

          <ul className="max-h-72 space-y-1.5 overflow-y-auto">
            {summaries.map((summary) => {
              const resolvedTitle =
                summary.notebookTitle ??
                notebooks?.find((nb) => nb.id === summary.notebookId)?.title ??
                `Notebook ${summary.notebookId.slice(0, 8)}`;
              const isCurrent = Boolean(activeNotebookId && activeNotebookId === summary.notebookId);
              const fileCountLabel = `${summary.totalPending} ${summary.totalPending === 1 ? "file" : "files"}`;

              return (
                <li key={summary.notebookId}>
                  <button
                    type="button"
                    data-testid={`global-upload-item-${summary.notebookId}`}
                    onClick={() => {
                      setOpen(false);
                      onSelectNotebook(summary.notebookId);
                    }}
                    className="flex w-full items-start gap-2.5 rounded-lg border border-ws-line bg-ws-rail px-2.5 py-2 text-left transition-colors hover:border-indigo-500/50"
                  >
                    <FolderOpen size={14} className="mt-0.5 shrink-0 text-tone-indigo" />
                    <div className="min-w-0 flex-1">
                      <div className="flex items-center justify-between gap-2">
                        <span className="truncate text-xs font-medium text-foreground">
                          {resolvedTitle}
                        </span>
                        <span className="shrink-0 rounded-full border border-indigo-500/35 bg-indigo-500/10 px-2 py-0.5 text-[10px] font-medium text-tone-indigo tabular-nums">
                          {fileCountLabel}
                        </span>
                      </div>
                      <p className="mt-0.5 truncate text-[11px] text-ws-muted">
                        {summary.currentFileName
                          ? `${summary.currentFileName}${summary.currentDetail ? ` — ${summary.currentDetail}` : ""}`
                          : "Queued for upload"}
                      </p>
                      <div className="mt-1 flex items-center justify-between gap-2 text-[10px] text-ws-muted tabular-nums">
                        <span>
                          {summary.activeCount} active · {summary.queuedCount} queued
                        </span>
                        <span className="inline-flex items-center gap-0.5 font-medium text-tone-indigo">
                          {isCurrent ? "Current" : (
                            <>
                              Open <ArrowUpRight size={11} />
                            </>
                          )}
                        </span>
                      </div>
                    </div>
                  </button>
                </li>
              );
            })}
          </ul>
        </div>
      )}
    </div>
  );
}
