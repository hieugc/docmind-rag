"use client";

import { Suspense, useEffect, useState } from "react";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { AlertCircle, ArrowRight, BookOpen, KeyRound, Lock, Mail, ServerOff, ShieldCheck, Ticket } from "lucide-react";
import {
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
  const [accessMode, setAccessMode] = useState<"request" | "invite" | "password">(() => {
    if (initialToken) return "invite";
    if (typeof window !== "undefined") {
      const hashToken = new URLSearchParams(window.location.hash.replace(/^#/, "")).get("token");
      if (hashToken) return "invite";
    }
    return allowAdminTab ? "password" : "request";
  });
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [inviteToken, setInviteToken] = useState(() => {
    if (initialToken) return initialToken;
    if (typeof window !== "undefined") {
      return new URLSearchParams(window.location.hash.replace(/^#/, "")).get("token") ?? "";
    }
    return "";
  });
  const [adminKey, setAdminKey] = useState("");
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [availability, setAvailability] = useState<"checking" | "offline" | "online">("checking");
  const [attempt, setAttempt] = useState(0);
  const canSignIn = availability === "online" && !submitting;

  useEffect(() => {
    if (typeof window === "undefined") return;
    const hasHashToken = new URLSearchParams(window.location.hash.replace(/^#/, "")).has("token");
    if (searchParams.has("token") || hasHashToken) {
      const cleaned = new URL(window.location.href);
      cleaned.searchParams.delete("token");
      cleaned.hash = "";
      window.history.replaceState(null, "", cleaned.pathname + cleaned.search);
    }
  }, [searchParams]);

  useEffect(() => {
    const controller = new AbortController();
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]);
    void fetchDemoBackendStatus(signal)
      .then((status) => {
        if (!controller.signal.aborted) setAvailability(status.offline ? "offline" : "online");
      })
      .catch(() => {
        if (!controller.signal.aborted) setAvailability("offline");
      });
    return () => controller.abort();
  }, [attempt]);

  function checkAgain() {
    setError(null);
    setAvailability("checking");
    setAttempt((current) => current + 1);
  }

  function showLoginError(err: unknown, fallback: string) {
    if (isDemoOfflineError(err).offline) {
      setAvailability("offline");
      return;
    }
    setError(extractErrorMessage(err, fallback));
  }

  async function handleUserPasswordLogin(e: React.FormEvent) {
    e.preventDefault();
    if (!canSignIn || !email.trim() || !password) return;
    setSubmitting(true);
    setError(null);
    try {
      await loginWithPassword(email.trim(), password);
      router.push(sanitizeUserNextPath(nextPath));
    } catch (err) {
      showLoginError(err, "Invalid email or password.");
    } finally {
      setSubmitting(false);
    }
  }

  async function handleInviteRedeem(e: React.FormEvent) {
    e.preventDefault();
    if (!canSignIn || !inviteToken.trim()) return;
    setSubmitting(true);
    setError(null);
    try {
      await redeemInviteToken(inviteToken.trim());
      router.push(sanitizeUserNextPath(nextPath));
    } catch (err) {
      showLoginError(err, "Invalid, expired, or revoked invite token.");
    } finally {
      setSubmitting(false);
    }
  }

  async function handleAdminLogin(e: React.FormEvent) {
    e.preventDefault();
    if (!canSignIn || !adminKey.trim()) return;
    setSubmitting(true);
    setError(null);
    try {
      await loginWithAdminKey(adminKey.trim());
      window.location.assign(sanitizeNextPath(nextPath, "/manage"));
    } catch (err) {
      showLoginError(err, "Invalid admin key.");
    } finally {
      setSubmitting(false);
    }
  }

  const effectiveTab: LoginTab = allowAdminTab ? activeTab : "user";
  const requesting = effectiveTab === "user" && accessMode === "request";
  const useInvite = accessMode === "invite";

  return (
    <div className="flex min-h-dvh flex-col justify-between bg-background px-4 py-6 text-foreground">
      <div className="flex flex-1 items-center justify-center">
        <article className="dm-card flex w-full max-w-md flex-col gap-5 p-6 shadow-2xl">
          <header className="flex flex-col gap-2">
            <div className="flex items-center gap-3">
              <span className="dm-brand size-9"><BookOpen className="size-4" /></span>
              <div>
                <h1 className="text-xl font-semibold tracking-tight">{allowAdminTab ? "DocMind Sign-In" : "DocMind RAG"}</h1>
                <p className="text-xs text-ws-muted">
                  {allowAdminTab
                    ? "Sign in with your provisioned user account or admin key"
                    : "Private demo · Access by invitation"}
                </p>
              </div>
            </div>
          </header>

          {!allowAdminTab && (
            <div role="group" aria-label="Demo access" className="grid grid-cols-[3fr_2fr] gap-1 rounded-lg border border-ws-line bg-ws-rail p-1">
              {(["request", "invite"] as const).map((mode) => (
                <button
                  key={mode}
                  type="button"
                  aria-pressed={mode === "request" ? requesting : !requesting}
                  className="min-h-10 rounded-md border border-transparent px-1 text-xs font-medium text-ws-muted hover:text-foreground aria-pressed:border-ws-line aria-pressed:bg-ws-card aria-pressed:text-foreground aria-pressed:shadow-sm sm:text-sm"
                  onClick={() => {
                    setAccessMode(mode);
                    setError(null);
                  }}
                >
                  {mode === "request" ? "Request demo access" : "Invited"}
                </button>
              ))}
            </div>
          )}

          {!allowAdminTab && process.env.NEXT_PUBLIC_API_URL === "" && (
            <Link href="/hoi-dap-tai-lieu" lang="vi" className="dm-button min-h-11 justify-start gap-2 text-sm">
              <BookOpen className="size-4 text-tone-indigo" />
              Hỏi đáp tài liệu
              <ArrowRight className="ml-auto size-4" />
            </Link>
          )}

          {requesting && (
            <div className="flex flex-col gap-3">
              <p className="text-sm leading-relaxed text-ws-muted">
                Email Hieu to request a private workspace for document search and AI chat.
                He’ll set up your account and reply with sign-in details and a demo time.
              </p>
              <a href={accessRequestHref()} className="dm-button dm-primary h-10 w-full text-sm">
                <Mail className="size-4" /> Email Hieu
              </a>
              <p className="text-center text-xs text-ws-muted">
                Opens your email app. You can also write to{" "}
                <a href={accessRequestHref()} className="font-medium text-tone-indigo underline">{PUBLIC_DEMO_EMAIL}</a>.
              </p>
            </div>
          )}

          {(availability !== "online" || attempt > 0) && (
            <div role="status" className="flex items-center gap-2 rounded-md border border-ws-line bg-ws-rail px-3 py-2.5 text-xs text-ws-muted">
              {availability === "online" ? <ShieldCheck className="size-4 shrink-0" /> : <ServerOff className="size-4 shrink-0" />}
              <span className="flex-1">
                {availability === "checking" ? "Checking availability…"
                  : availability === "online" ? "The workspace is online."
                  : attempt > 0 ? "The workspace is still offline." : "The workspace is offline."}
              </span>
              {availability === "offline" && (
                <button type="button" className="min-h-8 font-medium text-tone-indigo underline" onClick={checkAgain}>
                  Check again
                </button>
              )}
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

          {requesting ? null : effectiveTab === "user" ? (
            <section role={allowAdminTab ? "tabpanel" : "region"} aria-label="User Sign-In" className="flex flex-col gap-4">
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
                    disabled={!canSignIn || !email.trim() || !password}
                    className="dm-button dm-primary h-10 w-full justify-center text-sm"
                  >
                    {submitting ? "Signing in…" : "Sign In"}
                    <ArrowRight className="size-4" />
                  </button>
                </form>
              ) : (
                <form onSubmit={(e) => void handleInviteRedeem(e)} className="flex flex-col gap-3.5">
                  <label className="flex flex-col gap-1.5">
                    <span className="text-xs font-medium text-foreground">Invite Token</span>
                    <div className="relative flex items-center">
                      <KeyRound className="pointer-events-none absolute left-3 size-4 text-ws-muted" />
                      <input
                        type="password"
                        required
                        autoComplete="one-time-code"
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
                    disabled={!canSignIn || !inviteToken.trim()}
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
                    setAccessMode(useInvite ? "password" : "invite");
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
                  disabled={!canSignIn || !adminKey.trim()}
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
