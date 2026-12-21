"use client";

import { useCallback, useEffect, useState } from "react";
import Link from "next/link";
import { CheckCircle2, Copy, Database, KeyRound, ShieldAlert, Trash2, UserPlus } from "lucide-react";

const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

interface ProvisionedAccount {
  id: string;
  label: string;
  role: string;
  tenantId: string;
  maxNotebooks: number;
  maxDocuments: number;
  maxFileSizeBytes: number;
  maxRequestsPerDay: number;
  requestsUsedToday: number;
  quotaResetAtUtc: string;
  expiresAtUtc: string;
  isRevoked: boolean;
  inviteRedeemedAtUtc?: string | null;
  createdAtUtc: string;
}

export default function AdminAccountsPage() {
  const [adminKey, setAdminKey] = useState("docmind-admin-dev-key");
  const [accounts, setAccounts] = useState<ProvisionedAccount[]>([]);
  const [label, setLabel] = useState("");
  const [maxNotebooks, setMaxNotebooks] = useState(3);
  const [maxDocuments, setMaxDocuments] = useState(25);
  const [maxRequestsPerDay, setMaxRequestsPerDay] = useState(50);
  const [ttlHours, setTtlHours] = useState(48);
  const [seedSampleDocs, setSeedSampleDocs] = useState(true);
  const [lastToken, setLastToken] = useState<string | null>(null);
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const [nowMs, setNowMs] = useState<number>(0);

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
          maxNotebooks,
          maxDocuments,
          maxRequestsPerDay,
          ttlHours,
          seedSampleDocs,
        }),
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(body.error ?? "Failed to provision account");
      setLastToken(body.inviteToken);
      setLabel("");
      await loadAccounts();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Provisioning failed");
    } finally {
      setIsLoading(false);
    }
  };

  const handleRevoke = async (id: string) => {
    const res = await fetch(`${API_URL}/api/admin/accounts/${id}/revoke`, {
      method: "POST",
      headers: { "X-Admin-Key": adminKey },
      credentials: "include",
    });
    if (res.ok) await loadAccounts();
  };

  const copyText = async (text: string, id: string) => {
    await navigator.clipboard.writeText(text);
    setCopiedId(id);
    setTimeout(() => setCopiedId(null), 1500);
  };

  return (
    <div className="flex min-h-screen flex-col bg-zinc-950 text-zinc-100">
      <header className="flex items-center justify-between border-b border-zinc-800 bg-zinc-900/70 px-6 py-3">
        <div className="flex items-center gap-4">
          <Link href="/" className="flex items-center gap-2.5">
            <div className="flex h-8 w-8 items-center justify-center rounded-lg border border-indigo-500/40 bg-indigo-500/15 text-indigo-400">
              <Database className="h-4 w-4" />
            </div>
            <span className="text-sm font-semibold">DocMind RAG</span>
            <span className="rounded border border-zinc-700 bg-zinc-800 px-2 py-0.5 text-[11px] text-zinc-300">
              Admin
            </span>
          </Link>
          <Link href="/" className="text-xs text-zinc-400 hover:text-zinc-200">
            ← Back to Workspace
          </Link>
        </div>

        <div className="flex items-center gap-2">
          <KeyRound className="h-3.5 w-3.5 text-zinc-500" />
          <input
            type="password"
            value={adminKey}
            onChange={(e) => setAdminKey(e.target.value)}
            placeholder="X-Admin-Key"
            className="w-48 rounded border border-zinc-700 bg-zinc-950 px-2.5 py-1 text-xs text-zinc-200 focus:border-indigo-500 focus:outline-none"
          />
          <button
            type="button"
            onClick={() => void loadAccounts()}
            className="rounded border border-zinc-700 bg-zinc-800 px-2.5 py-1 text-xs text-zinc-200 hover:bg-zinc-700"
          >
            Refresh
          </button>
        </div>
      </header>

      <main className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-6 py-8">
        <div>
          <h1 className="text-xl font-semibold">Provisioned Accounts &amp; Quotas</h1>
          <p className="mt-1 text-sm text-zinc-400">
            Issue scoped recruiter invite tokens, monitor daily RAG query consumption, and revoke expired sandboxes.
          </p>
        </div>

        {error && (
          <div className="rounded-lg border border-rose-500/30 bg-rose-500/10 px-4 py-2.5 text-xs text-rose-300">
            {error}
          </div>
        )}

        {lastToken && (
          <div className="flex items-center justify-between rounded-xl border border-emerald-500/30 bg-emerald-500/10 px-4 py-3 text-xs text-emerald-200">
            <div>
              <p className="font-semibold">Recruiter invite token created (copy now — shown once):</p>
              <p className="mt-1 font-mono text-sm text-white">{lastToken}</p>
            </div>
            <button
              type="button"
              onClick={() => void copyText(lastToken, "new-token")}
              className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-emerald-500"
            >
              <Copy className="h-3.5 w-3.5" />
              {copiedId === "new-token" ? "Copied!" : "Copy Token"}
            </button>
          </div>
        )}

        <section className="rounded-xl border border-zinc-800 bg-zinc-900 p-6">
          <div className="mb-4 flex items-center justify-between border-b border-zinc-800 pb-3">
            <div>
              <h2 className="text-sm font-semibold">Provision Recruiter Account</h2>
              <p className="text-xs text-zinc-400">Generate a time-boxed invite token with isolated workspace quotas.</p>
            </div>
          </div>

          <form onSubmit={(e) => void handleProvision(e)} className="grid grid-cols-12 items-end gap-4">
            <label className="col-span-4 flex flex-col gap-1">
              <span className="text-xs font-medium text-zinc-300">Label</span>
              <input
                type="text"
                value={label}
                onChange={(e) => setLabel(e.target.value)}
                placeholder="e.g. Stripe Eng — Staff Panel"
                className="rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-2 text-sm text-zinc-100 placeholder:text-zinc-600 focus:border-indigo-500 focus:outline-none"
              />
            </label>
            <label className="col-span-2 flex flex-col gap-1">
              <span className="text-xs font-medium text-zinc-300">Max Notebooks</span>
              <input
                type="number"
                min={1}
                value={maxNotebooks}
                onChange={(e) => setMaxNotebooks(Number(e.target.value))}
                className="rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-2 text-sm text-zinc-100 focus:border-indigo-500 focus:outline-none"
              />
            </label>
            <label className="col-span-2 flex flex-col gap-1">
              <span className="text-xs font-medium text-zinc-300">Max Docs</span>
              <input
                type="number"
                min={1}
                value={maxDocuments}
                onChange={(e) => setMaxDocuments(Number(e.target.value))}
                className="rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-2 text-sm text-zinc-100 focus:border-indigo-500 focus:outline-none"
              />
            </label>
            <label className="col-span-2 flex flex-col gap-1">
              <span className="text-xs font-medium text-zinc-300">Daily Quota</span>
              <input
                type="number"
                min={1}
                value={maxRequestsPerDay}
                onChange={(e) => setMaxRequestsPerDay(Number(e.target.value))}
                className="rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-2 text-sm text-zinc-100 focus:border-indigo-500 focus:outline-none"
              />
            </label>
            <label className="col-span-2 flex flex-col gap-1">
              <span className="text-xs font-medium text-zinc-300">TTL Hours</span>
              <input
                type="number"
                min={1}
                value={ttlHours}
                onChange={(e) => setTtlHours(Number(e.target.value))}
                className="rounded-lg border border-zinc-700 bg-zinc-950 px-3 py-2 text-sm text-zinc-100 focus:border-indigo-500 focus:outline-none"
              />
            </label>

            <div className="col-span-12 flex items-center justify-between border-t border-zinc-800 pt-4">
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
                className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-xs font-medium text-white transition hover:bg-indigo-500 disabled:opacity-50"
              >
                <UserPlus className="h-4 w-4" />
                Provision Account
              </button>
            </div>
          </form>
        </section>

        <section className="overflow-hidden rounded-xl border border-zinc-800 bg-zinc-900">
          <table className="w-full border-collapse text-left text-xs">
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
                const expired = nowMs > 0 && new Date(a.expiresAtUtc).getTime() <= nowMs;
                const pct = Math.min(100, Math.round((a.requestsUsedToday / Math.max(1, a.maxRequestsPerDay)) * 100));
                return (
                  <tr key={a.id} className="hover:bg-zinc-800/40">
                    <td className="px-4 py-3">
                      <p className="font-medium text-zinc-100">{a.label}</p>
                      <p className="font-mono text-[11px] text-zinc-500">{a.tenantId.slice(0, 8)}...</p>
                    </td>
                    <td className="px-4 py-3">
                      {a.isRevoked ? (
                        <span className="inline-flex items-center gap-1 rounded bg-rose-500/15 px-2 py-0.5 text-[11px] text-rose-300">
                          <ShieldAlert className="h-3 w-3" /> Revoked
                        </span>
                      ) : expired ? (
                        <span className="inline-flex items-center gap-1 rounded bg-zinc-800 px-2 py-0.5 text-[11px] text-zinc-400">
                          Expired
                        </span>
                      ) : (
                        <span className="inline-flex items-center gap-1 rounded bg-emerald-500/15 px-2 py-0.5 text-[11px] text-emerald-300">
                          <CheckCircle2 className="h-3 w-3" /> Active
                        </span>
                      )}
                    </td>
                    <td className="px-4 py-3 text-zinc-400">
                      {a.maxNotebooks} notebooks · {a.maxDocuments} docs
                    </td>
                    <td className="px-4 py-3">
                      <div className="w-40 space-y-1">
                        <div className="flex justify-between text-[11px]">
                          <span>{a.requestsUsedToday}/{a.maxRequestsPerDay} today</span>
                          <span className="text-zinc-400">{pct}%</span>
                        </div>
                        <div className="h-1.5 w-full overflow-hidden rounded-full bg-zinc-800">
                          <div
                            className={`h-full rounded-full ${pct >= 80 ? "bg-amber-500" : "bg-indigo-500"}`}
                            style={{ width: `${pct}%` }}
                          />
                        </div>
                      </div>
                    </td>
                    <td className="px-4 py-3 text-zinc-300">
                      {new Date(a.expiresAtUtc).toLocaleString()}
                    </td>
                    <td className="px-4 py-3 text-right">
                      {!a.isRevoked && !expired && (
                        <button
                          type="button"
                          onClick={() => void handleRevoke(a.id)}
                          className="inline-flex items-center gap-1 rounded border border-rose-500/30 bg-rose-500/10 px-2.5 py-1 text-[11px] text-rose-300 hover:bg-rose-500/20"
                        >
                          <Trash2 className="h-3 w-3" /> Revoke
                        </button>
                      )}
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
        </section>
      </main>
    </div>
  );
}
