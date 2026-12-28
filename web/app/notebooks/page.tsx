"use client";

import { useEffect } from "react";
import Link from "next/link";
import { useRouter } from "next/navigation";

export default function NotebooksRedirectPage() {
  const router = useRouter();

  useEffect(() => {
    router.replace("/manage?tab=notebooks");
  }, [router]);

  return (
    <main className="flex min-h-dvh items-center justify-center bg-background p-6 text-xs text-ws-muted">
      <Link href="/manage?tab=notebooks" className="underline hover:text-foreground">
        Redirecting to Notebooks Console…
      </Link>
    </main>
  );
}
