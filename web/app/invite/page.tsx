"use client";

import { useState } from "react";
import { useRouter } from "next/navigation";
import Link from "next/link";
import { ArrowRight, Gauge, KeyRound, Lock, ShieldCheck, Timer } from "lucide-react";

const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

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
    <div className="flex min-h-screen flex-col justify-between bg-zinc-950 text-zinc-100">
      <header className="flex w-full items-center justify-between border-b border-zinc-800 px-6 py-4">
        <Link href="/" className="flex items-center gap-3">
          <div className="flex h-8 w-8 items-center justify-center rounded border border-indigo-500 bg-indigo-500/20 text-indigo-300">
            <ShieldCheck className="h-4 w-4" />
          </div>
          <div className="flex items-center gap-2">
            <span className="text-sm font-semibold">DocMind RAG</span>
            <span className="rounded border border-zinc-700 bg-zinc-900 px-2 py-0.5 text-[11px] font-medium text-zinc-400">
              v2.1
            </span>
          </div>
        </Link>
        <span className="text-xs text-zinc-400">Enterprise Knowledge Base</span>
      </header>

      <main className="flex flex-1 items-center justify-center px-4 py-12">
        <article className="flex w-full max-w-md flex-col gap-6 rounded-xl border border-zinc-800 bg-zinc-900 p-6 shadow-xl">
          <header className="flex flex-col gap-2">
            <div className="flex items-center gap-2">
              <ShieldCheck className="h-5 w-5 text-indigo-400" />
              <h1 className="text-lg font-semibold text-zinc-100">Recruiter Access Gate</h1>
            </div>
            <p className="text-sm text-zinc-400">
              Enter your admin-issued invite token to open an isolated evaluation workspace.
            </p>
          </header>

          {error && (
            <div className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-3 py-2 text-xs text-rose-300">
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
                  placeholder="dm_9f4a...82c1"
                  autoComplete="off"
                  spellCheck={false}
                  className="w-full rounded-lg border border-zinc-700 bg-zinc-950 py-2.5 pl-10 pr-3 font-mono text-sm text-zinc-100 placeholder:text-zinc-600 focus:border-indigo-500 focus:outline-none focus:ring-1 focus:ring-indigo-500"
                />
              </div>
              <span className="text-[11px] text-zinc-500">
                Single-use credential provisioned by your DocMind administrator.
              </span>
            </label>

            <button
              type="submit"
              disabled={isSubmitting || !token.trim()}
              className="inline-flex w-full items-center justify-center gap-2 rounded-lg bg-indigo-600 px-4 py-2.5 text-sm font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
            >
              <span>{isSubmitting ? "Verifying..." : "Redeem Access"}</span>
              <ArrowRight className="h-4 w-4" />
            </button>
          </form>

          <div className="border-t border-zinc-800" />

          <section aria-label="Included recruiter access scope" className="flex flex-col gap-3">
            <h2 className="text-xs font-medium text-zinc-400">What limited recruiter access includes</h2>
            <ul className="flex flex-col gap-3">
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-zinc-700 bg-zinc-800 text-indigo-400">
                  <Lock className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-zinc-200">Isolated workspace</p>
                  <p className="text-xs text-zinc-400">Private sandboxed notebooks pre-loaded with sample engineering docs.</p>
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

      <footer className="flex w-full items-center justify-between border-t border-zinc-800 px-6 py-4 text-[11px] text-zinc-500">
        <span>DocMind RAG v2.1 · Isolated evaluation sandbox</span>
        <span>Need a new token? Contact your workspace admin.</span>
      </footer>
    </div>
  );
}
