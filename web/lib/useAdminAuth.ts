"use client";

import { useEffect, useState } from "react";
import { API_URL, DEV_ADMIN_KEY } from "./apiOrigin.mjs";

const ADMIN_KEY_STORAGE = "docmind.adminKey";

export type AuthModeState = "loading" | "DemoBypass" | "Enforced";

export function useAdminAuth() {
  const [authMode, setAuthMode] = useState<AuthModeState>("loading");
  const [adminKey, setAdminKeyState] = useState<string>(() => {
    if (typeof window === "undefined") return DEV_ADMIN_KEY;
    return window.sessionStorage.getItem(ADMIN_KEY_STORAGE) ?? DEV_ADMIN_KEY;
  });

  useEffect(() => {
    const controller = new AbortController();
    fetch(`${API_URL}/api/health`, { credentials: "include", signal: controller.signal })
      .then(async (res) => {
        if (!res.ok || controller.signal.aborted) return;
        const body: { authMode?: string } = await res.json().catch(() => ({}));
        if (controller.signal.aborted) return;
        setAuthMode(body.authMode === "Enforced" ? "Enforced" : "DemoBypass");
      })
      .catch(() => {
        if (!controller.signal.aborted) setAuthMode("Enforced");
      });
    return () => controller.abort();
  }, []);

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
    adminKey,
    setAdminKey,
  };
}
