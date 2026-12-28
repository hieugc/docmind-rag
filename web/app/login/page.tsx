"use client";

import { Suspense, useEffect, useState } from "react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { AlertCircle, ArrowRight, BookOpen, KeyRound, Lock, Mail, ServerOff, ShieldCheck, Ticket } from "lucide-react";
import {
  type DemoOfflineInfo,
  accessRequestHref,
  extractErrorMessage,
  fetchDemoBackendStatus,
  isDemoOfflineError,
  loginWithAdminKey,
  loginWithPassword,
  PUBLIC_DEMO_EMAIL,
  redeemInviteToken,
  sanitizeNextPath,
  sanitizeUserNextPath,
} from "@/lib/authClient";

type LoginTab = "user" | "admin";

function UnifiedLoginContent() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const rawTab = searchParams.get("tab");
  const allowAdminTab = rawTab === "admin";
  const initialToken = searchParams.get("token") ?? "";
  const nextPath = searchParams.get("next");

  const [activeTab, setActiveTab] = useState<LoginTab>(allowAdminTab ? "admin" : "user");
  const [useInvite, setUseInvite] = useState(Boolean(initialToken));
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [inviteToken, setInviteToken] = useState(initialToken);
  const [adminKey, setAdminKey] = useState("");
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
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

  async function handleUserPasswordLogin(e: React.FormEvent) {
    e.preventDefault();
    if (!email.trim() || !password) return;
    setSubmitting(true);
    setError(null);
    try {
      await loginWithPassword(email.trim(), password);
      router.push(sanitizeUserNextPath(nextPath));
    } catch (err) {
      const offline = isDemoOfflineError(err);
      if (offline.offline) setOfflineInfo(offline);
      setError(extractErrorMessage(err, "Invalid email or password."));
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
      const offline = isDemoOfflineError(err);
      if (offline.offline) setOfflineInfo(offline);
      setError(extractErrorMessage(err, "Invalid, expired, or revoked invite token."));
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
      const offline = isDemoOfflineError(err);
      if (offline.offline) setOfflineInfo(offline);
      setError(extractErrorMessage(err, "Invalid admin key."));
    } finally {
      setSubmitting(false);
    }
  }

  const effectiveTab: LoginTab = allowAdminTab ? activeTab : "user";
  const requestOnly = offlineInfo?.offline && !allowAdminTab;

  return (
    <div className="flex min-h-dvh flex-col justify-between bg-background px-4 py-6 text-foreground">
      <div className="flex flex-1 items-center justify-center">
        <article className="dm-card flex w-full max-w-md flex-col gap-5 p-6 shadow-2xl">
          <header className="flex flex-col gap-2">
            <div className="flex items-center gap-3">
              <span className="dm-brand size-9"><BookOpen className="size-4" /></span>
              <div>
                <h1 className="text-xl font-semibold tracking-tight">{requestOnly ? "DocMind RAG" : "DocMind Sign-In"}</h1>
                <p className="text-xs text-ws-muted">
                  {allowAdminTab
                    ? "Sign in with your provisioned user account or admin key"
                    : requestOnly ? "Private demo · Access by invitation" : "Sign in with your temporary account or invite token"}
                </p>
              </div>
            </div>
          </header>

          {effectiveTab === "user" && (
            <div className="flex flex-col gap-3">
              <p className="text-sm leading-relaxed text-ws-muted">
                Email Hieu to request a private workspace for document search and AI chat.
                He’ll set up your account and reply with sign-in details and a demo time.
              </p>
              <a href={accessRequestHref()} className="dm-button dm-primary h-10 w-full text-sm">
                <Mail className="size-4" /> Request demo access
              </a>
              <p className="text-center text-xs text-ws-muted">
                Opens your email app. You can also write to{" "}
                <a href={accessRequestHref()} className="font-medium text-tone-indigo underline">{PUBLIC_DEMO_EMAIL}</a>.
              </p>
            </div>
          )}

          {offlineInfo?.offline && (
            <div role="status" className="flex items-center gap-2 rounded-md border border-ws-line bg-ws-rail px-3 py-2.5 text-xs text-ws-muted">
              <ServerOff className="size-4 shrink-0" />
              <p>The demo is offline. Already invited? <button type="button" className="font-medium text-tone-indigo underline" onClick={() => window.location.reload()}>Check again</button></p>
            </div>
          )}

          {allowAdminTab && (
            <div
              role="tablist"
              aria-label="Authentication mode"
              className="grid grid-cols-2 gap-1 rounded-md border border-ws-line bg-ws-rail p-1"
            >
              <button
                type="button"
                role="tab"
                aria-selected={effectiveTab === "user"}
                onClick={() => {
                  setActiveTab("user");
                  setError(null);
                }}
                className={`min-h-9 rounded px-3 text-xs font-medium transition-colors ${
                  effectiveTab === "user"
                    ? "border border-ws-line bg-ws-hover text-foreground"
                    : "border border-transparent text-ws-muted hover:text-foreground"
                }`}
              >
                User Sign-In
              </button>
              <button
                type="button"
                role="tab"
                aria-selected={effectiveTab === "admin"}
                onClick={() => {
                  setActiveTab("admin");
                  setError(null);
                }}
                className={`min-h-9 rounded px-3 text-xs font-medium transition-colors ${
                  effectiveTab === "admin"
                    ? "border border-ws-line bg-ws-hover text-foreground"
                    : "border border-transparent text-ws-muted hover:text-foreground"
                }`}
              >
                Admin Sign-In
              </button>
            </div>
          )}

          {error && (
            <div role="alert" className="flex items-start gap-2 rounded-md border border-rose-500/40 bg-rose-500/10 px-3 py-2.5 text-xs text-tone-rose">
              <AlertCircle className="mt-0.5 size-4 shrink-0 text-rose-500" />
              <p className="min-w-0 flex-1 break-words">{error}</p>
            </div>
          )}

          {requestOnly ? null : effectiveTab === "user" ? (
            <section role="tabpanel" aria-label="User Sign-In" className="flex flex-col gap-4">
              {!useInvite ? (
                <form onSubmit={(e) => void handleUserPasswordLogin(e)} className="flex flex-col gap-3.5">
                  <label className="flex flex-col gap-1.5">
                    <span className="text-xs font-medium text-foreground">Email</span>
                    <div className="relative flex items-center">
                      <Mail className="pointer-events-none absolute left-3 size-4 text-ws-muted" />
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
                    <span className="text-xs font-medium text-foreground">Password</span>
                    <div className="relative flex items-center">
                      <Lock className="pointer-events-none absolute left-3 size-4 text-ws-muted" />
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
                    <span className="text-xs font-medium text-foreground">Single-Use Invite Token</span>
                    <div className="relative flex items-center">
                      <KeyRound className="pointer-events-none absolute left-3 size-4 text-ws-muted" />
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

              <div className="flex flex-col gap-2 border-t border-ws-line pt-3">
                <button
                  type="button"
                  onClick={() => {
                    setUseInvite((cur) => !cur);
                    setError(null);
                  }}
                  className="inline-flex items-center justify-center gap-1.5 text-xs font-medium text-tone-indigo hover:opacity-80"
                >
                  <Ticket className="size-3.5" />
                  {useInvite ? "Sign in with Email & Password instead" : "Use Invite Token instead"}
                </button>
              </div>
            </section>
          ) : (
            <section role="tabpanel" aria-label="Admin Sign-In" className="flex flex-col gap-4">
              <form onSubmit={(e) => void handleAdminLogin(e)} className="flex flex-col gap-3.5">
                <label className="flex flex-col gap-1.5">
                  <span className="text-xs font-medium text-foreground">Admin Key</span>
                  <div className="relative flex items-center">
                    <KeyRound className="pointer-events-none absolute left-3 size-4 text-tone-amber" />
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
                  <span className="text-[11px] text-ws-muted">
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

      <footer className="mx-auto flex w-full max-w-4xl flex-wrap items-center justify-between gap-2 border-t border-ws-line pt-4 text-[11px] text-ws-muted">
        <span>DocMind RAG · Provisioned access</span>
        <Link href="/invite" className="text-ws-muted hover:text-foreground">Use an invite token</Link>
      </footer>
    </div>
  );
}

export default function LoginPage() {
  return (
    <Suspense fallback={<div className="flex h-dvh items-center justify-center bg-background text-xs text-ws-muted">Loading sign-in…</div>}>
      <UnifiedLoginContent />
    </Suspense>
  );
}
