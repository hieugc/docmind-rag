"use client";

import { useCallback, useEffect, useState } from "react";
import { Pin, Plus, StickyNote, Trash2 } from "lucide-react";

const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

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

  const loadNotes = useCallback(async (nbId: string) => {
    if (!nbId) return;
    const res = await fetch(`${API_URL}/api/notebooks/${nbId}/notes`, { credentials: "include" });
    if (res.ok) setNotes(await res.json());
  }, []);

  useEffect(() => {
    let active = true;
    fetch(`${API_URL}/api/notebooks`, { credentials: "include" })
      .then(async (res) => {
        if (!active || !res.ok) return;
        const list: Notebook[] = await res.json();
        setNotebooks(list);
        if (list.length > 0) {
          setActiveNotebookId(list[0].id);
          const nRes = await fetch(`${API_URL}/api/notebooks/${list[0].id}/notes`, { credentials: "include" });
          if (active && nRes.ok) setNotes(await nRes.json());
        }
      })
      .catch((e: unknown) => {
        if (active) setError(e instanceof Error ? e.message : "Failed to load notebooks");
      });
    return () => {
      active = false;
    };
  }, []);

  const handleSelectNotebook = async (nbId: string) => {
    setActiveNotebookId(nbId);
    await loadNotes(nbId);
  };

  const handleCreateNote = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!activeNotebookId || !content.trim()) return;
    setIsSaving(true);
    setError(null);
    try {
      const res = await fetch(`${API_URL}/api/notebooks/${activeNotebookId}/notes`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        credentials: "include",
        body: JSON.stringify({
          title: title.trim() || "Untitled Note",
          content: content.trim(),
        }),
      });
      if (!res.ok) throw new Error("Failed to save note");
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
    const res = await fetch(`${API_URL}/api/notes/${noteId}/pin`, {
      method: "POST",
      credentials: "include",
    });
    if (res.ok) await loadNotes(activeNotebookId);
  };

  const handleDeleteNote = async (noteId: string) => {
    const res = await fetch(`${API_URL}/api/notes/${noteId}`, {
      method: "DELETE",
      credentials: "include",
    });
    if (res.ok) setNotes((prev) => prev.filter((n) => n.id !== noteId));
  };

  return (
    <div className="mx-auto flex w-full min-w-0 max-w-6xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Notebook Notes</h2>
          <p className="mt-1 text-sm text-zinc-400">Organize your notes and pin them as sources for chat.</p>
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
        <div role="alert" className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-300">{error}</div>
      )}

      {showCreate && (
        <form onSubmit={(e) => void handleCreateNote(e)} className="dm-card space-y-4 p-4 sm:p-5">
          <h3 className="flex items-center gap-2 text-sm font-semibold"><StickyNote className="size-4 text-indigo-300" /> New Markdown Note</h3>
          <label className="block space-y-1.5 text-xs font-medium text-zinc-300">
            <span>Title</span>
            <input type="text" value={title} onChange={(e) => setTitle(e.target.value)} placeholder="Note title…" className="dm-field w-full" />
          </label>
          <label className="block space-y-1.5 text-xs font-medium text-zinc-300">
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
        <p className="rounded-lg border border-dashed border-zinc-800 p-8 text-center text-sm text-zinc-400">
          No notes in this notebook yet.
        </p>
      ) : (
        <section aria-label="Saved notebook notes" className="grid gap-4 md:grid-cols-2">
          {notes.map((note) => (
            <article key={note.id} className="dm-card flex min-w-0 flex-col justify-between p-4 sm:p-5">
              <div>
                <header className="flex items-start justify-between gap-2">
                  <h3 className="flex min-w-0 items-start gap-2 break-words text-sm font-semibold">
                    <StickyNote className="mt-0.5 size-4 shrink-0 text-indigo-300" />
                    <span className="min-w-0">{note.title}</span>
                  </h3>
                  <button type="button" onClick={() => void handleDeleteNote(note.id)} className="dm-icon hover:text-rose-400" aria-label={`Delete ${note.title}`}>
                    <Trash2 className="size-3.5" />
                  </button>
                </header>
                <p className="mt-2.5 rounded-md bg-panel-low p-3 break-words whitespace-pre-wrap text-sm leading-relaxed text-zinc-300">{note.content}</p>
              </div>
              <footer className="mt-4 flex flex-wrap items-center justify-between gap-2 border-t border-zinc-800 pt-3">
                <time dateTime={note.createdAtUtc} className="text-xs text-zinc-400">{new Date(note.createdAtUtc).toLocaleString()}</time>
                <button
                  type="button"
                  disabled={note.isPinnedAsSource}
                  onClick={() => void handlePinNote(note.id)}
                  className={`dm-button ${note.isPinnedAsSource ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-300 disabled:opacity-100" : ""}`}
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
