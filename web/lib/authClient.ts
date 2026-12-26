import { API_URL } from "./apiOrigin.mjs";
import type { Quota } from "@/components/workspace/types";

export interface SessionStatus {
  authMode: "DemoBypass" | "Enforced";
  quota: Quota;
}

export interface AuthActionError {
  status: number;
  message: string;
  code?: string;
}

export function sanitizeNextPath(raw: string | null | undefined, fallback = "/"): string {
  if (!raw) return fallback;
  const trimmed = raw.trim();
  if (!trimmed.startsWith("/") || trimmed.startsWith("//")) return fallback;
  return trimmed;
}

export function sanitizeUserNextPath(raw: string | null | undefined): string {
  const path = sanitizeNextPath(raw, "/");
  if (path === "/manage" || path.startsWith("/manage?") || path.startsWith("/manage/") || path === "/admin" || path.startsWith("/admin/")) {
    return "/";
  }
  return path;
}

export function extractErrorMessage(err: unknown, fallback: string): string {
  if (err instanceof Error && err.message.trim()) return err.message;
  if (err && typeof err === "object" && "message" in err && typeof err.message === "string" && err.message.trim()) {
    return err.message;
  }
  return fallback;
}

async function parseError(res: Response, fallback: string): Promise<AuthActionError> {
  const detail = await res.json().catch(() => null);
  return {
    status: res.status,
    code: typeof detail?.code === "string" ? detail.code : undefined,
    message: typeof detail?.error === "string" && detail.error.trim() ? detail.error : fallback,
  };
}

export async function fetchSessionStatus(signal?: AbortSignal): Promise<SessionStatus | null> {
  const res = await fetch(`${API_URL}/api/auth/me`, { credentials: "include", signal });
  if (res.status === 401 || res.status === 403) return null;
  if (!res.ok) throw await parseError(res, `Session check failed (${res.status}).`);
  return res.json();
}

export async function loginWithPassword(email: string, password: string): Promise<{ role: string; label: string }> {
  const res = await fetch(`${API_URL}/api/auth/login`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    credentials: "include",
    body: JSON.stringify({ email, password }),
  });
  if (!res.ok) throw await parseError(res, "Invalid email or password.");
  return res.json();
}

export async function loginWithAdminKey(adminKey: string): Promise<{ role: string; label: string }> {
  const res = await fetch(`${API_URL}/api/auth/admin/login`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    credentials: "include",
    body: JSON.stringify({ adminKey }),
  });
  if (!res.ok) throw await parseError(res, "Invalid admin key.");
  return res.json();
}

export async function redeemInviteToken(inviteToken: string): Promise<{ role: string; label: string }> {
  const res = await fetch(`${API_URL}/api/auth/redeem`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    credentials: "include",
    body: JSON.stringify({ inviteToken }),
  });
  if (!res.ok) throw await parseError(res, "Invalid, expired, or revoked invite token.");
  return res.json();
}

export async function logoutSession(): Promise<void> {
  await fetch(`${API_URL}/api/auth/logout`, {
    method: "POST",
    credentials: "include",
  });
}
