export interface EvalCustomQuery {
  query: string;
  expectedSourceFile?: string;
  expectedKeywords?: string[];
  expectRefusal?: boolean;
  requiredSources?: {
    documentId: string;
    version: number;
    facts?: { text: string; page?: number | null }[];
  }[];
}

export interface ParsedCustomEvalPayload {
  queries: EvalCustomQuery[] | null;
  error?: string;
}

export function parseCustomEvalQueriesJson(raw: string): ParsedCustomEvalPayload {
  const trimmed = raw.trim();
  if (!trimmed) return { queries: null };

  let parsed: unknown;
  try {
    parsed = JSON.parse(trimmed);
  } catch (err) {
    return {
      queries: null,
      error: `Invalid JSON: ${err instanceof Error ? err.message : "parse error"}`,
    };
  }

  let list: unknown;
  if (Array.isArray(parsed)) {
    list = parsed;
  } else if (parsed && typeof parsed === "object") {
    const record = parsed as Record<string, unknown>;
    if (Array.isArray(record.queries)) list = record.queries;
    else if (Array.isArray(record.notebook4_queries)) list = record.notebook4_queries;
  }

  if (!Array.isArray(list) || list.length === 0) {
    return {
      queries: null,
      error: "Custom eval JSON must be a non-empty array of EvalQuery objects (or { queries: [...] }).",
    };
  }

  const normalized: EvalCustomQuery[] = [];
  for (let i = 0; i < list.length; i++) {
    const entry = list[i];
    if (!entry || typeof entry !== "object") {
      return { queries: null, error: `Entry #${i + 1} must be an object.` };
    }
    const item = entry as Record<string, unknown>;
    if (typeof item.query !== "string" || !item.query.trim()) {
      return { queries: null, error: `Entry #${i + 1} is missing a non-empty "query" string.` };
    }
    const mapped: EvalCustomQuery = {
      query: item.query.trim(),
      expectedSourceFile: typeof item.expectedSourceFile === "string" ? item.expectedSourceFile : "",
      expectedKeywords: Array.isArray(item.expectedKeywords)
        ? item.expectedKeywords.filter((k): k is string => typeof k === "string" && k.trim().length > 0)
        : [],
      expectRefusal: Boolean(item.expectRefusal),
    };
    if (Array.isArray(item.requiredSources)) {
      mapped.requiredSources = item.requiredSources as EvalCustomQuery["requiredSources"];
    }
    normalized.push(mapped);
  }

  return { queries: normalized };
}
