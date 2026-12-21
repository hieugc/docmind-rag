"use client";

import { useCallback, useEffect, useState } from "react";
import Link from "next/link";
import { ArrowLeft, Pin, Plus, StickyNote, Trash2 } from "lucide-react";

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

export default function NotesManagementPage() {
  const [notebooks, setNotebooks] = useState<Notebook[]>([]);
  const [activeNotebookId, setActiveNotebookId] = useState<string>("");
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
    <div className="flex min-h-screen flex-col bg-zinc-950 text-zinc-100">
      <header className="flex items-center justify-between border-b border-zinc-800 bg-zinc-900/70 px-6 py-3">
        <div className="flex items-center gap-4">
          <Link
            href="/"
            className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-700 bg-zinc-800/70 px-3 py-1.5 text-xs font-medium text-zinc-200 hover:bg-zinc-800"
          >
            <ArrowLeft className="h-3.5 w-3.5" />
            Back to Workspace
          </Link>
          <div className="flex items-center gap-2">
            <StickyNote className="h-4 w-4 text-amber-400" />
            <span className="text-sm font-semibold">Notes Management</span>
          </div>
          <select
            value={activeNotebookId}
            onChange={(e) => void handleSelectNotebook(e.target.value)}
            className="rounded-lg border border-zinc-700 bg-zinc-900 px-3 py-1.5 text-xs text-zinc-200 focus:border-indigo-500 focus:outline-none"
          >
            {notebooks.map((nb) => (
              <option key={nb.id} value={nb.id}>
                {nb.title}
              </option>
            ))}
          </select>
        </div>

        <button
          type="button"
          onClick={() => setShowCreate((v) => !v)}
          className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-xs font-medium text-white transition hover:bg-indigo-500"
        >
          <Plus className="h-3.5 w-3.5" />
          New Note
        </button>
      </header>

      <main className="mx-auto flex w-full max-w-5xl flex-1 flex-col gap-6 px-6 py-8">
        {error && (
          <div className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-300">
            {error}
          </div>
        )}

        {showCreate && (
          <form onSubmit={(e) => void handleCreateNote(e)} className="rounded-xl border border-zinc-800 bg-zinc-900 p-5 space-y-3">
            <h2 className="text-sm font-semibold">Create Markdown Note</h2>
            <input
              type="text"
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder="Note title..."
              className="w-full rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-2 text-sm text-zinc-100 placeholder:text-zinc-500 focus:border-indigo-500 focus:outline-none"
            />
            <textarea
              rows={5}
              value={content}
              onChange={(e) => setContent(e.target.value)}
              placeholder="Write or paste Markdown synthesis..."
              className="w-full rounded-lg border border-zinc-700 bg-zinc-950 p-3 font-mono text-xs text-zinc-200 placeholder:text-zinc-500 focus:border-indigo-500 focus:outline-none"
            />
            <div className="flex justify-end gap-2">
              <button
                type="button"
                onClick={() => setShowCreate(false)}
                className="rounded-lg border border-zinc-700 px-3 py-1.5 text-xs text-zinc-300 hover:bg-zinc-800"
              >
                Cancel
              </button>
              <button
                type="submit"
                disabled={isSaving || !content.trim()}
                className="rounded-lg bg-indigo-600 px-4 py-1.5 text-xs font-medium text-white hover:bg-indigo-500 disabled:opacity-50"
              >
                {isSaving ? "Saving..." : "Save Note"}
              </button>
            </div>
          </form>
        )}

        <section className="grid grid-cols-1 gap-4 md:grid-cols-2">
          {notes.map((note) => (
            <article key={note.id} className="flex flex-col justify-between rounded-xl border border-zinc-800 bg-zinc-900 p-4">
              <div>
                <div className="flex items-start justify-between gap-2">
                  <div className="flex items-center gap-2">
                    <StickyNote className="h-4 w-4 shrink-0 text-amber-400" />
                    <h3 className="text-sm font-semibold text-zinc-100">{note.title}</h3>
                  </div>
                  <button
                    type="button"
                    onClick={() => void handleDeleteNote(note.id)}
                    className="rounded p-1 text-zinc-500 hover:bg-zinc-800 hover:text-rose-400"
                    aria-label={`Delete ${note.title}`}
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                  </button>
                </div>
                <p className="mt-2.5 whitespace-pre-wrap text-xs leading-relaxed text-zinc-400">
                  {note.content}
                </p>
              </div>

              <div className="mt-4 flex items-center justify-between border-t border-zinc-800 pt-3">
                <span className="text-[11px] text-zinc-500">
                  {new Date(note.createdAtUtc).toLocaleString()}
                </span>
                <button
                  type="button"
                  disabled={note.isPinnedAsSource}
                  onClick={() => void handlePinNote(note.id)}
                  className={`inline-flex items-center gap-1 rounded-lg px-2.5 py-1 text-[11px] font-medium ${
                    note.isPinnedAsSource
                      ? "bg-emerald-500/15 text-emerald-300"
                      : "bg-zinc-800 text-zinc-200 hover:bg-indigo-600 hover:text-white"
                  }`}
                >
                  <Pin className="h-3 w-3" />
                  {note.isPinnedAsSource ? "Pinned as Source" : "Pin as Source"}
                </button>
              </div>
            </article>
          ))}

          {notes.length === 0 && (
            <div className="col-span-full rounded-xl border border-dashed border-zinc-800 p-10 text-center text-xs text-zinc-500">
              No notes in this notebook yet. Click &quot;+ New Note&quot; or save an AI answer from the Workspace.
            </div>
          )}
        </section>
      </main>
    </div>
  );
}
