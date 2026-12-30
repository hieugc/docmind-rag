"use client";

import { Suspense, useEffect, useState } from "react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Activity, ArrowLeft, BookOpen, LogIn, LogOut, ScanSearch, Settings2, SlidersHorizontal, StickyNote, Users } from "lucide-react";
import { SignOutConfirmModal } from "@/components/auth/SignOutConfirmModal";
import { useGuardedSignOut } from "@/components/auth/useGuardedSignOut";
import { GlobalUploadBadge } from "@/components/workspace/GlobalUploadBadge";
import { NotebooksPanel } from "@/components/manage/NotebooksPanel";
import { OcrInspectorPanel } from "@/components/manage/ocr-inspector/OcrInspectorPanel";
import { NotesPanel } from "@/components/manage/NotesPanel";
import { AccountsPanel } from "@/components/manage/AccountsPanel";
import { EvalPanel } from "@/components/manage/EvalPanel";
import { SettingsPanel } from "@/components/manage/SettingsPanel";
import { AppTourButton } from "@/components/tour/AppTourButton";
import { useAdminAuth } from "@/lib/useAdminAuth";

type ManageTab = "notebooks" | "ocr" | "notes" | "accounts" | "eval" | "settings";

const TABS: { id: ManageTab; label: string; icon: typeof BookOpen }[] = [
  { id: "notebooks", label: "Notebooks & OCR", icon: BookOpen },
  { id: "ocr", label: "OCR Inspector", icon: ScanSearch },
  { id: "notes", label: "Notes", icon: StickyNote },
  { id: "accounts", label: "Recruiter Accounts", icon: Users },
  { id: "eval", label: "Evaluation", icon: Activity },
  { id: "settings", label: "Settings", icon: SlidersHorizontal },
];

function ManageConsoleContent() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const { authMode, isAdminSession, hasActiveSession } = useAdminAuth();
  const signOut = useGuardedSignOut("/login?tab=admin");
  const rawTab = searchParams.get("tab");
  const activeTab = TABS.find((tab) => tab.id === rawTab)?.id ?? "notebooks";
  const urlNotebookId = searchParams.get("notebookId") ?? undefined;
  const [selectedNotebookId, setSelectedNotebookId] = useState<string | undefined>(undefined);
  const currentNotebookId = selectedNotebookId ?? urlNotebookId;
  const initialDocumentId = searchParams.get("documentId") ?? undefined;
  const rawPage = Number(searchParams.get("page") ?? "1");
  const initialPage = Number.isFinite(rawPage) && rawPage >= 1 ? rawPage : 1;
  const canAccessManage = authMode === "DemoBypass" || (authMode === "Enforced" && isAdminSession);

  useEffect(() => {
    if (authMode !== "Enforced" || isAdminSession) return;
    router.replace(hasActiveSession ? "/" : "/login?tab=admin&next=/manage");
  }, [authMode, hasActiveSession, isAdminSession, router]);

  function selectTab(tabId: ManageTab) {
    if (tabId === activeTab) return;

    const params = new URLSearchParams(searchParams);
    params.set("tab", tabId);
    router.push(`/manage?${params}${window.location.hash}`, { scroll: false });
  }

  function jumpToUploadingNotebook(targetNotebookId: string) {
    setSelectedNotebookId(targetNotebookId);
    const params = new URLSearchParams(searchParams);
    params.set("tab", "notebooks");
    params.set("notebookId", targetNotebookId);
    router.push(`/manage?${params}${window.location.hash}`, { scroll: false });
  }

  if (!canAccessManage) {
    return (
      <div className="flex min-h-dvh flex-col items-center justify-center gap-3 bg-background px-4 text-center text-foreground">
        <p className="text-sm font-medium">
          {authMode === "loading" ? "Verifying management permissions…" : "Admin permissions required for the management console."}
        </p>
        <div className="flex flex-wrap justify-center gap-2">
          <Link href="/" className="dm-button">Return to Workspace</Link>
          {authMode === "Enforced" && !hasActiveSession && (
            <Link href="/login?tab=admin&next=/manage" className="dm-button dm-primary">Admin Sign-In</Link>
          )}
        </div>
      </div>
    );
  }

  return (
    <div className="flex min-h-dvh flex-col bg-background text-foreground lg:h-dvh">
      <header className="shrink-0 bg-ws-rail">
        <div className="flex flex-wrap items-center justify-between gap-2 border-b border-ws-line px-4 py-3 sm:px-6">
          <div className="flex items-center gap-2.5">
            <span className="dm-brand"><Settings2 className="size-4" /></span>
            <h1 className="text-sm font-semibold sm:text-base">DocMind Management</h1>
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <GlobalUploadBadge
              activeNotebookId={activeTab === "notebooks" ? currentNotebookId : undefined}
              buttonClassName="dm-button"
              onSelectNotebook={jumpToUploadingNotebook}
            />
            <Link
              href={currentNotebookId ? `/?notebookId=${encodeURIComponent(currentNotebookId)}` : "/"}
              className="dm-button"
            >
              <ArrowLeft className="h-3.5 w-3.5" />
              Back to Chat
            </Link>
            {isAdminSession ? (
              <button
                type="button"
                onClick={signOut.requestSignOut}
                disabled={signOut.signingOut}
                className="dm-button"
              >
                <LogOut className="h-3.5 w-3.5" />
                {signOut.signingOut ? "Signing out…" : "Sign Out"}
              </button>
            ) : authMode === "Enforced" ? (
              <Link href="/login?tab=admin&next=/manage" className="dm-button dm-primary">
                <LogIn className="h-3.5 w-3.5" />
                Admin Sign-In
              </Link>
            ) : null}
            <AppTourButton surface="manage" className="dm-button" />
          </div>
        </div>

        {signOut.error && (
          <div role="alert" className="flex items-center justify-between gap-2 border-b border-rose-500/40 bg-rose-500/10 px-4 py-2 text-xs text-tone-rose sm:px-6">
            <span>{signOut.error}</span>
            <button type="button" onClick={signOut.clearError} className="underline">Dismiss</button>
          </div>
        )}
        <nav data-tour="manage-tabs" aria-label="Management sections" className="flex flex-wrap items-center gap-x-3 gap-y-0.5 border-b border-ws-line px-4 sm:gap-x-6 sm:px-6">
          {TABS.map((tab) => {
            const Icon = tab.icon;
            const active = activeTab === tab.id;
            const tourAttr = tab.id === "ocr" ? "manage-ocr-tab" : tab.id === "settings" ? "manage-settings-tab" : undefined;
            return (
              <button
                key={tab.id}
                type="button"
                data-tour={tourAttr}
                aria-current={active ? "page" : undefined}
                onClick={() => selectTab(tab.id)}
                className={`inline-flex min-h-10 items-center gap-1.5 border-b-2 px-1 text-xs font-medium sm:px-2 ${
                  active
                    ? "border-indigo-500 text-tone-indigo"
                    : "border-transparent text-ws-muted hover:border-ws-line hover:text-foreground"
                }`}
              >
                <Icon className="h-3.5 w-3.5" />
                {tab.label}
              </button>
            );
          })}
        </nav>
      </header>

      <main className="flex min-h-0 min-w-0 flex-1 flex-col lg:overflow-y-auto">
        {activeTab === "notebooks" && (
          <NotebooksPanel
            initialNotebookId={urlNotebookId}
            onNotebookChange={(nb) => setSelectedNotebookId(nb.id)}
          />
        )}
        {activeTab === "ocr" && <OcrInspectorPanel initialDocumentId={initialDocumentId} initialPage={initialPage} />}
        {activeTab === "notes" && <NotesPanel />}
        {activeTab === "accounts" && <AccountsPanel />}
        {activeTab === "eval" && <EvalPanel />}
        {activeTab === "settings" && <SettingsPanel />}
      </main>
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

export default function ManageConsolePage() {
  return (
    <Suspense fallback={<div className="flex h-screen items-center justify-center bg-background text-xs text-ws-muted">Loading management console...</div>}>
      <ManageConsoleContent />
    </Suspense>
  );
}
