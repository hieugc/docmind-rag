"use client";

import { useState } from "react";
import { useRouter } from "next/navigation";
import { useActiveUploadCount } from "@/components/workspace/useGlobalUploadQueue";
import { clearSavedWorkspaceState } from "@/components/workspace/sessionRestore";
import { extractErrorMessage, logoutSession } from "@/lib/authClient";

export function useGuardedSignOut(redirectPath: string, onError?: (error: unknown) => void) {
  const router = useRouter();
  const activeUploadCount = useActiveUploadCount();
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [signingOut, setSigningOut] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function confirmSignOut() {
    if (signingOut) return;
    setSigningOut(true);
    setError(null);
    try {
      await logoutSession();
      clearSavedWorkspaceState(typeof window !== "undefined" ? window.sessionStorage : null);
      router.replace(redirectPath);
      router.refresh();
    } catch (err) {
      const message = extractErrorMessage(err, "Sign out failed. Please try again.");
      setError(message);
      onError?.(err);
    } finally {
      setSigningOut(false);
      setConfirmOpen(false);
    }
  }

  function requestSignOut() {
    if (signingOut) return;
    if (activeUploadCount > 0) {
      setConfirmOpen(true);
      return;
    }
    void confirmSignOut();
  }

  return {
    activeUploadCount,
    confirmOpen,
    signingOut,
    error,
    clearError: () => setError(null),
    requestSignOut,
    cancelSignOut: () => setConfirmOpen(false),
    confirmSignOut: () => void confirmSignOut(),
  };
}
