"use client";

import { Suspense } from "react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Activity, ArrowLeft, BookOpen, Settings2, StickyNote, Users } from "lucide-react";
import { NotebooksPanel } from "@/components/manage/NotebooksPanel";
import { NotesPanel } from "@/components/manage/NotesPanel";
import { AccountsPanel } from "@/components/manage/AccountsPanel";
import { EvalPanel } from "@/components/manage/EvalPanel";

type ManageTab = "notebooks" | "notes" | "accounts" | "eval";

const TABS: { id: ManageTab; label: string; icon: typeof BookOpen }[] = [
  { id: "notebooks", label: "Notebooks & OCR", icon: BookOpen },
  { id: "notes", label: "Notes", icon: StickyNote },
  { id: "accounts", label: "Recruiter Accounts", icon: Users },
  { id: "eval", label: "Evaluation", icon: Activity },
];

function ManageConsoleContent() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const rawTab = searchParams.get("tab");
  const activeTab = TABS.find((tab) => tab.id === rawTab)?.id ?? "notebooks";

  function selectTab(tabId: ManageTab) {
    if (tabId === activeTab) return;

    const params = new URLSearchParams(searchParams);
    params.set("tab", tabId);
    router.push(`/manage?${params}${window.location.hash}`, { scroll: false });
  }

  return (
    <div className="flex min-h-dvh flex-col bg-zinc-950 text-zinc-100 lg:h-dvh">
      <header className="shrink-0 bg-panel-low">
        <div className="flex flex-wrap items-center justify-between gap-2 border-b border-zinc-800 px-4 py-3 sm:px-6">
          <div className="flex items-center gap-2.5">
            <span className="dm-brand"><Settings2 className="size-4" /></span>
            <h1 className="text-sm font-semibold sm:text-base">DocMind Management</h1>
          </div>
          <Link
            href="/"
            className="dm-button"
          >
            <ArrowLeft className="h-3.5 w-3.5" />
            Back to Chat
          </Link>
        </div>

        <nav aria-label="Management sections" className="flex flex-wrap items-center gap-x-3 gap-y-0.5 border-b border-zinc-800 px-4 sm:gap-x-6 sm:px-6">
          {TABS.map((tab) => {
            const Icon = tab.icon;
            const active = activeTab === tab.id;
            return (
              <button
                key={tab.id}
                type="button"
                aria-current={active ? "page" : undefined}
                onClick={() => selectTab(tab.id)}
                className={`inline-flex min-h-10 items-center gap-1.5 border-b-2 px-1 text-xs font-medium sm:px-2 ${
                  active
                    ? "border-indigo-400 text-indigo-200"
                    : "border-transparent text-zinc-400 hover:border-zinc-700 hover:text-zinc-100"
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
        {activeTab === "notebooks" && <NotebooksPanel />}
        {activeTab === "notes" && <NotesPanel />}
        {activeTab === "accounts" && <AccountsPanel />}
        {activeTab === "eval" && <EvalPanel />}
      </main>
    </div>
  );
}

export default function ManageConsolePage() {
  return (
    <Suspense fallback={<div className="flex h-screen items-center justify-center bg-zinc-950 text-xs text-zinc-400">Loading management console...</div>}>
      <ManageConsoleContent />
    </Suspense>
  );
}
