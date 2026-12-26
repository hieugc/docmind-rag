"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { Pin, Plus, StickyNote, Trash2 } from "lucide-react";
import { apiJson, apiRequest, jsonBody } from "../workspace/api";

interface Notebook {
  id: string;
  title: string;
}

interface NoteItem {
  id: string;
  notebookId: string;
  title: string;
  content: string;
  isPinnedAsSource: boolean;
  sourceDocumentId?: string | null;
  createdAtUtc: string;
}

export function NotesPanel() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [activeNotebookId, setActiveNotebookId] = useState("");
  const [notes, setNotes] = useState<NoteItem[]>([]);
  const [showCreate, setShowCreate] = useState(false);
  const [title, setTitle] = useState("");
  const [content, setContent] = useState("");
  const [isSaving, setIsSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const activeLoad = useRef<AbortController | null>(null);

  const loadNotes = useCallback(async (nbId: string, signal?: AbortSignal) => {
    if (!nbId) {
      setNotes([]);
      return;
    }
    const list = await apiJson<NoteItem[]>(`/api/notebooks/${nbId}/notes`, { signal });
    if (!signal?.aborted) setNotes(list);
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void apiJson<Notebook[]>("/api/notebooks", { signal: controller.signal })
      .then(async (list) => {
        if (controller.signal.aborted) return;
        setNotebooks(list);
        if (list.length > 0) {
          setActiveNotebookId(list[0].id);
          await loadNotes(list[0].id, controller.signal);
        }
      })
      .catch((e: unknown) => {
        if (!controller.signal.aborted) {
          setError(e instanceof Error ? e.message : "Failed to load notebooks");
        }
      });
    return () => {
      controller.abort();
      activeLoad.current?.abort();
    };
  }, [loadNotes]);

  const handleSelectNotebook = async (nbId: string) => {
    activeLoad.current?.abort();
    const controller = new AbortController();
    activeLoad.current = controller;
    setActiveNotebookId(nbId);
    setError(null);
    try {
      await loadNotes(nbId, controller.signal);
    } catch (e) {
      if (!controller.signal.aborted) {
        setError(e instanceof Error ? e.message : "Failed to load notes");
      }
    }
  };

  const handleCreateNote = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeNotebookId || !content.trim()) return;
    setIsSaving(true);
    setError(null);
    try {
      await apiJson(`/api/notebooks/${activeNotebookId}/notes`, jsonBody({
        title: title.trim() || "Untitled Note",
        content: content.trim(),
      }));
      setTitle("");
      setContent("");
      setShowCreate(false);
      await loadNotes(activeNotebookId);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to save note");
    } finally {
      setIsSaving(false);
    }
  };

  const handlePinNote = async (noteId: string) => {
    setError(null);
    try {
      await apiRequest(`/api/notes/${noteId}/pin`, { method: "POST" });
      await loadNotes(activeNotebookId);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to pin note as source");
    }
  };

  const handleDeleteNote = async (noteId: string) => {
    setError(null);
    try {
      await apiRequest(`/api/notes/${noteId}`, { method: "DELETE" });
      setNotes((prev) => prev.filter((n) => n.id !== noteId));
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to delete note");
    }
  };

  return (
    <div className="mx-auto flex w-full min-w-0 max-w-6xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Notebook Notes</h2>
          <p className="mt-1 text-sm text-ws-muted">Organize your notes and pin them as sources for chat.</p>
        </div>
        <div className="flex min-w-0 flex-wrap items-center gap-2">
          <select
            value={activeNotebookId}
            onChange={(e) => void handleSelectNotebook(e.target.value)}
            aria-label="Notebook for notes"
            className="dm-field max-w-full py-1.5 text-xs sm:max-w-56"
          >
            {notebooks.map((nb) => <option key={nb.id} value={nb.id}>{nb.title}</option>)}
          </select>
          <button type="button" aria-expanded={showCreate} onClick={() => setShowCreate((value) => !value)} className="dm-button dm-primary">
            <Plus className="size-3.5" /> New Note
          </button>
        </div>
      </div>

      {error && (
        <div role="alert" className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-4 py-2.5 text-xs text-tone-rose">{error}</div>
      )}

      {showCreate && (
        <form onSubmit={(e) => void handleCreateNote(e)} className="dm-card space-y-4 p-4 sm:p-5">
          <h3 className="flex items-center gap-2 text-sm font-semibold"><StickyNote className="size-4 text-tone-indigo" /> New Markdown Note</h3>
          <label className="block space-y-1.5 text-xs font-medium text-foreground">
            <span>Title</span>
            <input type="text" value={title} onChange={(e) => setTitle(e.target.value)} placeholder="Note title…" className="dm-field w-full" />
          </label>
          <label className="block space-y-1.5 text-xs font-medium text-foreground">
            <span>Markdown content</span>
            <textarea rows={5} value={content} onChange={(e) => setContent(e.target.value)} placeholder="Write or paste your notes…" className="dm-field w-full resize-y font-mono text-xs leading-relaxed" />
          </label>
          <div className="flex justify-end gap-2">
            <button type="button" onClick={() => setShowCreate(false)} className="dm-button">Cancel</button>
            <button type="submit" disabled={isSaving || !content.trim()} className="dm-button dm-primary">
              {isSaving ? "Saving..." : "Save Note"}
            </button>
          </div>
        </form>
      )}

      {notes.length === 0 ? (
        <p className="rounded-lg border border-dashed border-ws-line p-8 text-center text-sm text-ws-muted">
          No notes in this notebook yet.
        </p>
      ) : (
        <section aria-label="Saved notebook notes" className="grid gap-4 md:grid-cols-2">
          {notes.map((note) => (
            <article key={note.id} className="dm-card flex min-w-0 flex-col justify-between p-4 sm:p-5">
              <div>
                <header className="flex items-start justify-between gap-2">
                  <h3 className="flex min-w-0 items-start gap-2 break-words text-sm font-semibold">
                    <StickyNote className="mt-0.5 size-4 shrink-0 text-tone-indigo" />
                    <span className="min-w-0">{note.title}</span>
                  </h3>
                  <button type="button" onClick={() => void handleDeleteNote(note.id)} className="dm-icon hover:text-tone-rose" aria-label={`Delete ${note.title}`}>
                    <Trash2 className="size-3.5" />
                  </button>
                </header>
                <p className="mt-2.5 rounded-md bg-ws-rail p-3 break-words whitespace-pre-wrap text-sm leading-relaxed text-foreground">{note.content}</p>
              </div>
              <footer className="mt-4 flex flex-wrap items-center justify-between gap-2 border-t border-ws-line pt-3">
                <time dateTime={note.createdAtUtc} className="text-xs text-ws-muted">{new Date(note.createdAtUtc).toLocaleString()}</time>
                <button
                  type="button"
                  disabled={note.isPinnedAsSource}
                  onClick={() => void handlePinNote(note.id)}
                  className={`dm-button ${note.isPinnedAsSource ? "border-emerald-500/35 bg-emerald-500/10 text-tone-emerald disabled:opacity-100" : ""}`}
                >
                  <Pin className="size-3" />
                  {note.isPinnedAsSource ? "Pinned as Source" : "Pin as Source"}
                </button>
              </footer>
            </article>
          ))}
        </section>
      )}
    </div>
  );
}
