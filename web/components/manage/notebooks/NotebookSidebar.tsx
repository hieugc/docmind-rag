"use client";

import { FolderPlus, Trash2 } from "lucide-react";
import type { ManageNotebook } from "./types";

interface NotebookSidebarProps {
  notebooks: ManageNotebook[];
  activeNotebookId: string;
  showCreateNb: boolean;
  onToggleCreate: () => void;
  onSelectNotebook: (id: string) => void;
  onDeleteNotebook: (id: string) => void;
}

export function NotebookSidebar({
  notebooks,
  activeNotebookId,
  showCreateNb,
  onToggleCreate,
  onSelectNotebook,
  onDeleteNotebook,
}: NotebookSidebarProps) {
  return (
    <aside aria-label="Notebooks" className="min-w-0 border-b border-ws-line bg-ws-rail p-4 lg:overflow-y-auto lg:border-r lg:border-b-0">
      <div className="mb-3 flex items-center justify-between gap-2">
        <h2 className="text-sm font-semibold">Notebooks <span className="ml-1 text-xs font-normal text-ws-muted">{notebooks.length}</span></h2>
        <button type="button" onClick={onToggleCreate} aria-expanded={showCreateNb} className="dm-button px-2">
          <FolderPlus className="size-3.5" /> New
        </button>
      </div>
      <div className="grid grid-cols-2 gap-2 lg:grid-cols-1">
        {notebooks.map((nb) => (
          <div
            key={nb.id}
            className={`flex min-w-0 items-start gap-1 rounded-md border px-2.5 py-2 text-xs ${
              activeNotebookId === nb.id
                ? "border-indigo-500/50 bg-ws-card text-foreground"
                : "border-ws-line bg-background text-ws-muted"
            }`}
          >
            <button type="button" aria-pressed={activeNotebookId === nb.id} onClick={() => onSelectNotebook(nb.id)} className="min-w-0 flex-1 text-left">
              <span className="block truncate font-medium text-foreground" title={nb.title}>{nb.title}</span>
              {nb.description && <span className="mt-1 line-clamp-2 block text-[11px] text-ws-muted">{nb.description}</span>}
            </button>
            <button type="button" onClick={() => onDeleteNotebook(nb.id)} className="dm-icon size-7 hover:text-tone-rose" aria-label={`Delete notebook ${nb.title}`}>
              <Trash2 className="size-3.5" />
            </button>
          </div>
        ))}
      </div>
    </aside>
  );
}
