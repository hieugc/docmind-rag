"use client";

import { useState } from "react";
import { useRouter } from "next/navigation";
import { useActiveUploadCount } from "@/components/workspace/useGlobalUploadQueue";
import { logoutSession } from "@/lib/authClient";

export function useGuardedSignOut(redirectPath: string) {
  const router = useRouter();
  const activeUploadCount = useActiveUploadCount();
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [signingOut, setSigningOut] = useState(false);

  async function confirmSignOut() {
    setSigningOut(true);
    try {
      await logoutSession().catch(() => {});
      router.push(redirectPath);
    } finally {
      setSigningOut(false);
      setConfirmOpen(false);
    }
  }

  function requestSignOut() {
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
    requestSignOut,
    cancelSignOut: () => setConfirmOpen(false),
    confirmSignOut: () => void confirmSignOut(),
  };
}
