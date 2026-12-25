"use client";

import { useState } from "react";
import { Info, X } from "lucide-react";
import type { TruncatedSourceNotice } from "./types";

export function TruncatedSourceBanner({ sources }: { sources?: TruncatedSourceNotice[] | null }) {
  const [dismissed, setDismissed] = useState(false);
  if (dismissed || !sources || sources.length === 0) return null;

  const summary = sources
    .map((s) => `${s.fileName} (pages 1\u2013${s.indexedPageCount} of ${s.originalPageCount})`)
    .join(", ");

  return (
    <div
      role="status"
      className="flex items-center justify-between gap-2 rounded-xl border border-amber-500/50 bg-amber-500/15 px-3 py-2 text-xs text-foreground"
    >
      <div className="flex min-w-0 items-center gap-2">
        <Info size={14} className="shrink-0 text-amber-500" aria-hidden="true" />
        <p className="min-w-0 break-words">
          Demo page limit active: indexed coverage is limited to <span className="font-mono">{summary}</span>.
        </p>
      </div>
      <button
        type="button"
        onClick={() => setDismissed(true)}
        aria-label="Dismiss page limit notice"
        className="shrink-0 rounded p-1 text-ws-muted transition-colors hover:bg-amber-500/20 hover:text-foreground"
      >
        <X size={13} />
      </button>
    </div>
  );
}
