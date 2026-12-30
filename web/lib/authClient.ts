import type { Quota } from "@/components/workspace/types";
import { globalUploadStore } from "../components/workspace/uploadQueueStore.ts";
import { apiJson, apiRequest, HttpError, jsonBody } from "./httpClient.ts";

export const PUBLIC_DEMO_EMAIL = "hieu.phamgc@gmail.com";

export function accessRequestHref(): string {
  const subject = encodeURIComponent("DocMind RAG demo access request");
  const body = encodeURIComponent([
    "Hi Hieu,",
    "",
    "I'd like to try DocMind RAG. Could you set up a temporary account for me?",
    "",
    "Name: ",
    "Preferred time and time zone: ",
    "What I'd like to try: ",
  ].join("\r\n"));
  return `mailto:${PUBLIC_DEMO_EMAIL}?subject=${subject}&body=${body}`;
}

export interface DemoOfflineInfo {
  offline: boolean;
  contactEmail: string;
  message?: string;
}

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
  if (!trimmed.startsWith("/") || trimmed.startsWith("//") || trimmed.includes("\\") || /[\r\n\t]/.test(trimmed)) return fallback;
  return trimmed;
}

export function sanitizeUserNextPath(raw: string | null | undefined): string {
  const path = sanitizeNextPath(raw, "/");
  try {
    const pathname = decodeURIComponent(new URL(path, "https://docmind.invalid").pathname);
    if (/^\/(manage|admin|eval|notebooks)(?:\/|$)/i.test(pathname)) return "/";
  } catch {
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

export function isDemoOfflineError(err: unknown): DemoOfflineInfo {
  if (err instanceof HttpError && err.status === 503 && err.code === "DEMO_OFFLINE") {
    return {
      offline: true,
      contactEmail: err.contactEmail?.trim() || PUBLIC_DEMO_EMAIL,
      message: err.message,
    };
  }
  return { offline: false, contactEmail: PUBLIC_DEMO_EMAIL };
}

export async function fetchDemoBackendStatus(signal?: AbortSignal): Promise<DemoOfflineInfo> {
  try {
    await apiJson<{ status: string }>("/api/health", { signal, cache: "no-store" });
    return { offline: false, contactEmail: PUBLIC_DEMO_EMAIL };
  } catch (err) {
    if (err instanceof DOMException && err.name === "AbortError") throw err;
    const offline = isDemoOfflineError(err);
    if (err instanceof HttpError) return offline;
    return {
      offline: true,
      contactEmail: PUBLIC_DEMO_EMAIL,
      message: extractErrorMessage(err, "The live AI backend is currently unreachable."),
    };
  }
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
  if (typeof window !== "undefined") {
    window.sessionStorage.removeItem("docmind.adminKey");
  }
  await apiRequest("/api/auth/logout", { method: "POST", keepalive: true });
}
