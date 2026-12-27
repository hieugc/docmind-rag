import type { Quota } from "@/components/workspace/types";
import { globalUploadStore } from "../components/workspace/uploadQueueStore.ts";
import { apiJson, apiRequest, HttpError, jsonBody } from "./httpClient.ts";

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

export async function fetchSessionStatus(signal?: AbortSignal): Promise<SessionStatus | null> {
  try {
    return await apiJson<SessionStatus>("/api/auth/me", { signal });
  } catch (err) {
    if (err instanceof HttpError && (err.status === 401 || err.status === 403)) {
      return null;
    }
    throw err;
  }
}

export async function loginWithPassword(email: string, password: string): Promise<{ role: string; label: string }> {
  const result = await apiJson<{ role: string; label: string }>("/api/auth/login", {
    ...jsonBody({ email, password }),
    statusMessages: { 401: "Invalid email or password." },
  });
  globalUploadStore.stopAll();
  return result;
}

export async function loginWithAdminKey(adminKey: string): Promise<{ role: string; label: string }> {
  const result = await apiJson<{ role: string; label: string }>("/api/auth/admin/login", {
    ...jsonBody({ adminKey }),
    statusMessages: { 401: "Invalid admin key." },
  });
  globalUploadStore.stopAll();
  return result;
}

export async function redeemInviteToken(inviteToken: string): Promise<{ role: string; label: string }> {
  const result = await apiJson<{ role: string; label: string }>("/api/auth/redeem", {
    ...jsonBody({ inviteToken }),
    statusMessages: { 401: "Invalid, expired, or revoked invite token." },
  });
  globalUploadStore.stopAll();
  return result;
}

export async function logoutSession(): Promise<void> {
  globalUploadStore.stopAll();
  await apiRequest("/api/auth/logout", { method: "POST" });
}
