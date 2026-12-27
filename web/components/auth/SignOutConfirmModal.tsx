"use client";

import { useEffect } from "react";
import { ShieldAlert } from "lucide-react";

interface SignOutConfirmModalProps {
  open: boolean;
  activeCount: number;
  busy?: boolean;
  onCancel: () => void;
  onConfirm: () => void;
}

export function SignOutConfirmModal({
  open,
  activeCount,
  busy = false,
  onCancel,
  onConfirm,
}: SignOutConfirmModalProps) {
  useEffect(() => {
    if (!open) return;
    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape" && !busy) {
        onCancel();
      }
    };
    window.addEventListener("keydown", handleKeyDown);
    return () => window.removeEventListener("keydown", handleKeyDown);
  }, [open, busy, onCancel]);

  if (!open) return null;

  const fileLabel = activeCount === 1 ? "file" : "files";

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm"
      onClick={() => {
        if (!busy) onCancel();
      }}
    >
      <div
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="signout-confirm-title"
        aria-describedby="signout-confirm-desc"
        className="ws-card w-full max-w-md border-amber-500/45 p-5 shadow-xl"
        onClick={(event) => event.stopPropagation()}
      >
        <div className="flex items-start gap-3">
          <span className="mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-lg border border-amber-500/40 bg-amber-500/15 text-tone-amber">
            <ShieldAlert size={18} />
          </span>
          <div className="min-w-0 flex-1">
            <h2 id="signout-confirm-title" className="text-sm font-semibold text-foreground">
              Confirm Sign Out
            </h2>
            <p id="signout-confirm-desc" className="mt-2 text-xs leading-relaxed text-ws-muted">
              An upload queue is currently in progress ({activeCount} {fileLabel} active or queued). Continuing to sign out will stop the remaining upload queue and discard queued transfers not yet transmitted to the server. Do you wish to proceed?
            </p>
          </div>
        </div>
        <div className="mt-5 flex flex-wrap justify-end gap-2">
          <button
            type="button"
            disabled={busy}
            onClick={onCancel}
            className="ws-button"
          >
            Cancel
          </button>
          <button
            type="button"
            disabled={busy}
            onClick={onConfirm}
            className="inline-flex min-h-8 items-center justify-center gap-1.5 rounded-lg border border-rose-500/50 bg-rose-500/15 px-3 py-1.5 text-xs font-medium text-tone-rose hover:bg-rose-500/25 disabled:cursor-not-allowed disabled:opacity-50"
          >
            {busy ? "Signing out…" : "Stop Queue & Sign Out"}
          </button>
        </div>
      </div>
    </div>
  );
}
