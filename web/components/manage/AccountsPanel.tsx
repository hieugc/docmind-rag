"use client";

import {
  summarizeAccountTelemetry,
  updateProvisionedAccount,
  type AccountUsageTelemetry,
  type UpdateAccountPatch,
} from "./accountUsage";
import Link from "next/link";
import { useCallback, useEffect, useState } from "react";
import { Ban, CheckCircle2, Clock, Copy, KeyRound, RotateCcw, ShieldAlert, UserPlus } from "lucide-react";
import { API_URL } from "@/lib/apiOrigin.mjs";
import { useAdminAuth } from "@/lib/useAdminAuth";

interface ProvisionedAccount {
  id: string;
  label: string;
  email?: string | null;
  hasPassword?: boolean;
  role: string;
  tenantId: string;
  maxNotebooks: number;
  maxDocuments: number;
  maxFileSizeBytes: number;
  maxRequestsPerDay: number;
  maxOcrPagesPerFile?: number;
  maxOcrPagesPerDay?: number;
  maxTotalOcrPages?: number;
  totalOcrPagesUsed?: number;
  requestsUsedToday: number;
  quotaResetAtUtc: string;
  expiresAtUtc: string;
  isRevoked: boolean;
  inviteRedeemedAtUtc?: string | null;
  createdAtUtc: string;
  usage?: AccountUsageTelemetry | null;
}

export function AccountsPanel() {
  const { isDemoBypass, isAdminSession, adminKey, setAdminKey } = useAdminAuth();
  const [accounts, setAccounts] = useState<ProvisionedAccount[]>([]);
  const [label, setLabel] = useState("");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [maxNotebooks, setMaxNotebooks] = useState(3);
  const [maxDocuments, setMaxDocuments] = useState(5);
  const [maxOcrPagesPerFile, setMaxOcrPagesPerFile] = useState(20);
  const [maxOcrPagesPerDay, setMaxOcrPagesPerDay] = useState(150);
  const [maxTotalOcrPages, setMaxTotalOcrPages] = useState(100);
  const [maxRequestsPerDay, setMaxRequestsPerDay] = useState(50);
  const [ttlHours, setTtlHours] = useState(48);
  const [seedSampleDocs, setSeedSampleDocs] = useState(true);
  const [lastToken, setLastToken] = useState<string | null>(null);
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const [nowMs, setNowMs] = useState(0);

  const loadAccounts = useCallback(async () => {
    try {
      const res = await fetch(`${API_URL}/api/admin/accounts`, {
        headers: { "X-Admin-Key": adminKey },
        credentials: "include",
      });
      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        throw new Error(body.error ?? `Failed to load accounts (${res.status})`);
      }
      const data: ProvisionedAccount[] = await res.json();
      setAccounts(data);
      setNowMs(Date.now());
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Failed to load accounts");
    }
  }, [adminKey]);

  useEffect(() => {
    let active = true;
    fetch(`${API_URL}/api/admin/accounts`, {
      headers: { "X-Admin-Key": adminKey },
      credentials: "include",
    })
      .then(async (res) => {
        if (!active) return;
        if (!res.ok) {
          const body = await res.json().catch(() => ({}));
          setError(body.error ?? `Failed to load accounts (${res.status})`);
          return;
        }
        const data: ProvisionedAccount[] = await res.json();
        setAccounts(data);
        setNowMs(Date.now());
        setError(null);
      })
      .catch((e: unknown) => {
        if (active) setError(e instanceof Error ? e.message : "Failed to load accounts");
      });
    return () => {
      active = false;
    };
  }, [adminKey]);

  const handleProvision = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!label.trim()) return;
    setIsLoading(true);
    setError(null);
    try {
      const res = await fetch(`${API_URL}/api/admin/accounts`, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "X-Admin-Key": adminKey,
        },
        credentials: "include",
        body: JSON.stringify({
          label: label.trim(),
          email: email.trim() || null,
          password: password || null,
          maxNotebooks,
          maxDocuments,
          maxRequestsPerDay,
          ttlHours,
          seedSampleDocs,
          maxOcrPagesPerFile,
          maxOcrPagesPerDay,
          maxTotalOcrPages,
        }),
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(body.error ?? "Failed to provision account");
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
    const res = await updateProvisionedAccount(API_URL, adminKey, id, patch);
    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      setError(body.error ?? "Failed to update account");
      return;
    }
    await loadAccounts();
  };

  const copyText = async (text: string, id: string) => {
    await navigator.clipboard.writeText(text);
    setCopiedId(id);
    setTimeout(() => setCopiedId(null), 1500);
  };

  return (
    <div className="mx-auto flex w-full min-w-0 max-w-7xl flex-1 flex-col gap-6 px-4 py-6 sm:px-6 lg:py-8">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="text-2xl font-semibold tracking-tight">Provisioned Accounts &amp; Quotas</h2>
          <p className="mt-1 text-sm text-zinc-400">Issue recruiter invites and monitor daily requests.</p>
        </div>
        <div className="flex max-w-full flex-wrap items-center gap-2">
          {isDemoBypass || isAdminSession ? (
            <span className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-2.5 py-1 text-[11px] text-emerald-300">
              <span className="size-1.5 rounded-full bg-emerald-400" />
              {isAdminSession ? "Admin session active" : "DemoBypass active"}
            </span>
          ) : (
            <>
              <KeyRound className="h-3.5 w-3.5 text-zinc-500" />
              <input
                type="password"
                value={adminKey}
                onChange={(e) => setAdminKey(e.target.value)}
                placeholder="X-Admin-Key"
                aria-label="Admin key"
                className="dm-field w-44 py-1.5 font-mono text-xs"
              />
              <Link href="/login?tab=admin&next=/manage?tab=accounts" className="dm-button">
                Admin Login
              </Link>
            </>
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
        <div role="alert" className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-300">
          {error}
        </div>
      )}

      {lastToken && (
        <div role="status" className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-emerald-500/30 bg-emerald-500/10 px-4 py-3 text-xs text-emerald-200">
          <div className="min-w-0">
            <p className="font-semibold">Recruiter invite token created (copy now — shown once):</p>
            <p className="mt-1 break-all font-mono text-sm text-white">{lastToken}</p>
          </div>
          <button
            type="button"
            onClick={() => void copyText(lastToken, "new-token")}
            className="dm-button border-emerald-500/30 bg-emerald-500/10 text-emerald-200"
          >
            <Copy className="h-3.5 w-3.5" />
            {copiedId === "new-token" ? "Copied!" : "Copy Token"}
          </button>
        </div>
      )}

      <section className="dm-card p-4 sm:p-5">
        <div className="mb-4 flex items-center justify-between border-b border-zinc-800 pb-3">
          <div>
            <h3 className="text-sm font-semibold">Provision Recruiter Account</h3>
            <p className="text-xs text-zinc-400">Generate a time-boxed invite token with isolated workspace quotas.</p>
          </div>
        </div>

        <form onSubmit={(e) => void handleProvision(e)} className="grid grid-cols-2 items-end gap-3 sm:gap-4 xl:grid-cols-12">
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-zinc-300">Label</span>
            <input
              type="text"
              value={label}
              onChange={(e) => setLabel(e.target.value)}
              placeholder="Recruiter or hiring team"
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-zinc-300">Max Notebooks</span>
            <input
              type="number"
              min={1}
              value={maxNotebooks}
              onChange={(e) => setMaxNotebooks(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-zinc-300">Max Docs</span>
            <input
              type="number"
              min={1}
              value={maxDocuments}
              onChange={(e) => setMaxDocuments(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-zinc-300">Daily Quota</span>
            <input
              type="number"
              min={1}
              value={maxRequestsPerDay}
              onChange={(e) => setMaxRequestsPerDay(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-2">
            <span className="text-xs font-medium text-zinc-300">TTL Hours</span>
            <input
              type="number"
              min={1}
              value={ttlHours}
              onChange={(e) => setTtlHours(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-zinc-300">Max Pages/File</span>
            <input
              type="number"
              min={1}
              value={maxOcrPagesPerFile}
              onChange={(e) => setMaxOcrPagesPerFile(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-zinc-300">Daily OCR Pages</span>
            <input
              type="number"
              min={1}
              value={maxOcrPagesPerDay}
              onChange={(e) => setMaxOcrPagesPerDay(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="flex min-w-0 flex-col gap-1.5 xl:col-span-4">
            <span className="text-xs font-medium text-zinc-300">Max Total OCR Pages</span>
            <input
              type="number"
              min={1}
              value={maxTotalOcrPages}
              onChange={(e) => setMaxTotalOcrPages(Number(e.target.value))}
              className="dm-field"
            />
          </label>
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-6">
            <span className="text-xs font-medium text-zinc-300">Email <span className="text-zinc-500">(optional, for User password login)</span></span>
            <input
              type="email"
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              placeholder="user@company.com"
              className="dm-field"
            />
          </label>
          <label className="col-span-2 flex min-w-0 flex-col gap-1.5 xl:col-span-6">
            <span className="text-xs font-medium text-zinc-300">Password <span className="text-zinc-500">(optional, min 8 chars)</span></span>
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

          <div className="col-span-full flex flex-wrap items-center justify-between gap-3 border-t border-zinc-700/70 pt-4">
            <label className="flex cursor-pointer items-center gap-2.5 text-xs text-zinc-300">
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
        <div className="flex flex-wrap items-center justify-between gap-2 border-b border-zinc-800 px-4 py-3">
          <h3 className="text-sm font-semibold">Provisioned Recruiter Accounts</h3>
          <span className="text-xs text-zinc-400 tabular-nums">{accounts.length} {accounts.length === 1 ? "account" : "accounts"}</span>
        </div>
        <div className="overflow-x-auto" tabIndex={0} role="region" aria-label="Recruiter accounts table">
          <table className="w-full min-w-[54rem] border-collapse text-left text-xs">
            <thead className="border-b border-zinc-800 bg-zinc-950/60 text-zinc-400">
              <tr>
                <th className="px-4 py-3 font-medium">Account Label</th>
                <th className="px-4 py-3 font-medium">Status</th>
                <th className="px-4 py-3 font-medium">Scope Limits</th>
                <th className="px-4 py-3 font-medium">Daily Usage</th>
                <th className="px-4 py-3 font-medium">Expires</th>
                <th className="px-4 py-3 text-right font-medium">Actions</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-zinc-800">
              {accounts.map((a) => {
                const summary = summarizeAccountTelemetry(a, nowMs);
                const pct = summary.reqPct;
                return (
                  <tr key={a.id} className="hover:bg-zinc-800/40">
                    <td className="px-4 py-3">
                      <p className="font-medium text-zinc-100">{a.label}</p>
                      <div className="mt-0.5 flex flex-wrap items-center gap-1.5">
                        <span className="font-mono text-[11px] text-zinc-500">
                          {a.email ? `${a.email} · ` : ""}{a.tenantId.slice(0, 8)}...
                        </span>
                        <span className={`rounded px-1.5 py-0.5 text-[10px] font-medium ${a.hasPassword ? "border border-indigo-500/40 bg-indigo-500/15 text-indigo-200" : "border border-zinc-700 bg-zinc-900 text-zinc-400"}`}>
                          {a.hasPassword ? "Password set" : "Invite only"}
                        </span>
                      </div>
                    </td>
                    <td className="px-4 py-3">
                      {summary.statusKind === "disabled" ? (
                        <span className="inline-flex items-center gap-1 rounded bg-rose-500/15 px-2 py-0.5 text-[11px] text-rose-300">
                          <ShieldAlert className="h-3 w-3" /> Disabled
                        </span>
                      ) : summary.statusKind === "expired" ? (
                        <span className="inline-flex items-center gap-1 rounded bg-zinc-800 px-2 py-0.5 text-[11px] text-zinc-400">
                          <Clock className="h-3 w-3" /> Expired
                        </span>
                      ) : (
                        <span className="inline-flex items-center gap-1 rounded bg-emerald-500/15 px-2 py-0.5 text-[11px] text-emerald-300">
                          <CheckCircle2 className="h-3 w-3" /> Active
                        </span>
                      )}
                    </td>
                    <td className="px-4 py-3 text-zinc-300 tabular-nums">
                      <div>{a.maxNotebooks} notebooks · {a.maxDocuments} docs</div>
                      <div className="mt-0.5 font-mono text-[11px] text-zinc-500">
                        max {a.maxOcrPagesPerFile ?? 20}p/file · {a.maxTotalOcrPages ?? 100}p total
                      </div>
                    </td>
                    <td className="px-4 py-3">
                      <div className="w-56 space-y-1 tabular-nums">
                        <div className="flex justify-between text-[11px]">
                          <span>{a.requestsUsedToday}/{a.maxRequestsPerDay} reqs · {summary.apiCallsToday} API calls</span>
                          <span className="text-zinc-400">{pct}%</span>
                        </div>
                        <div role="progressbar" aria-label={`Daily usage for ${a.label}`} aria-valuenow={pct} className="h-1.5 w-full overflow-hidden rounded-full bg-zinc-800">
                          <div
                            className={`h-full rounded-full ${summary.highUsage ? "bg-amber-500" : "bg-indigo-500"}`}
                            style={{ width: `${pct}%` }}
                          />
                        </div>
                        <p className="font-mono text-[10px] text-zinc-400">{summary.ocrSummary}</p>
                        <p className="font-mono text-[10px] text-zinc-500">{summary.tokenSummary}</p>
                      </div>
                    </td>
                    <td className="px-4 py-3 text-zinc-300 tabular-nums">
                      {new Date(a.expiresAtUtc).toLocaleString()}
                    </td>
                    <td className="px-4 py-3 text-right">
                      <div className="flex flex-wrap justify-end gap-1.5">
                        <button
                          type="button"
                          onClick={() => void handleUpdateAccount(a.id, { extendHours: 48 })}
                          className="inline-flex items-center gap-1 rounded border border-indigo-500/40 bg-indigo-500/15 px-2.5 py-1 text-[11px] text-indigo-200 hover:bg-indigo-500/25 tabular-nums"
                        >
                          <Clock className="h-3 w-3" /> +48h Extend
                        </button>
                        <button
                          type="button"
                          onClick={() => void handleUpdateAccount(a.id, { isRevoked: !a.isRevoked })}
                          className={`inline-flex items-center gap-1 rounded border px-2.5 py-1 text-[11px] ${a.isRevoked ? "border-emerald-500/30 bg-emerald-500/10 text-emerald-200 hover:bg-emerald-500/20" : "border-rose-500/30 bg-rose-500/10 text-rose-300 hover:bg-rose-500/20"}`}
                        >
                          {a.isRevoked ? <RotateCcw className="h-3 w-3" /> : <Ban className="h-3 w-3" />}
                          {a.isRevoked ? "Re-enable" : "Disable"}
                        </button>
                      </div>
                    </td>
                  </tr>
                );
              })}
              {accounts.length === 0 && (
                <tr>
                  <td colSpan={6} className="px-4 py-8 text-center text-zinc-500">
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
