"use client";

import { useCallback, useEffect, useState } from "react";
import { API_URL, DEV_ADMIN_KEY } from "./apiOrigin.mjs";
import { fetchSessionStatus } from "./authClient";

const ADMIN_KEY_STORAGE = "docmind.adminKey";

export type AuthModeState = "loading" | "DemoBypass" | "Enforced";

export function useAdminAuth() {
  const [authMode, setAuthMode] = useState<AuthModeState>("loading");
  const [isAdminSession, setIsAdminSession] = useState(false);
  const [sessionLabel, setSessionLabel] = useState<string | null>(null);
  const [reloadTick, setReloadTick] = useState(0);
  const [adminKey, setAdminKeyState] = useState<string>(() => {
    if (typeof window === "undefined") return DEV_ADMIN_KEY;
    return window.sessionStorage.getItem(ADMIN_KEY_STORAGE) ?? DEV_ADMIN_KEY;
  });

  const refreshAuth = useCallback(() => {
    setReloadTick((tick) => tick + 1);
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    Promise.all([
      fetch(`${API_URL}/api/health`, { credentials: "include", signal: controller.signal }),
      fetchSessionStatus(controller.signal).catch(() => null),
    ])
      .then(async ([healthRes, session]) => {
        if (controller.signal.aborted) return;
        if (healthRes.ok) {
          const body: { authMode?: string } = await healthRes.json().catch(() => ({}));
          if (!controller.signal.aborted) {
            setAuthMode(body.authMode === "Enforced" ? "Enforced" : "DemoBypass");
          }
        }
        if (!controller.signal.aborted) {
          setIsAdminSession(session?.quota.role === "Admin" && !session.quota.isBypass);
          setSessionLabel(session?.quota.label ?? null);
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setAuthMode("Enforced");
          setIsAdminSession(false);
        }
      });
    return () => controller.abort();
  }, [reloadTick]);

  function setAdminKey(next: string) {
    setAdminKeyState(next);
    if (typeof window !== "undefined") {
      if (next) window.sessionStorage.setItem(ADMIN_KEY_STORAGE, next);
      else window.sessionStorage.removeItem(ADMIN_KEY_STORAGE);
    }
  }

  return {
    authMode,
    isDemoBypass: authMode === "DemoBypass",
    isAdminSession,
    sessionLabel,
    adminKey,
    setAdminKey,
    refreshAuth,
  };
}
