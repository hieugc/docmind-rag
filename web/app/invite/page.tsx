"use client";

import { useState } from "react";
import { useRouter } from "next/navigation";
import Link from "next/link";
import { ArrowRight, Gauge, KeyRound, Lock, ShieldCheck, Timer } from "lucide-react";

import { API_URL } from "@/lib/apiOrigin.mjs";

export default function RecruiterInvitePage() {
  const router = useRouter();
  const [token, setToken] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);

  const handleRedeem = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!token.trim()) return;
    setError(null);
    setIsSubmitting(true);
    try {
      const res = await fetch(`${API_URL}/api/auth/redeem`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        credentials: "include",
        body: JSON.stringify({ inviteToken: token.trim() }),
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        throw new Error(body.error ?? "Invalid or expired invite token.");
      }
      router.push("/");
    } catch (err) {
      setError(err instanceof Error ? err.message : "Failed to redeem invite token.");
    } finally {
      setIsSubmitting(false);
    }
  };

  return (
    <div className="flex min-h-dvh flex-col bg-zinc-950 text-zinc-100">
      <header className="flex w-full flex-wrap items-center justify-between gap-2 border-b border-zinc-800 bg-panel-low px-4 py-3 sm:px-6">
        <Link href="/" className="flex items-center gap-3">
          <span className="dm-brand">
            <ShieldCheck className="h-4 w-4" />
          </span>
          <div className="flex items-center gap-2">
            <span className="text-sm font-semibold">DocMind RAG</span>
            <span className="rounded border border-zinc-700 bg-zinc-900 px-2 py-0.5 text-[11px] font-medium text-zinc-400">
              v2.1
            </span>
          </div>
        </Link>
        <span className="text-xs text-zinc-400">Enterprise Knowledge Base</span>
      </header>

      <main className="flex flex-1 items-center justify-center px-4 py-9 sm:py-14">
        <article className="dm-card flex w-full max-w-[28rem] flex-col gap-5 p-5 shadow-xl shadow-black/30 sm:p-7">
          <header className="flex flex-col gap-2">
            <div className="flex items-center gap-2.5">
              <ShieldCheck className="h-5 w-5 text-indigo-400" />
              <h1 className="text-xl font-semibold tracking-tight">Recruiter Access Gate</h1>
            </div>
            <p className="text-sm text-zinc-400">
              Enter your admin-issued invite token to open an isolated evaluation workspace.
            </p>
          </header>

          {error && (
            <div role="alert" className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-3 py-2 text-xs text-rose-300">
              {error}
            </div>
          )}

          <form onSubmit={(e) => void handleRedeem(e)} className="flex flex-col gap-4">
            <label className="flex flex-col gap-1.5">
              <span className="text-xs font-medium text-zinc-200">Admin-issued Invite Token</span>
              <div className="relative flex items-center">
                <KeyRound className="pointer-events-none absolute left-3 h-4 w-4 text-zinc-500" />
                <input
                  type="text"
                  value={token}
                  onChange={(e) => setToken(e.target.value)}
                  placeholder="Paste your invite token"
                  autoComplete="off"
                  spellCheck={false}
                  className="dm-field w-full py-2.5 pl-10 font-mono"
                />
              </div>
              <span className="text-[11px] text-zinc-500">
                Single-use credential provisioned by your DocMind administrator.
              </span>
            </label>

            <button
              type="submit"
              disabled={isSubmitting || !token.trim()}
              className="dm-button dm-primary w-full py-2.5 text-sm"
            >
              <span>{isSubmitting ? "Verifying..." : "Redeem Access"}</span>
              <ArrowRight className="h-4 w-4" />
            </button>
          </form>

          <section aria-label="Included recruiter access scope" className="flex flex-col gap-3 border-t border-zinc-700/70 pt-4">
            <h2 className="text-xs font-medium text-zinc-400">What limited recruiter access includes</h2>
            <ul className="flex flex-col gap-3">
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-zinc-700 bg-zinc-800 text-indigo-400">
                  <Lock className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-zinc-200">Isolated workspace</p>
                  <p className="text-xs text-zinc-400">Private notebooks with access scoped to your invite.</p>
                </div>
              </li>
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-zinc-700 bg-zinc-800 text-indigo-400">
                  <Gauge className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-zinc-200">Daily request quota</p>
                  <p className="text-xs text-zinc-400">Capped grounded RAG queries &amp; uploads per 24-hour window.</p>
                </div>
              </li>
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-zinc-700 bg-zinc-800 text-indigo-400">
                  <Timer className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-zinc-200">Expiration timer</p>
                  <p className="text-xs text-zinc-400">Time-boxed evaluation TTL with automatic session revocation.</p>
                </div>
              </li>
            </ul>
          </section>
        </article>
      </main>

      <footer className="flex w-full flex-wrap items-center justify-center gap-3 border-t border-zinc-800 px-4 py-4 text-center text-xs text-zinc-400">
        <span>Need a new token? Contact your workspace admin.</span>
        <Link href="/login" className="text-indigo-400 underline hover:text-indigo-300">Sign in with Email &amp; Password or Admin Key</Link>
      </footer>
    </div>
  );
}
