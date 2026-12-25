"use client";

import { Suspense, useState } from "react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { AlertCircle, ArrowRight, BookOpen, KeyRound, Lock, Mail, ShieldCheck, Ticket } from "lucide-react";
import { loginWithAdminKey, loginWithPassword, redeemInviteToken, sanitizeNextPath, sanitizeUserNextPath } from "@/lib/authClient";

type LoginTab = "user" | "admin";

function UnifiedLoginContent() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const rawTab = searchParams.get("tab");
  const initialToken = searchParams.get("token") ?? "";
  const nextPath = searchParams.get("next");

  const [activeTab, setActiveTab] = useState<LoginTab>(rawTab === "admin" ? "admin" : "user");
  const [useInvite, setUseInvite] = useState(Boolean(initialToken));
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [inviteToken, setInviteToken] = useState(initialToken);
  const [adminKey, setAdminKey] = useState("");
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function handleUserPasswordLogin(e: React.FormEvent) {
    e.preventDefault();
    if (!email.trim() || !password) return;
    setSubmitting(true);
    setError(null);
    try {
      await loginWithPassword(email.trim(), password);
      router.push(sanitizeUserNextPath(nextPath));
    } catch (err) {
      setError(err instanceof Error ? err.message : (err as { message?: string })?.message ?? "Invalid email or password.");
    } finally {
      setSubmitting(false);
    }
  }

  async function handleInviteRedeem(e: React.FormEvent) {
    e.preventDefault();
    if (!inviteToken.trim()) return;
    setSubmitting(true);
    setError(null);
    try {
      await redeemInviteToken(inviteToken.trim());
      router.push(sanitizeUserNextPath(nextPath));
    } catch (err) {
      setError(err instanceof Error ? err.message : (err as { message?: string })?.message ?? "Invalid, expired, or revoked invite token.");
    } finally {
      setSubmitting(false);
    }
  }

  async function handleAdminLogin(e: React.FormEvent) {
    e.preventDefault();
    if (!adminKey.trim()) return;
    setSubmitting(true);
    setError(null);
    try {
      await loginWithAdminKey(adminKey.trim());
      router.push(sanitizeNextPath(nextPath, "/manage"));
    } catch (err) {
      setError(err instanceof Error ? err.message : (err as { message?: string })?.message ?? "Invalid admin key.");
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <div className="flex min-h-dvh flex-col justify-between bg-zinc-950 px-4 py-6 text-zinc-100">
      <div className="flex flex-1 items-center justify-center">
        <article className="dm-card flex w-full max-w-md flex-col gap-5 p-6 shadow-2xl">
          <header className="flex flex-col gap-2">
            <div className="flex items-center gap-3">
              <span className="dm-brand size-9"><BookOpen className="size-4" /></span>
              <div>
                <h1 className="text-xl font-semibold tracking-tight">DocMind Sign-In</h1>
                <p className="text-xs text-zinc-400">Sign in with your provisioned account or admin key</p>
              </div>
            </div>
          </header>

          <div
            role="tablist"
            aria-label="Authentication mode"
            className="grid grid-cols-2 gap-1 rounded-md border border-zinc-800 bg-panel-low p-1"
          >
            <button
              type="button"
              role="tab"
              aria-selected={activeTab === "user"}
              onClick={() => {
                setActiveTab("user");
                setError(null);
              }}
              className={`min-h-9 rounded px-3 text-xs font-medium transition-colors ${
                activeTab === "user"
                  ? "border border-zinc-700 bg-panel-high text-zinc-100"
                  : "border border-transparent text-zinc-400 hover:text-zinc-200"
              }`}
            >
              User Sign-In
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={activeTab === "admin"}
              onClick={() => {
                setActiveTab("admin");
                setError(null);
              }}
              className={`min-h-9 rounded px-3 text-xs font-medium transition-colors ${
                activeTab === "admin"
                  ? "border border-zinc-700 bg-panel-high text-zinc-100"
                  : "border border-transparent text-zinc-400 hover:text-zinc-200"
              }`}
            >
              Admin Sign-In
            </button>
          </div>

          {error && (
            <div role="alert" className="flex items-start gap-2 rounded-md border border-rose-500/40 bg-rose-500/10 px-3 py-2.5 text-xs text-rose-200">
              <AlertCircle className="mt-0.5 size-4 shrink-0 text-rose-400" />
              <p className="min-w-0 flex-1 break-words">{error}</p>
            </div>
          )}

          {activeTab === "user" ? (
            <section role="tabpanel" aria-label="User Sign-In" className="flex flex-col gap-4">
              {!useInvite ? (
                <form onSubmit={(e) => void handleUserPasswordLogin(e)} className="flex flex-col gap-3.5">
                  <label className="flex flex-col gap-1.5">
                    <span className="text-xs font-medium text-zinc-300">Email</span>
                    <div className="relative flex items-center">
                      <Mail className="pointer-events-none absolute left-3 size-4 text-zinc-500" />
                      <input
                        type="email"
                        required
                        autoComplete="email"
                        value={email}
                        onChange={(e) => setEmail(e.target.value)}
                        placeholder="user@company.com"
                        className="dm-field w-full pl-9"
                      />
                    </div>
                  </label>

                  <label className="flex flex-col gap-1.5">
                    <span className="text-xs font-medium text-zinc-300">Password</span>
                    <div className="relative flex items-center">
                      <Lock className="pointer-events-none absolute left-3 size-4 text-zinc-500" />
                      <input
                        type="password"
                        required
                        autoComplete="current-password"
                        value={password}
                        onChange={(e) => setPassword(e.target.value)}
                        placeholder="Enter password"
                        className="dm-field w-full pl-9"
                      />
                    </div>
                  </label>

                  <button
                    type="submit"
                    disabled={submitting || !email.trim() || !password}
                    className="dm-button dm-primary h-10 w-full justify-center text-sm"
                  >
                    {submitting ? "Signing in…" : "Sign In"}
                    <ArrowRight className="size-4" />
                  </button>
                </form>
              ) : (
                <form onSubmit={(e) => void handleInviteRedeem(e)} className="flex flex-col gap-3.5">
                  <label className="flex flex-col gap-1.5">
                    <span className="text-xs font-medium text-zinc-300">Single-Use Invite Token</span>
                    <div className="relative flex items-center">
                      <KeyRound className="pointer-events-none absolute left-3 size-4 text-zinc-500" />
                      <input
                        type="text"
                        required
                        autoComplete="off"
                        spellCheck={false}
                        value={inviteToken}
                        onChange={(e) => setInviteToken(e.target.value)}
                        placeholder="dm_..."
                        className="dm-field w-full pl-9 font-mono text-xs"
                      />
                    </div>
                  </label>

                  <button
                    type="submit"
                    disabled={submitting || !inviteToken.trim()}
                    className="dm-button dm-primary h-10 w-full justify-center text-sm"
                  >
                    {submitting ? "Verifying…" : "Redeem Access"}
                    <ShieldCheck className="size-4" />
                  </button>
                </form>
              )}

              <div className="flex flex-col gap-2 border-t border-zinc-800 pt-3">
                <button
                  type="button"
                  onClick={() => {
                    setUseInvite((cur) => !cur);
                    setError(null);
                  }}
                  className="inline-flex items-center justify-center gap-1.5 text-xs font-medium text-indigo-400 hover:text-indigo-300"
                >
                  <Ticket className="size-3.5" />
                  {useInvite ? "Sign in with Email & Password instead" : "Use Invite Token instead"}
                </button>
                <p className="text-center text-[11px] text-zinc-500">
                  Accounts are provisioned by an administrator. Self-signup is disabled.
                </p>
              </div>
            </section>
          ) : (
            <section role="tabpanel" aria-label="Admin Sign-In" className="flex flex-col gap-4">
              <form onSubmit={(e) => void handleAdminLogin(e)} className="flex flex-col gap-3.5">
                <label className="flex flex-col gap-1.5">
                  <span className="text-xs font-medium text-zinc-300">Admin Key</span>
                  <div className="relative flex items-center">
                    <KeyRound className="pointer-events-none absolute left-3 size-4 text-amber-400" />
                    <input
                      type="password"
                      required
                      autoComplete="current-password"
                      value={adminKey}
                      onChange={(e) => setAdminKey(e.target.value)}
                      placeholder="Enter Admin Key"
                      className="dm-field w-full pl-9 font-mono text-xs"
                    />
                  </div>
                  <span className="text-[11px] text-zinc-500">
                    Issues a signed HttpOnly session cookie for /manage, OCR Inspector, Settings &amp; Accounts.
                  </span>
                </label>

                <button
                  type="submit"
                  disabled={submitting || !adminKey.trim()}
                  className="dm-button dm-primary h-10 w-full justify-center text-sm"
                >
                  {submitting ? "Verifying Admin Key…" : "Sign In as Admin"}
                  <ArrowRight className="size-4" />
                </button>
              </form>
            </section>
          )}
        </article>
      </div>

      <footer className="mx-auto flex w-full max-w-4xl flex-wrap items-center justify-between gap-2 border-t border-zinc-900 pt-4 text-[11px] text-zinc-500">
        <span>DocMind RAG · Provisioned access &amp; admin console</span>
        <Link href="/" className="text-zinc-400 hover:text-zinc-200">Return to Workspace</Link>
      </footer>
    </div>
  );
}

export default function LoginPage() {
  return (
    <Suspense fallback={<div className="flex h-dvh items-center justify-center bg-zinc-950 text-xs text-zinc-400">Loading sign-in…</div>}>
      <UnifiedLoginContent />
    </Suspense>
  );
}
