"use client";

import { useEffect, useState } from "react";
import { useRouter } from "next/navigation";
import Link from "next/link";
import { ArrowRight, Gauge, KeyRound, Lock, ServerOff, ShieldCheck, Timer } from "lucide-react";
import {
  type DemoOfflineInfo,
  extractErrorMessage,
  fetchDemoBackendStatus,
  isDemoOfflineError,
  PUBLIC_DEMO_EMAIL,
  redeemInviteToken,
} from "@/lib/authClient";

export default function RecruiterInvitePage() {
  const router = useRouter();
  const [token, setToken] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [offlineInfo, setOfflineInfo] = useState<DemoOfflineInfo | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    void fetchDemoBackendStatus(controller.signal)
      .then((status) => {
        if (!controller.signal.aborted) {
          setOfflineInfo(status.offline ? status : null);
        }
      })
      .catch(() => {});
    return () => controller.abort();
  }, []);

  const handleRedeem = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!token.trim()) return;
    setError(null);
    setIsSubmitting(true);
    try {
      await redeemInviteToken(token.trim());
      router.push("/");
    } catch (err) {
      const offline = isDemoOfflineError(err);
      if (offline.offline) setOfflineInfo(offline);
      setError(extractErrorMessage(err, "Invalid, expired, or revoked invite token."));
    } finally {
      setIsSubmitting(false);
    }
  };

  const contactEmail = offlineInfo?.contactEmail ?? PUBLIC_DEMO_EMAIL;

  return (
    <div className="flex min-h-dvh flex-col bg-background text-foreground">
      <header className="flex w-full flex-wrap items-center justify-between gap-2 border-b border-ws-line bg-ws-rail px-4 py-3 sm:px-6">
        <Link href="/" className="flex items-center gap-3">
          <span className="dm-brand">
            <ShieldCheck className="h-4 w-4" />
          </span>
          <div className="flex items-center gap-2">
            <span className="text-sm font-semibold">DocMind RAG</span>
            <span className="rounded border border-ws-line bg-ws-hover px-2 py-0.5 text-[11px] font-medium text-ws-muted">
              v3.1
            </span>
          </div>
        </Link>
        <span className="text-xs text-ws-muted">Enterprise Knowledge Base</span>
      </header>

      <main className="flex flex-1 items-center justify-center px-4 py-9 sm:py-14">
        <article className="dm-card flex w-full max-w-[28rem] flex-col gap-5 p-5 shadow-xl sm:p-7">
          <header className="flex flex-col gap-2">
            <div className="flex items-center gap-2.5">
              <ShieldCheck className="h-5 w-5 text-tone-indigo" />
              <h1 className="text-xl font-semibold tracking-tight">Recruiter Access Gate</h1>
            </div>
            <p className="text-sm text-ws-muted">
              Enter your admin-issued invite token to open an isolated evaluation workspace.
            </p>
          </header>

          {offlineInfo?.offline && (
            <div role="status" className="flex items-start gap-2 rounded-lg border border-amber-500/40 bg-amber-500/10 px-3 py-2.5 text-xs text-tone-amber">
              <ServerOff className="mt-0.5 h-4 w-4 shrink-0 text-amber-500" />
              <span className="min-w-0 flex-1 break-words">
                Live AI Backend Offline — Request Access by Email{" "}
                <a href={`mailto:${contactEmail}?subject=${encodeURIComponent("DocMind RAG Live Demo Request")}`} className="font-medium underline">
                  {contactEmail}
                </a>{" "}
                before redeeming your token.
              </span>
            </div>
          )}

          {error && (
            <div role="alert" className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-3 py-2 text-xs text-tone-rose">
              {error}
            </div>
          )}

          <form onSubmit={(e) => void handleRedeem(e)} className="flex flex-col gap-4">
            <label className="flex flex-col gap-1.5">
              <span className="text-xs font-medium text-foreground">Admin-issued Invite Token</span>
              <div className="relative flex items-center">
                <KeyRound className="pointer-events-none absolute left-3 h-4 w-4 text-ws-muted" />
                <input
                  type="password"
                  value={token}
                  onChange={(e) => setToken(e.target.value)}
                  placeholder="Paste your invite token"
                  autoComplete="off"
                  spellCheck={false}
                  className="dm-field w-full py-2.5 pl-10 font-mono"
                />
              </div>
              <span className="text-[11px] text-ws-muted">
                Time-limited invite credential provisioned by your DocMind administrator.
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

          <section aria-label="Included recruiter access scope" className="flex flex-col gap-3 border-t border-ws-line pt-4">
            <h2 className="text-xs font-medium text-ws-muted">What limited recruiter access includes</h2>
            <ul className="flex flex-col gap-3">
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-ws-line bg-ws-hover text-tone-indigo">
                  <Lock className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-foreground">Isolated workspace</p>
                  <p className="text-xs text-ws-muted">Private notebooks with access scoped to your invite.</p>
                </div>
              </li>
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-ws-line bg-ws-hover text-tone-indigo">
                  <Gauge className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-foreground">Daily request quota</p>
                  <p className="text-xs text-ws-muted">Capped grounded RAG queries &amp; uploads per 24-hour window.</p>
                </div>
              </li>
              <li className="flex items-start gap-3">
                <div className="flex h-7 w-7 shrink-0 items-center justify-center rounded border border-ws-line bg-ws-hover text-tone-indigo">
                  <Timer className="h-3.5 w-3.5" />
                </div>
                <div>
                  <p className="text-xs font-medium text-foreground">Expiration timer</p>
                  <p className="text-xs text-ws-muted">Time-boxed evaluation TTL with automatic session revocation.</p>
                </div>
              </li>
            </ul>
          </section>
        </article>
      </main>

      <footer className="flex w-full flex-wrap items-center justify-center gap-3 border-t border-ws-line px-4 py-4 text-center text-xs text-ws-muted">
        <span>
          Need a temporary token? Email{" "}
          <a href={`mailto:${contactEmail}?subject=${encodeURIComponent("DocMind RAG Invite Request")}`} className="text-tone-indigo underline hover:opacity-80">
            {contactEmail}
          </a>.
        </span>
        <Link href="/login" className="text-tone-indigo underline hover:opacity-80">Sign in with Email &amp; Password</Link>
      </footer>
    </div>
  );
}
