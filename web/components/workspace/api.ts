import type { Message, WorkspaceFailure } from "./types";

export const API_URL = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5080";

class ApiError extends Error {
  constructor(readonly status: number, message: string, readonly resetAtUtc?: string, readonly code?: string) {
    super(message);
  }
}

export async function apiRequest(path: string, init: RequestInit = {}) {
  const response = await fetch(`${API_URL}${path}`, { ...init, credentials: "include" });
  if (response.ok) return response;
  const detail = await response.json().catch(() => null);
  const message = response.status === 401 ? "Sign in with an active invite to continue."
    : response.status === 403 ? "Your account cannot access this workspace."
    : detail?.error ?? (response.status === 429 ? "Your daily quota has been reached." : `Request failed (${response.status}).`);
  throw new ApiError(response.status, message, detail?.resetAtUtc, detail?.code);
}

export async function apiJson<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await apiRequest(path, init);
  return response.json();
}

export function jsonBody(body: unknown, method = "POST"): RequestInit {
  return { method, headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) };
}

export function failureFrom(error: unknown): WorkspaceFailure {
  return error instanceof ApiError ? { status: error.status, message: error.message, resetAtUtc: error.resetAtUtc }
    : { message: error instanceof Error ? error.message : "The request could not be completed." };
}

export function messagesAfterChatError(messages: Message[], userId: string, assistantId: string, error: unknown) {
  if (error instanceof ApiError && (error.code === "session_notebook_mismatch" || error.code === "session_unavailable")) {
    return messages.filter((message) => message.id !== userId && message.id !== assistantId);
  }
  return messages.filter((message) => message.id !== assistantId || message.content.length > 0);
}

export function formatCitation(citation: import("./types").Citation): string {
  const meta = citation.sourceMeta;
  if (meta?.sheet) return `${meta.sheet}${meta.rowStart ? ` · rows ${meta.rowStart}–${meta.rowEnd ?? meta.rowStart}` : ""}`;
  if (meta?.xpath) return meta.xpath;
  const page = meta?.page ?? citation.pageNumber;
  return page ? `PDF p.${page}${meta?.figureIndex ? ` · Figure ${meta.figureIndex}` : ""}` : citation.fileName;
}
