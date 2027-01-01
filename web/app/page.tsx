"use client";

import Link from "next/link";
import { useEffect, useState } from "react";
import { useRouter } from "next/navigation";
import { Activity, BookOpen, FolderPlus, History, Layers3, LogIn, LogOut, Mail, Settings2, ShieldAlert, StickyNote, Trash2, X } from "lucide-react";
import { SignOutConfirmModal } from "@/components/auth/SignOutConfirmModal";
import { useGuardedSignOut } from "@/components/auth/useGuardedSignOut";
import { AudioPlayer } from "@/components/workspace/AudioPlayer";
import { ChatWorkspacePanel } from "@/components/workspace/ChatWorkspacePanel";
import { EntityLookupPanel } from "@/components/workspace/EntityLookupPanel";
import { ExternalSyncPanel } from "@/components/workspace/ExternalSyncPanel";
import { GlobalUploadBadge } from "@/components/workspace/GlobalUploadBadge";
import { NotesDrawer } from "@/components/workspace/NotesDrawer";
import { SourceViewerPanel } from "@/components/workspace/SourceViewerPanel";
import { sourceScope, TreeSourcesPanel, type TreeSelections } from "@/components/workspace/TreeSourcesPanel";
import { AppTourButton } from "@/components/tour/AppTourButton";
import { fetchSessionStatus, PUBLIC_DEMO_EMAIL } from "@/lib/authClient";
import type { AudioOverview, Citation, EntityLookupHit, SourceDocument } from "@/components/workspace/types";
import { useWorkspace } from "@/components/workspace/useWorkspace";

type Workspace = ReturnType<typeof useWorkspace>;

export default function Home() {
  const router = useRouter();
  const [authorized, setAuthorized] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    void fetchSessionStatus(controller.signal).catch(() => null).then((session) => {
      if (controller.signal.aborted) return;
      if (session?.quota && (session.authMode === "Enforced" || process.env.NEXT_PUBLIC_API_URL !== "")) {
        setAuthorized(true);
        return;
      }
      const next = window.location.pathname + window.location.search;
      router.replace(`/login?next=${encodeURIComponent(next)}`);
    });
    return () => controller.abort();
  }, [router]);

  return authorized ? <AuthorizedWorkspace /> : null;
}

function AuthorizedWorkspace() {
  const workspace = useWorkspace();
  const signOut = useGuardedSignOut("/login?next=/", workspace.report);
  const [adding, setAdding] = useState(false);
  const [title, setTitle] = useState("");
  const { notebookId, quota, failure, engineStatus } = workspace;
  const filesUsed = quota?.documentsUsed ?? workspace.docs.length;
  const maxFiles = quota?.maxDocuments ?? 10;
  const isAdminUser = Boolean(quota && (quota.isBypass || quota.role === "Admin"));

  return (
    <div className="flex h-dvh min-w-0 flex-col overflow-hidden bg-background text-foreground">
      <header className="flex shrink-0 flex-wrap items-center justify-between gap-x-4 gap-y-2 border-b border-ws-line bg-ws-rail px-3 py-2.5 sm:px-6">
        <div data-tour="ws-notebook" className="flex min-w-0 flex-wrap items-center gap-2.5">
          <Link href="/" className="flex shrink-0 items-center gap-2 font-medium">
            <span className="dm-brand"><BookOpen size={16} /></span>
            <span className="text-sm">DocMind RAG</span>
          </Link>
          <span className="text-ws-muted" aria-hidden="true">/</span>
          <select aria-label="Current notebook" className="ws-field max-w-44 py-1 text-xs sm:max-w-60" value={notebookId}
            onChange={(event) => void workspace.selectNotebook(event.target.value)}>
            {!notebookId && <option value="">{workspace.loading ? "Loading…" : "Choose a notebook"}</option>}
            {workspace.notebooks.map((notebook) => <option key={notebook.id} value={notebook.id}>{notebook.title}</option>)}
          </select>
          <button type="button" className="ws-button px-2" aria-label="New notebook" onClick={() => setAdding((current) => !current)}>
            <FolderPlus size={15} />
          </button>
          {adding && (
            <form className="flex min-w-0 flex-wrap gap-1" onSubmit={(event) => {
              event.preventDefault();
              void workspace.createNotebook(title).then(() => { setAdding(false); setTitle(""); }).catch(workspace.report);
            }}>
              <input className="ws-field w-32 py-1 text-xs" required aria-label="Notebook title" value={title}
                onChange={(event) => setTitle(event.target.value)} placeholder="Notebook name" />
              <button type="submit" className="ws-button ws-primary">Create</button>
            </form>
          )}
        </div>
        <div data-tour="ws-manage" className="flex min-w-0 flex-wrap items-center gap-2">
          {quota && <span title={quota.isBypass ? undefined : `Session expires ${quota.expiresAtUtc}`} className={`rounded-full border px-2.5 py-1 text-[11px] tabular-nums ${failure?.status === 429 ? "border-rose-500/50 text-tone-rose" : "border-ws-line text-ws-muted"}`}>
            <span className="mr-1 inline-block size-1.5 rounded-full bg-indigo-500" />
            {quota.isBypass
              ? `Demo workspace · ${filesUsed}/${maxFiles} files`
              : quota.role === "Admin"
                ? `Admin · ${filesUsed}/${maxFiles} files`
                : `${quota.role} · ${filesUsed}/${maxFiles} files · ${Math.max(0, quota.maxRequestsPerDay - quota.requestsUsedToday)}/${quota.maxRequestsPerDay} left${quota.maxTotalOcrPages != null ? ` · ${quota.totalOcrPagesUsed ?? 0}/${quota.maxTotalOcrPages}p OCR` : ""}`}
          </span>}
          <GlobalUploadBadge
            activeNotebookId={notebookId}
            notebooks={workspace.notebooks}
            buttonClassName="ws-button"
            onSelectNotebook={(id) => void workspace.selectNotebook(id)}
          />
          {isAdminUser && (
            <>
              <Link className="ws-button" href={notebookId ? `/manage?notebookId=${encodeURIComponent(notebookId)}` : "/manage"}><Settings2 size={13} /> Manage</Link>
              <Link className="ws-button" href="/manage?tab=eval"><Activity size={13} /> Eval</Link>
            </>
          )}
          {quota && !quota.isBypass ? (
            <button type="button" onClick={signOut.requestSignOut} disabled={signOut.signingOut} className="ws-button">
              <LogOut size={13} /> {signOut.signingOut ? "Signing out…" : "Sign Out"}
            </button>
          ) : (
            <Link className="ws-button" href="/login?next=/"><LogIn size={13} /> Sign In</Link>
          )}
          <AppTourButton surface="workspace" />
        </div>
      </header>
      {failure?.code === "DEMO_OFFLINE" && (
        <div role="status" className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs text-tone-amber sm:px-6">
          <span className="min-w-0 flex-1 break-words">
            <strong>Live AI origin is currently sleeping.</strong> Documents and AI chat run on-demand via private host. Request a live demo window anytime by email.
          </span>
          <a
            href={`mailto:${failure.contactEmail ?? PUBLIC_DEMO_EMAIL}?subject=${encodeURIComponent("DocMind RAG Demo Access Request")}`}
            className="ws-button ws-primary"
          >
            <Mail size={13} /> Request Live Access ({failure.contactEmail ?? PUBLIC_DEMO_EMAIL})
          </a>
        </div>
      )}
      {failure?.status === 401 && (
        <div role="alert" className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b border-amber-500/40 bg-amber-500/10 px-3 py-2 text-xs text-tone-amber sm:px-6">
          <span>Authentication required — sign in with your provisioned User account or Invite Token.</span>
          <Link href="/login?next=/" className="ws-button ws-primary">Go to Sign In</Link>
        </div>
      )}
      {engineStatus && !engineStatus.ready && engineStatus.code === "OCR_ENGINE_UNAVAILABLE" && (
        <div role="alert" className="flex shrink-0 flex-wrap items-center gap-2 border-b border-rose-500/40 bg-rose-500/10 px-3 py-2 text-xs text-tone-rose sm:px-6">
          <ShieldAlert size={15} className="shrink-0" />
          <span className="min-w-0 flex-1 break-words">
            <strong>OCR_ENGINE_UNAVAILABLE:</strong> Vision OCR Engine unavailable — configure AI Provider, <code className="font-mono">doclayout_yolo.onnx</code>, and <code className="font-mono">pdftoppm</code> before uploading PDFs.
            {engineStatus.error ? ` (${engineStatus.error})` : ""}
          </span>
        </div>
      )}
      <NotebookWorkspace key={notebookId} workspace={workspace} isAdminUser={isAdminUser} />
      <SignOutConfirmModal
        open={signOut.confirmOpen}
        activeCount={signOut.activeUploadCount}
        busy={signOut.signingOut}
        onCancel={signOut.cancelSignOut}
        onConfirm={signOut.confirmSignOut}
      />
    </div>
  );
}

function NotebookWorkspace({ workspace, isAdminUser }: { workspace: Workspace; isAdminUser: boolean }) {
  const [choices, setChoices] = useState<TreeSelections>({});
  const [citation, setCitation] = useState<Citation | null>(null);
  const [siblings, setSiblings] = useState<Citation[]>([]);
  const [notesRevision, setNotesRevision] = useState(0);
  const [audio, setAudio] = useState<AudioOverview>();
  const [right, setRight] = useState<"source" | "notes" | "audio" | null>(null);
  const [left, setLeft] = useState<"sources" | "history" | null>(null);
  const [sourceTab, setSourceTab] = useState<"files" | "web" | "entities">("files");
  const { notebookId, docs, busy, failure, loading, messages, report } = workspace;
  const scope = sourceScope(docs, choices);
  const answer = siblings.length && messages.find((message) => message.citations === siblings)?.content || undefined;

  function openCitation(value: Citation, related: Citation[]) {
    setCitation(value);
    setSiblings(related);
    setRight("source");
    setLeft(null);
  }

  function preview(doc: SourceDocument) {
    openCitation({ index: 1, chunkId: "", documentId: doc.id, fileName: doc.fileName, snippet: "", score: 0 }, []);
  }

  function openEntityHit(hit: EntityLookupHit) {
    openCitation({
      index: 1,
      chunkId: hit.chunkId,
      documentId: hit.documentId,
      fileName: hit.fileName,
      pageNumber: hit.pageNumber ?? null,
      sectionTitle: hit.sectionPath ?? hit.displayValue,
      snippet: hit.displayValue,
      score: 1,
      sourceMeta: { page: hit.pageNumber ?? null },
    }, []);
  }

  function pinned() {
    void workspace.reload(notebookId).catch(report);
  }

  return (
    <>
      <div className="flex shrink-0 flex-wrap items-center gap-1.5 border-b border-ws-line bg-ws-rail px-3 py-1.5 lg:hidden">
        <button type="button" aria-expanded={left === "sources"} className="ws-button" onClick={() => {
          setRight(null); setLeft(left === "sources" ? null : "sources");
        }}><Layers3 size={14} /> Sources</button>
        <button type="button" aria-expanded={left === "history"} className="ws-button" onClick={() => {
          setRight(null); setLeft(left === "history" ? null : "history");
        }}><History size={14} /> History</button>
        <button type="button" aria-expanded={right === "notes"} className="ws-button" disabled={!notebookId} onClick={() => {
          setLeft(null); setRight(right === "notes" ? null : "notes");
        }}><StickyNote size={14} /> Notes</button>
        {citation && <button type="button" className="ws-button" onClick={() => { setLeft(null); setRight("source"); }}>Source viewer</button>}
        {audio && <button type="button" className="ws-button" onClick={() => { setLeft(null); setRight("audio"); }}>Audio</button>}
      </div>

      <div className="relative grid min-h-0 min-w-0 flex-1 grid-cols-1 lg:grid-cols-[minmax(210px,260px)_minmax(0,1fr)_minmax(265px,340px)] xl:grid-cols-[300px_minmax(0,1fr)_minmax(340px,400px)]">
        <div data-tour="ws-sources" className={`${left ? "absolute inset-y-0 left-0 z-20 w-[min(320px,100%)] shadow-xl" : "hidden"} min-h-0 min-w-0 flex-col bg-ws-rail lg:static lg:flex lg:w-auto`}>
          <div className="flex shrink-0 flex-wrap items-center gap-1.5 border-b border-ws-line px-3 py-1.5">
            <button type="button" className="ws-button" onClick={() => setLeft(left === "history" ? "sources" : "history")}>
              {left === "history" ? <Layers3 size={14} /> : <History size={14} />} {left === "history" ? "Sources" : "History"}
            </button>
            <button type="button" className="ws-button" onClick={() => { workspace.newChat(); setRight(null); }}>New chat</button>
            <button type="button" aria-label="Close source panel" className="ws-button ml-auto lg:hidden" onClick={() => setLeft(null)}><X size={14} /></button>
          </div>
          {left === "history" ? (
            <section aria-label="Chat history" className="min-h-0 flex-1 space-y-1 overflow-y-auto px-3 py-3">
              {workspace.sessions.length === 0 && <p className="p-2 text-xs text-ws-muted">Notebook chats will appear here.</p>}
              {workspace.sessions.map((session) => <div className="flex min-w-0 items-center gap-1 rounded-lg hover:bg-ws-hover" key={session.id}>
                <button type="button" aria-current={session.id === workspace.sessionId ? "true" : undefined}
                  className="min-w-0 flex-1 truncate p-2 text-left text-xs"
                  onClick={() => { setRight(null); setLeft(null); void workspace.selectSession(session.id); }}>{session.title}</button>
                <button type="button" aria-label={`Delete chat ${session.title}`} className="p-2 text-ws-muted"
                  onClick={() => void workspace.deleteSession(session.id).catch(report)}><Trash2 size={13} /></button>
              </div>)}
            </section>
          ) : (
            <div className="flex min-h-0 flex-1 flex-col">
              <div role="tablist" aria-label="Source views" className="grid shrink-0 grid-cols-3 gap-1 border-b border-ws-line bg-ws-rail px-3 py-1.5 text-[11px]">
                {(["files", "web", "entities"] as const).map((tabId) => (
                  <button
                    key={tabId}
                    type="button"
                    role="tab"
                    aria-selected={sourceTab === tabId}
                    onClick={() => setSourceTab(tabId)}
                    className={`rounded-md px-2 py-1 font-medium transition-colors ${
                      sourceTab === tabId
                        ? "bg-primary text-white"
                        : "text-ws-muted hover:bg-ws-hover hover:text-foreground"
                    }`}
                  >
                    {tabId === "files" ? "Files" : tabId === "web" ? "Web" : "Entities"}
                  </button>
                ))}
              </div>
              <div className="min-h-0 flex-1">
                {sourceTab === "files" ? (
                  <TreeSourcesPanel documents={docs} choices={choices}
                    onChoice={(id, selection) => setChoices((current) => ({ ...current, [id]: selection }))}
                    onFailure={report} onUpload={(files) => void workspace.upload(files)}
                    onSeed={() => void workspace.seedDemo()}
                    canSeedDemo={isAdminUser}
                    onDismissDocument={async (doc) => {
                      await workspace.dismissDocument(doc.id);
                      if (citation?.documentId === doc.id) {
                        setCitation(null);
                        setSiblings([]);
                        if (right === "source") setRight(null);
                      }
                    }}
                    uploading={workspace.uploadQueue.some((item) => item.status === "queued" || item.status === "uploading" || item.status === "processing")}
                    uploadQueue={workspace.uploadQueue}
                    onDismissQueueItem={workspace.dismissQueueItem}
                    onClearSettledQueue={workspace.clearSettledQueue}
                    maxDocuments={workspace.quota?.maxDocuments}
                    uploadProgress={workspace.uploadProgress} onPreview={preview} />
                ) : sourceTab === "web" ? (
                  <ExternalSyncPanel
                    notebookId={notebookId}
                    disabled={loading || failure?.status === 401}
                    onSynced={async () => {
                      await workspace.reload(notebookId);
                      void workspace.refreshQuota();
                    }}
                    onFailure={report}
                  />
                ) : (
                  <EntityLookupPanel
                    notebookId={notebookId}
                    scope={scope}
                    onSelectHit={openEntityHit}
                    onFailure={report}
                  />
                )}
              </div>
            </div>
          )}
        </div>

        <ChatWorkspacePanel notebookId={notebookId} messages={messages} scope={scope} busy={busy === "chat"}
          authReady={!loading && failure?.status !== 401 && failure?.code !== "DEMO_OFFLINE"} failure={failure}
          retrievalMode={workspace.retrievalMode} onRetrievalModeChange={workspace.setRetrievalMode}
          onSend={(text) => workspace.send(text, scope)} onStop={workspace.stop}
          onDismissFailure={() => workspace.setFailure(undefined)} onVote={workspace.voteFeedback}
          onCitation={openCitation}
          onPin={async (content, cites) => { await workspace.noteFromAnswer(content, cites); setNotesRevision((value) => value + 1); setRight("notes"); }}
          onAudio={(overview) => { setAudio(overview); setRight("audio"); }} onFailure={report} />

        <div className={`${right ? "absolute inset-y-0 right-0 z-20 w-[min(440px,100%)] shadow-xl" : "hidden"} min-h-0 min-w-0 overflow-hidden border-l border-ws-line bg-ws-rail lg:static lg:block lg:w-auto`}>
          {right === "source" && citation ? (
            <SourceViewerPanel key={citation.documentId} citation={citation} siblings={siblings} isAdmin={isAdminUser}
              answer={answer} onChoose={(selected) => setCitation(selected)} onClose={() => setRight(null)} onFailure={report} />
          ) : (
            <aside className="h-full min-w-0 space-y-4 overflow-y-auto p-3 sm:p-4" aria-label="Notebook notes and audio">
              {right && <button type="button" aria-label="Close side panel" className="ws-button ml-auto flex lg:hidden" onClick={() => setRight(null)}><X size={14} /></button>}
              {audio && <AudioPlayer key={audio.title + audio.script[0]?.text} overview={audio} />}
              {notebookId && <NotesDrawer notebookId={notebookId} revision={notesRevision} onPinned={pinned} onFailure={report} />}
              {!audio && right !== "notes" && <p className="text-xs text-ws-muted">Select a citation to inspect its source.</p>}
            </aside>
          )}
        </div>
      </div>
    </>
  );
}
