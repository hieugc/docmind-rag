"use client";

import { useCallback, useEffect, useState } from "react";
import { fetchSessionStatus } from "./authClient";
import { apiJson } from "./httpClient";

export type AuthModeState = "loading" | "DemoBypass" | "Enforced";

export function useAdminAuth() {
  const [authMode, setAuthMode] = useState<AuthModeState>("loading");
  const [isAdminSession, setIsAdminSession] = useState(false);
  const [hasActiveSession, setHasActiveSession] = useState(false);
  const [sessionLabel, setSessionLabel] = useState<string | null>(null);
  const [reloadTick, setReloadTick] = useState(0);

  const refreshAuth = useCallback(() => {
    setReloadTick((tick) => tick + 1);
  }, []);

  useEffect(() => {
    if (typeof window !== "undefined") {
      window.sessionStorage.removeItem("docmind.adminKey");
    }
    const controller = new AbortController();
    Promise.all([
      apiJson<{ authMode?: string }>("/api/health", { signal: controller.signal }).catch(() => null),
      fetchSessionStatus(controller.signal).catch(() => null),
    ])
      .then(([healthBody, session]) => {
        if (controller.signal.aborted) return;
        setAuthMode(healthBody?.authMode === "DemoBypass" && session?.quota.isBypass ? "DemoBypass" : "Enforced");
        setHasActiveSession(Boolean(session));
        setIsAdminSession(session?.quota.role === "Admin" && !session.quota.isBypass);
        setSessionLabel(session?.quota.label ?? null);
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setAuthMode("Enforced");
          setHasActiveSession(false);
          setIsAdminSession(false);
        }
      });
    return () => controller.abort();
  }, [reloadTick]);

  return {
    authMode,
    isDemoBypass: authMode === "DemoBypass",
    isAdminSession,
    hasActiveSession,
    sessionLabel,
    refreshAuth,
  };
}
