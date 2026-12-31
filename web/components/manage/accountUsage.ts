import { httpRequest } from "../../lib/httpClient.ts";

export interface AccountUsageTelemetry {
  ocrPagesToday: number;
  ocrApiCallsToday: number;
  ocrInputTokensToday: number;
  ocrOutputTokensToday: number;
  chatCallsToday: number;
  chatInputTokensToday: number;
  chatOutputTokensToday: number;
  embeddingCallsToday: number;
  embeddingTokensToday: number;
  totalOcrApiCalls: number;
  totalOcrInputTokens: number;
  totalOcrOutputTokens: number;
  totalChatCalls: number;
  totalChatInputTokens: number;
  totalChatOutputTokens: number;
  totalEmbeddingTokens: number;
}

export interface AccountUsageInput {
  isRevoked: boolean;
  expiresAtUtc: string;
  requestsUsedToday: number;
  maxRequestsPerDay: number;
  maxOcrPagesPerFile?: number | null;
  systemMaxOcrPagesPerFile?: number | null;
  effectiveMaxOcrPagesPerFile?: number | null;
  maxOcrPagesPerDay?: number | null;
  systemMaxOcrPagesPerDay?: number | null;
  effectiveMaxOcrPagesPerDay?: number | null;
  maxTotalOcrPages?: number | null;
  totalOcrPagesUsed?: number;
  usage?: AccountUsageTelemetry | null;
}

export interface OcrPageCapSummary {
  systemPerFile: number | null;
  accountPerFile: number | null;
  effectivePerFile: number | null;
  cappedBySystem: boolean;
  effectiveLabel: string;
  accountLabel: string;
  systemLabel: string;
}

export function summarizeOcrPageLimits(input: {
  maxOcrPagesPerFile?: number | null;
  systemMaxOcrPagesPerFile?: number | null;
  effectiveMaxOcrPagesPerFile?: number | null;
}): OcrPageCapSummary {
  const systemPerFile = input.systemMaxOcrPagesPerFile ?? null;
  const accountPerFile = input.maxOcrPagesPerFile ?? null;
  const computedEffective =
    systemPerFile != null && accountPerFile != null
      ? Math.min(systemPerFile, accountPerFile)
      : (accountPerFile ?? systemPerFile);
  const effectivePerFile = input.effectiveMaxOcrPagesPerFile ?? computedEffective;
  const cappedBySystem =
    systemPerFile != null && accountPerFile != null && accountPerFile > systemPerFile;

  const effectiveLabel = effectivePerFile != null ? `effective ${effectivePerFile}p/file` : "effective —";
  const accountLabel =
    accountPerFile != null
      ? `account ${accountPerFile}p`
      : "account unset (inherits system)";
  const systemLabel = systemPerFile != null ? `system ${systemPerFile}p` : "system default";

  return {
    systemPerFile,
    accountPerFile,
    effectivePerFile,
    cappedBySystem,
    effectiveLabel,
    accountLabel,
    systemLabel,
  };
}

export function formatCompactTokens(tokens: number): string {
  if (!Number.isFinite(tokens) || tokens <= 0) return "0";
  if (tokens >= 1_000_000) return `${(tokens / 1_000_000).toFixed(1).replace(/\.0$/, "")}M`;
  if (tokens >= 1_000) return `${Math.round(tokens / 1_000)}k`;
  return String(Math.round(tokens));
}

export function summarizeAccountTelemetry(account: AccountUsageInput, nowMs: number = 0) {
  const reqPct = account.maxRequestsPerDay > 0
    ? Math.min(100, Math.round((account.requestsUsedToday / account.maxRequestsPerDay) * 100))
    : 0;
  const expired = nowMs > 0 && new Date(account.expiresAtUtc).getTime() <= nowMs;
  const statusKind: "disabled" | "expired" | "active" = account.isRevoked
    ? "disabled"
    : expired
      ? "expired"
      : "active";

  const u = account.usage;
  const ocrToday = u?.ocrPagesToday ?? 0;
  const computedDailyLimit =
    account.systemMaxOcrPagesPerDay != null && account.maxOcrPagesPerDay != null
      ? Math.min(account.systemMaxOcrPagesPerDay, account.maxOcrPagesPerDay)
      : (account.maxOcrPagesPerDay ?? account.systemMaxOcrPagesPerDay);
  const ocrDailyLimit = account.effectiveMaxOcrPagesPerDay ?? computedDailyLimit ?? 150;
  const totalOcrUsed = account.totalOcrPagesUsed ?? 0;
  const totalOcrCap = account.maxTotalOcrPages ?? 100;
  const apiCallsToday = u
    ? u.ocrApiCallsToday + u.chatCallsToday + u.embeddingCallsToday
    : 0;
  const ocrTokens = u ? u.ocrInputTokensToday + u.ocrOutputTokensToday : 0;
  const chatTokens = u ? u.chatInputTokensToday + u.chatOutputTokensToday : 0;
  const embTokens = u ? u.embeddingTokensToday : 0;

  return {
    statusKind,
    reqPct,
    apiCallsToday,
    ocrLimits: summarizeOcrPageLimits(account),
    ocrSummary: `OCR: ${ocrToday}/${ocrDailyLimit}p today · ${totalOcrUsed}/${totalOcrCap}p cap`,
    tokenSummary: `Tok: ${formatCompactTokens(ocrTokens)} OCR · ${formatCompactTokens(chatTokens)} Chat · ${formatCompactTokens(embTokens)} Emb`,
    highUsage: reqPct >= 80 || (totalOcrCap > 0 && totalOcrUsed >= totalOcrCap * 0.8),
  };
}

export interface UpdateAccountPatch {
  isRevoked?: boolean;
  extendHours?: number;
  expiresAtUtc?: string;
  maxDocuments?: number;
  maxRequestsPerDay?: number;
  maxOcrPagesPerFile?: number;
  maxOcrPagesPerDay?: number;
  maxTotalOcrPages?: number;
}

export async function updateProvisionedAccount(
  apiUrl: string,
  id: string,
  patch: UpdateAccountPatch,
): Promise<Response> {
  return httpRequest(`/api/admin/accounts/${id}`, {
    baseUrl: apiUrl,
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(patch),
  });
}
