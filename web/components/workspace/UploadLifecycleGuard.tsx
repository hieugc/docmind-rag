"use client";

import { useEffect } from "react";
import { useActiveUploadCount } from "./useGlobalUploadQueue";

export function UploadLifecycleGuard() {
  const activeCount = useActiveUploadCount();

  useEffect(() => {
    if (activeCount <= 0) return;

    const handleBeforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      event.returnValue = "";
    };

    window.addEventListener("beforeunload", handleBeforeUnload);
    return () => {
      window.removeEventListener("beforeunload", handleBeforeUnload);
    };
  }, [activeCount]);

  return null;
}
