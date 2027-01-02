"use client";

import Link from "next/link";
import { useCallback, useEffect, useRef, useState } from "react";
import { Ban, CheckCircle2, Clock, Copy, RotateCcw, ShieldAlert, Trash2, UserPlus } from "lucide-react";
import { useAdminAuth } from "@/lib/useAdminAuth";
import { summarizeAccountTelemetry, summarizeOcrPageLimits, type UpdateAccountPatch } from "./accountUsage";
import {
  fetchAdminSettings,
  listProvisionedAccounts,
  patchProvisionedAccount,
  provisionAccount,
  purgeAccountData,
  type AdminProvisionedAccount,
} from "./ocr-inspector/adminApi";

function parseOptionalPositiveInt(raw: string): number | null {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const parsed = Number(trimmed);
  return Number.isFinite(parsed) && parsed >= 1 ? Math.floor(parsed) : null;
}

export function AccountsPanel() {
  const { isDemoBypass, isAdminSession } = useAdminAuth();
  const [accounts, setAccounts] = useState<AdminProvisionedAccount[]>([]);
  const [systemMaxPagesPerFile, setSystemMaxPagesPerFile] = useState<number | null>(null);
  const [systemMaxPagesPerDay, setSystemMaxPagesPerDay] = useState<number | null>(null);
  const [label, setLabel] = useState("");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [maxNotebooks, setMaxNotebooks] = useState(3);
  const [maxDocuments, setMaxDocuments] = useState(5);
  const [maxOcrPagesPerFile, setMaxOcrPagesPerFile] = useState("");
  const [maxOcrPagesPerDay, setMaxOcrPagesPerDay] = useState("");
  const [maxTotalOcrPages, setMaxTotalOcrPages] = useState(100);
  const [maxRequestsPerDay, setMaxRequestsPerDay] = useState(50);
  const [ttlHours, setTtlHours] = useState(48);
  const [seedSampleDocs, setSeedSampleDocs] = useState(true);
  const [lastToken, setLastToken] = useState<string | null>(null);
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [purgingId, setPurgingId] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const [nowMs, setNowMs] = useState(0);
  const copyTimerRef = useRef<number | undefined>(undefined);

  const loadAccounts = useCallback(async (signal?: AbortSignal) => {
    try {
      const [data, settings] = await Promise.all([
        listProvisionedAccounts(signal),
        fetchAdminSettings(signal).catch(() => null),
      ]);
      if (signal?.aborted) return;
      setAccounts(data);
      const sysPerFile = settings?.settings.maxOcrPagesPerFile ?? data[0]?.systemMaxOcrPagesPerFile ?? null;
      const sysPerDay = settings?.settings.maxOcrPagesPerDay ?? data[0]?.systemMaxOcrPagesPerDay ?? null;
      setSystemMaxPagesPerFile(sysPerFile);
      setSystemMaxPagesPerDay(sysPerDay);
      setNowMs(Date.now());
      setError(null);
    } catch (e) {
      if (!signal?.aborted) {
        setError(e instanceof Error ? e.message : "Failed to load accounts");
      }
    }
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void Promise.all([
      listProvisionedAccounts(controller.signal),
      fetchAdminSettings(controller.signal).catch(() => null),
    ])
      .then(([data, settings]) => {
        if (controller.signal.aborted) return;
        setAccounts(data);
        setSystemMaxPagesPerFile(settings?.settings.maxOcrPagesPerFile ?? data[0]?.systemMaxOcrPagesPerFile ?? null);
        setSystemMaxPagesPerDay(settings?.settings.maxOcrPagesPerDay ?? data[0]?.systemMaxOcrPagesPerDay ?? null);
        setNowMs(Date.now());
        setError(null);
      })
      .catch((e: unknown) => {
        if (!controller.signal.aborted) {
          setError(e instanceof Error ? e.message : "Failed to load accounts");
        }
      });
    return () => {
      controller.abort();
      window.clearTimeout(copyTimerRef.current);
    };
  }, []);

  const handleProvision = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!label.trim()) return;
    setIsLoading(true);
    setError(null);
    try {
      const body = await provisionAccount({
        label: label.trim(),
        email: email.trim() || null,
        password: password || null,
        maxNotebooks,
        maxDocuments,
        maxRequestsPerDay,
        ttlHours,
        seedSampleDocs,
        maxOcrPagesPerFile: parseOptionalPositiveInt(maxOcrPagesPerFile),
        maxOcrPagesPerDay: parseOptionalPositiveInt(maxOcrPagesPerDay),
        maxTotalOcrPages,
      });
      setLastToken(body.inviteToken);
      setLabel("");
      setEmail("");
      setPassword("");
      await loadAccounts();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Provisioning failed");
    } finally {
      setIsLoading(false);
    }
  };

  const handleUpdateAccount = async (id: string, patch: UpdateAccountPatch) => {
    setError(null);
    setNotice(null);
    try {
      await patchProvisionedAccount(id, patch);
      await loadAccounts();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to update account");
    }
  };

  const handlePurgeAccountData = async (account: AdminProvisionedAccount) => {
    if (!window.confirm(
      `Permanently delete all notebooks, documents, vectors, chats, notes, Studio artifacts and uploaded files for ${account.label} (${account.email ?? account.id})? This cannot be undone. The account and usage totals will remain.`,
    )) return;
    setError(null);
    setNotice(null);
    setPurgingId(account.id);
    try {
      const result = await purgeAccountData(account.id);
      setNotice(
        `Purged workspace data for ${account.label}: ${result.deletedDocuments} docs, ${result.deletedNotebooks} notebooks, ${result.deletedSessions} sessions.`,
      );
      await loadAccounts();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to purge account data");
    } finally {
      setPurgingId(null);
    }
  };

  const copyText = async (text: string, id: string) => {
    try {
      await navigator.clipboard.writeText(text);
      setCopiedId(id);
      window.clearTimeout(copyTimerRef.current);
      copyTimerRef.current = window.setTimeout(() => setCopiedId(null), 1500);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Clipboard access denied.");
    }
  };

  return (
    <div className="mx-auto flex w-full min-w-0 max-w-7xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Provisioned Accounts &amp; Quotas</h2>
          <p className="mt-1 text-sm text-ws-muted">Issue recruiter invites and monitor daily requests.</p>
        </div>
        <div className="flex max-w-full flex-wrap items-center gap-2">
          {isDemoBypass || isAdminSession ? (
            <span className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/35 bg-emerald-500/10 px-2.5 py-1 text-[11px] text-tone-emerald">
              <span className="size-1.5 rounded-full bg-emerald-500" />
              {isAdminSession ? "Admin session active" : "DemoBypass active"}
            </span>
          ) : (
            <Link href="/login?tab=admin&next=%2Fmanage%3Ftab%3Daccounts" className="dm-button">
              Admin Login
            </Link>
          )}
          <button
            type="button"
            onClick={() => void loadAccounts()}
            className="dm-button"
          >
            Refresh
          </button>
        </div>
      </div>

      {error && (
        <div role="alert" className="rounded-lg border border-rose-500/35 bg-rose-500/10 px-4 py-2.5 text-xs text-tone-rose">
          {error}
        </div>
      )}

      {notice && (
        <div role="status" className="rounded-lg border border-emerald-500/35 bg-emerald-500/10 px-4 py-2.5 text-xs text-tone-emerald">
          {notice}
        </div>
      )}

      {lastToken && (
        <div role="status" className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-emerald-500/35 bg-emerald-500/10 px-4 py-3 text-xs text-tone-emerald">
          <div className="min-w-0">
            <p className="font-semibold">Recruiter invite token created (copy now — shown once):</p>
            <p className="mt-1 break-all font-mono text-sm text-foreground">{lastToken}</p>
          </div>
          <button
            type="button"
            onClick={() => void copyText(lastToken, "new-token")}
            className="dm-button border-emerald-500/35 bg-emerald-500/10 text-tone-emerald"
          >
            <Copy className="h-3.5 w-3.5" />
            {copiedId === "new-token" ? "Copied!" : "Copy Token"}
          </button>
        </div>
      )}

      <section className="dm-card p-4 sm:p-5">
        <div className="mb-4 flex items-center justify-between border-b border-ws-line pb-3">
          <div>
            <h3 className="text-sm font-semibold">Provision Recruiter Account</h3>
            <p className="text-xs text-ws-muted">Generate a time-boxed invite token with isolated workspace quotas.</p>
          </div>
        </div>

        <form onSubmit={(e) => void handleProvision(e)} className="grid grid-cols-2 items-end gap-3 sm:gap-4 xl:grid-cols-12">
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-foreground">Label</span>
            <input
              type="text"
              value={label}
              onChange={(e) => setLabel(e.target.value)}
              placeholder="Recruiter or hiring team"
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-foreground">Max Notebooks</span>
            <input
              type="number"
              min={1}
              value={maxNotebooks}
              onChange={(e) => setMaxNotebooks(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-foreground">Max Docs</span>
            <input
              type="number"
              min={1}
              value={maxDocuments}
              onChange={(e) => setMaxDocuments(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-foreground">Daily Quota</span>
            <input
              type="number"
              min={1}
              value={maxRequestsPerDay}
              onChange={(e) => setMaxRequestsPerDay(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-foreground">TTL Hours</span>
            <input
              type="number"
              min={1}
              value={ttlHours}
              onChange={(e) => setTtlHours(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-foreground">
              Max Pages/File <span className="text-ws-muted">(optional override; system {systemMaxPagesPerFile ?? "default"}p)</span>
            </span>
            <input
              type="number"
              min={1}
              value={maxOcrPagesPerFile}
              onChange={(e) => setMaxOcrPagesPerFile(e.target.value)}
              placeholder={systemMaxPagesPerFile != null ? `Inherit system (${systemMaxPagesPerFile}p)` : "Inherit system cap"}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-foreground">
              Daily OCR Pages <span className="text-ws-muted">(system {systemMaxPagesPerDay ?? "default"}p)</span>
            </span>
            <input
              type="number"
              min={1}
              value={maxOcrPagesPerDay}
              onChange={(e) => setMaxOcrPagesPerDay(e.target.value)}
              placeholder={systemMaxPagesPerDay != null ? `Inherit system (${systemMaxPagesPerDay}p)` : "Inherit system cap"}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-foreground">Max Total OCR Pages</span>
            <input
              type="number"
              min={1}
              value={maxTotalOcrPages}
              onChange={(e) => setMaxTotalOcrPages(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-6">
            <span className="text-xs font-medium text-foreground">Email <span className="text-ws-muted">(optional, for User password login)</span></span>
            <input
              type="email"
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              placeholder="user@company.com"
              className="dm-field"
            />
          </label>
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-6">
            <span className="text-xs font-medium text-foreground">Password <span className="text-ws-muted">(optional, min 8 chars)</span></span>
            <input
              type="password"
              value={password}
              minLength={8}
              autoComplete="new-password"
              onChange={(e) => setPassword(e.target.value)}
              placeholder="Min 8 characters"
              className="dm-field"
            />
          </label>

          <div className="col-span-full flex flex-wrap items-center justify-between gap-3 border-t border-ws-line pt-4">
            <label className="flex cursor-pointer items-center gap-2.5 text-xs text-foreground">
              <input
                type="checkbox"
                checked={seedSampleDocs}
                onChange={(e) => setSeedSampleDocs(e.target.checked)}
                className="h-4 w-4 accent-indigo-500"
              />
              <span>Seed Sample Docs into isolated recruiter notebook</span>
            </label>

            <button
              type="submit"
              disabled={isLoading || !label.trim()}
              className="dm-button dm-primary"
            >
              <UserPlus className="h-4 w-4" />
              Provision Account
            </button>
          </div>
        </form>
      </section>

      <section className="dm-card min-w-0">
        <div className="flex flex-wrap items-center justify-between gap-2 border-b border-ws-line px-4 py-3">
          <h3 className="text-sm font-semibold">Provisioned Recruiter Accounts</h3>
          <span className="text-xs text-ws-muted tabular-nums">{accounts.length} {accounts.length === 1 ? "account" : "accounts"}</span>
        </div>
        <div className="overflow-x-auto" tabIndex={0} role="region" aria-label="Recruiter accounts table">
          <table className="w-full min-w-[54rem] border-collapse text-left text-xs">
            <thead className="border-b border-ws-line bg-ws-rail text-ws-muted">
              <tr>
                <th className="px-4 py-3 font-medium">Account Label</th>
                <th className="px-4 py-3 font-medium">Status</th>
                <th className="px-4 py-3 font-medium">Scope Limits</th>
                <th className="px-4 py-3 font-medium">Daily Usage</th>
                <th className="px-4 py-3 font-medium">Expires</th>
                <th className="px-4 py-3 text-right font-medium">Actions</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-ws-line">
              {accounts.map((a) => {
                const summary = summarizeAccountTelemetry(a, nowMs);
                const pct = summary.reqPct;
                return (
                  <tr key={a.id} className="hover:bg-ws-hover">
                    <td className="px-4 py-3">
                      <p className="font-medium text-foreground">{a.label}</p>
                      <div className="mt-0.5 flex flex-wrap items-center gap-1.5">
                        <span className="font-mono text-[11px] text-ws-muted">
                          {a.email ? `${a.email} · ` : ""}{a.tenantId.slice(0, 8)}...
                        </span>
                        <span className={`rounded px-1.5 py-0.5 text-[10px] font-medium ${a.hasPassword ? "border border-indigo-500/40 bg-indigo-500/15 text-tone-indigo" : "border border-ws-line bg-ws-hover text-ws-muted"}`}>
                          {a.hasPassword ? "Password set" : "Invite only"}
                        </span>
                      </div>
                    </td>
                    <td className="px-4 py-3">
                      {summary.statusKind === "disabled" ? (
                        <span className="inline-flex items-center gap-1 rounded bg-rose-500/10 px-2 py-0.5 text-[11px] text-tone-rose">
                          <ShieldAlert className="h-3 w-3" /> Disabled
                        </span>
                      ) : summary.statusKind === "expired" ? (
                        <span className="inline-flex items-center gap-1 rounded bg-ws-hover px-2 py-0.5 text-[11px] text-ws-muted">
                          <Clock className="h-3 w-3" /> Expired
                        </span>
                      ) : (
                        <span className="inline-flex items-center gap-1 rounded bg-emerald-500/10 px-2 py-0.5 text-[11px] text-tone-emerald">
                          <CheckCircle2 className="h-3 w-3" /> Active
                        </span>
                      )}
                    </td>
                    <td className="px-4 py-3 text-foreground tabular-nums">
                      <div>{a.maxNotebooks} notebooks · {a.maxDocuments} docs</div>
                      {(() => {
                        const caps = summarizeOcrPageLimits({
                          maxOcrPagesPerFile: a.maxOcrPagesPerFile,
                          systemMaxOcrPagesPerFile: a.systemMaxOcrPagesPerFile ?? systemMaxPagesPerFile,
                          effectiveMaxOcrPagesPerFile: a.effectiveMaxOcrPagesPerFile,
                        });
                        return (
                          <>
                            <div className="mt-0.5 font-mono text-[11px] text-foreground">
                              {caps.effectiveLabel} · {a.maxTotalOcrPages ?? 100}p total
                            </div>
                            <div className="font-mono text-[10px] text-ws-muted">
                              {caps.accountLabel} · {caps.systemLabel}
                              {caps.cappedBySystem ? " (capped)" : ""}
                            </div>
                          </>
                        );
                      })()}
                    </td>
                    <td className="px-4 py-3">
                      <div className="w-56 space-y-1 tabular-nums">
                        <div className="flex justify-between text-[11px]">
                          <span>{a.requestsUsedToday}/{a.maxRequestsPerDay} reqs · {summary.apiCallsToday} API calls</span>
                          <span className="text-ws-muted">{pct}%</span>
                        </div>
                        <div role="progressbar" aria-label={`Daily usage for ${a.label}`} aria-valuenow={pct} className="h-1.5 w-full overflow-hidden rounded-full bg-ws-hover">
                          <div
                            className={`h-full rounded-full ${summary.highUsage ? "bg-amber-500" : "bg-indigo-500"}`}
                            style={{ width: `${pct}%` }}
                          />
                        </div>
                        <p className="font-mono text-[10px] text-ws-muted">{summary.ocrSummary}</p>
                        <p className="font-mono text-[10px] text-ws-muted">{summary.tokenSummary}</p>
                      </div>
                    </td>
                    <td className="px-4 py-3 text-foreground tabular-nums">
                      {new Date(a.expiresAtUtc).toLocaleString()}
                    </td>
                    <td className="px-4 py-3 text-right">
                      <div className="flex flex-wrap justify-end gap-1.5">
                        <button
                          type="button"
                          onClick={() => void handleUpdateAccount(a.id, { extendHours: 48 })}
                          className="inline-flex items-center gap-1 rounded border border-indigo-500/40 bg-indigo-500/15 px-2.5 py-1 text-[11px] text-tone-indigo hover:bg-indigo-500/25 tabular-nums"
                        >
                          <Clock className="h-3 w-3" /> +48h Extend
                        </button>
                        <button
                          type="button"
                          onClick={() => void handleUpdateAccount(a.id, { isRevoked: !a.isRevoked })}
                          className={`inline-flex items-center gap-1 rounded border px-2.5 py-1 text-[11px] ${a.isRevoked ? "border-emerald-500/35 bg-emerald-500/10 text-tone-emerald hover:bg-emerald-500/20" : "border-rose-500/35 bg-rose-500/10 text-tone-rose hover:bg-rose-500/20"}`}
                        >
                          {a.isRevoked ? <RotateCcw className="h-3 w-3" /> : <Ban className="h-3 w-3" />}
                          {a.isRevoked ? "Re-enable" : "Disable"}
                        </button>
                        {a.role === "Recruiter" && (
                          <button
                            type="button"
                            disabled={purgingId !== null}
                            onClick={() => void handlePurgeAccountData(a)}
                            className="inline-flex items-center gap-1 rounded border border-ws-line bg-ws-hover px-2.5 py-1 text-[11px] text-ws-muted hover:border-rose-500/40 hover:text-tone-rose disabled:opacity-50"
                          >
                            <Trash2 className="h-3 w-3" /> {purgingId === a.id ? "Purging…" : "Purge Data"}
                          </button>
                        )}
                      </div>
                    </td>
                  </tr>
                );
              })}
              {accounts.length === 0 && (
                <tr>
                  <td colSpan={6} className="px-4 py-8 text-center text-ws-muted">
                    No recruiter accounts provisioned yet.
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
      </section>
    </div>
  );
}
