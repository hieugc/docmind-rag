import { API_URL } from "./apiOrigin.mjs";

export { API_URL };

export class HttpError extends Error {
  readonly status: number;
  readonly resetAtUtc?: string;
  readonly code?: string;
  readonly reason?: string;
  readonly contactEmail?: string;

  constructor(
    status: number,
    message: string,
    resetAtUtc?: string,
    code?: string,
    reason?: string,
    contactEmail?: string,
  ) {
    super(message);
    this.status = status;
    this.resetAtUtc = resetAtUtc;
    this.code = code;
    this.reason = reason;
    this.contactEmail = contactEmail;
  }
}

export const ApiError = HttpError;
export const AdminApiError = HttpError;

export interface HttpRequestOptions extends RequestInit {
  adminKey?: string;
  baseUrl?: string;
  statusMessages?: Partial<Record<number, string>>;
  preferServerErrorOnAuth?: boolean;
  defaultErrorPrefix?: string;
}

export function adminHeaders(adminKey: string, extra?: HeadersInit): Headers {
  const headers = new Headers(extra);
  if (adminKey.trim()) headers.set("X-Admin-Key", adminKey.trim());
  return headers;
}

export function jsonBody(body: unknown, method = "POST"): RequestInit {
  return {
    method,
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  };
}

export async function httpRequest(path: string, options: HttpRequestOptions = {}): Promise<Response> {
  const {
    adminKey,
    baseUrl = API_URL,
    statusMessages,
    preferServerErrorOnAuth = true,
    defaultErrorPrefix = "Request failed",
    headers: extraHeaders,
    ...init
  } = options;

  const headers = adminKey !== undefined ? adminHeaders(adminKey, extraHeaders) : extraHeaders;
  const response = await fetch(`${baseUrl}${path}`, {
    ...init,
    ...(headers ? { headers } : {}),
    credentials: "include",
  });
  if (response.ok) return response;

  const detail = await response.json().catch(() => null);
  const serverMsg = typeof detail?.error === "string" && detail.error.trim() ? detail.error : undefined;
  const mapped = statusMessages?.[response.status];

  let message: string;
  if (response.status === 401) {
    message = (preferServerErrorOnAuth ? serverMsg : undefined)
      ?? mapped
      ?? serverMsg
      ?? "Session expired or invalid — please sign in at /login to continue.";
  } else if (response.status === 403) {
    message = (preferServerErrorOnAuth ? serverMsg : undefined)
      ?? mapped
      ?? serverMsg
      ?? "Your account cannot access this workspace.";
  } else if (response.status === 429) {
    message = serverMsg ?? mapped ?? "Your daily quota has been reached.";
  } else {
    message = serverMsg ?? mapped ?? `${defaultErrorPrefix} (${response.status}).`;
  }

  throw new HttpError(
    response.status,
    message,
    detail?.resetAtUtc,
    typeof detail?.code === "string" ? detail.code : undefined,
    typeof detail?.reason === "string" ? detail.reason : undefined,
    typeof detail?.contactEmail === "string" ? detail.contactEmail : undefined,
  );
}

export async function apiRequest(path: string, init: HttpRequestOptions = {}): Promise<Response> {
  return httpRequest(path, init);
}

export async function apiJson<T>(path: string, init?: HttpRequestOptions): Promise<T> {
  const response = await apiRequest(path, init);
  return parseJsonResponse<T>(response);
}

export async function adminRequest(path: string, adminKey: string, init: RequestInit = {}): Promise<Response> {
  return httpRequest(path, {
    ...init,
    adminKey,
    preferServerErrorOnAuth: false,
    defaultErrorPrefix: "Inspector request failed",
    statusMessages: {
      401: "Admin authentication required. Enter X-Admin-Key or sign in.",
      403: "Admin role required to inspect cross-tenant OCR diagnostics.",
      429: "OCR or request rate limit reached.",
    },
  });
}

export async function adminJson<T>(path: string, adminKey: string, init: RequestInit = {}): Promise<T> {
  const response = await adminRequest(path, adminKey, init);
  return parseJsonResponse<T>(response);
}

async function parseJsonResponse<T>(response: Response): Promise<T> {
  if (response.status === 204 || response.headers.get("content-length") === "0") {
    return undefined as T;
  }
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}
