"use client";

import { useEffect, useState } from "react";
import { Pin, Plus, StickyNote, X } from "lucide-react";
import { apiJson, apiRequest, jsonBody } from "./api";
import type { WorkspaceNote } from "./types";

export function NotesDrawer({ notebookId, revision, onPinned, onClose, onFailure }: {
  notebookId: string; revision: number; onPinned: () => void; onClose?: () => void; onFailure: (error: unknown) => void;
}) {
  const [notes, setNotes] = useState<WorkspaceNote[]>([]);
  const [edit, setEdit] = useState<{ id?: string; title: string; content: string } | null>(null);
  const [pending, setPending] = useState(false);
  const base = `/api/notebooks/${notebookId}/notes`;

  useEffect(() => {
    const request = new AbortController();
    if (notebookId) void apiJson<WorkspaceNote[]>(base, { signal: request.signal })
      .then(setNotes).catch((error) => { if (!request.signal.aborted) onFailure(error); });
    return () => request.abort();
  }, [base, notebookId, onFailure, revision]);

  async function save() {
    if (!edit?.content.trim() || pending) return;
    setPending(true);
    try {
      const { id, title, content } = edit;
      const note = await apiJson<WorkspaceNote>(id ? `/api/notes/${id}` : base, jsonBody({ title, content }, id ? "PATCH" : "POST"));
      setNotes((current) => id ? current.map((item) => item.id === id ? note : item) : [note, ...current]);
      setEdit(null);
    } catch (error) {
      onFailure(error);
    } finally {
      setPending(false);
    }
  }

  async function pin(note: WorkspaceNote) {
    setPending(true);
    try {
      const answer = await apiJson<{ note: WorkspaceNote }>(`/api/notes/${note.id}/pin`, { method: "POST" });
      setNotes((current) => current.map((item) => item.id === note.id ? answer.note : item));
      onPinned();
    } catch (error) {
      onFailure(error);
    } finally {
      setPending(false);
    }
  }

  async function deleteNote(id: string) {
    try {
      await apiRequest(`/api/notes/${id}`, { method: "DELETE" });
      setNotes((list) => list.filter((note) => note.id !== id));
      setEdit(null);
    } catch (error) {
      onFailure(error);
    }
  }

  return (
    <section aria-label="Saved notes" className="min-w-0">
      <header className="mb-2 flex flex-wrap items-center justify-between gap-2">
        <h2 className="flex items-center gap-1.5 text-sm font-medium"><StickyNote size={15} /> Saved Notes ({notes.length})</h2>
        <div className="flex gap-1">
          <button type="button" aria-label="New note" className="ws-button" onClick={() => setEdit({ title: "", content: "" })}><Plus size={14} /></button>
          {onClose && <button type="button" aria-label="Close notes" className="ws-button" onClick={onClose}><X size={14} /></button>}
        </div>
      </header>
      {edit && (
        <form className="ws-card mb-3 grid gap-2 p-3" onSubmit={(event) => { event.preventDefault(); void save(); }}>
          <input aria-label="Note title" placeholder="Title" className="ws-field" value={edit.title}
            onChange={(event) => setEdit({ ...edit, title: event.target.value })} />
          <textarea aria-label="Note content" placeholder="Write a note" rows={5} className="ws-field resize-y"
            value={edit.content} onChange={(event) => setEdit({ ...edit, content: event.target.value })} />
          <div className="flex flex-wrap gap-1.5">
            <button type="submit" className="ws-button ws-primary" disabled={pending || !edit.content.trim()}>Save note</button>
            <button type="button" className="ws-button" onClick={() => setEdit(null)}>Cancel</button>
            {edit.id && <button type="button" className="ws-button text-tone-rose" onClick={() => void deleteNote(edit.id!)}>Delete</button>}
          </div>
        </form>
      )}
      <div className="grid gap-2">
        {notes.length === 0 && !edit && <p className="text-xs text-ws-muted">Pin an answer or add a note to this notebook.</p>}
        {notes.map((note) => (
          <article key={note.id} className="ws-card p-3">
            <button type="button" className="w-full break-words text-left text-sm font-medium hover:text-tone-indigo"
              onClick={() => setEdit(note)}>{note.title}</button>
            <p className="mt-1 line-clamp-3 break-words text-xs text-ws-muted">{note.content}</p>
            <button type="button" className={`mt-2 inline-flex items-center gap-1 rounded-md px-2 py-1 text-xs ${note.isPinnedAsSource ? "bg-emerald-500/15 text-tone-emerald" : "bg-ws-hover"}`}
              disabled={pending} onClick={() => void pin(note)}><Pin size={12} /> {note.isPinnedAsSource ? "Pinned as Source" : "Pin as Source"}</button>
          </article>
        ))}
      </div>
    </section>
  );
}
