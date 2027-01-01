export interface SavedWorkspaceState {
  notebookId: string;
  sessionId?: string;
}

export interface StorageLike {
  readonly length: number;
  key(index: number): string | null;
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

const KEY_PREFIX = "docmind.workspaceState.";

export function sessionStorageKey(tenantId?: string | null): string {
  return `${KEY_PREFIX}${tenantId && tenantId.trim() ? tenantId.trim() : "default"}`;
}

export function readSavedWorkspaceState(
  storage: StorageLike | null | undefined,
  tenantId?: string | null,
): SavedWorkspaceState | null {
  if (!storage) return null;
  try {
    const raw = storage.getItem(sessionStorageKey(tenantId));
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<SavedWorkspaceState>;
    if (!parsed || typeof parsed.notebookId !== "string" || !parsed.notebookId.trim()) {
      return null;
    }
    return {
      notebookId: parsed.notebookId,
      sessionId: typeof parsed.sessionId === "string" && parsed.sessionId.trim()
        ? parsed.sessionId
        : undefined,
    };
  } catch {
    return null;
  }
}

export function writeSavedWorkspaceState(
  storage: StorageLike | null | undefined,
  tenantId: string | null | undefined,
  notebookId: string,
  sessionId?: string | null,
): void {
  if (!storage || !notebookId.trim()) return;
  try {
    const payload: SavedWorkspaceState = sessionId && sessionId.trim()
      ? { notebookId, sessionId: sessionId.trim() }
      : { notebookId };
    storage.setItem(sessionStorageKey(tenantId), JSON.stringify(payload));
  } catch {
    // Ignore restricted/quota-exceeded sessionStorage gracefully.
  }
}

export function clearSavedWorkspaceState(
  storage: StorageLike | null | undefined,
  tenantId?: string | null,
): void {
  if (!storage) return;
  try {
    if (tenantId) {
      storage.removeItem(sessionStorageKey(tenantId));
      return;
    }
    const keys: string[] = [];
    for (let i = 0; i < storage.length; i++) {
      const key = storage.key(i);
      if (key && key.startsWith(KEY_PREFIX)) keys.push(key);
    }
    for (const key of keys) storage.removeItem(key);
  } catch {
    // Ignore restricted sessionStorage gracefully.
  }
}

export function resolveRestoredSessionId(
  saved: SavedWorkspaceState | null,
  notebookId: string,
  validSessionIds: readonly string[],
): string | null {
  if (!saved?.sessionId || saved.notebookId !== notebookId) return null;
  return validSessionIds.includes(saved.sessionId) ? saved.sessionId : null;
}
