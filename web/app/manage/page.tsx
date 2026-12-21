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
    <div className="flex h-screen flex-col bg-zinc-950 text-zinc-100">
      <header className="flex items-center justify-between border-b border-zinc-800 bg-zinc-900/70 px-6 py-3">
        <div className="flex items-center gap-4">
          <Link
            href="/"
            className="inline-flex items-center gap-1.5 rounded-lg border border-zinc-700 bg-zinc-800/70 px-3 py-1.5 text-xs font-medium text-zinc-200 transition hover:bg-zinc-800"
          >
            <ArrowLeft className="h-3.5 w-3.5" />
            Back to Chat
          </Link>
          <div className="flex items-center gap-2">
            <Settings2 className="h-4 w-4 text-indigo-400" />
            <span className="text-sm font-semibold">DocMind Management</span>
          </div>
        </div>

        <nav aria-label="Management sections" className="flex items-center gap-1">
          {TABS.map((tab) => {
            const Icon = tab.icon;
            const active = activeTab === tab.id;
            return (
              <button
                key={tab.id}
                type="button"
                aria-current={active ? "page" : undefined}
                onClick={() => selectTab(tab.id)}
                className={`inline-flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-medium transition ${
                  active
                    ? "bg-indigo-600/20 text-indigo-300 ring-1 ring-indigo-500/40"
                    : "text-zinc-400 hover:bg-zinc-800/70 hover:text-zinc-200"
                }`}
              >
                <Icon className="h-3.5 w-3.5" />
                {tab.label}
              </button>
            );
          })}
        </nav>
      </header>

      <main className="flex flex-1 flex-col overflow-y-auto">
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
