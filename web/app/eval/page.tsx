"use client";

import { useEffect } from "react";
import Link from "next/link";
import { useRouter } from "next/navigation";

export default function EvalRedirectPage() {
  const router = useRouter();

  useEffect(() => {
    router.replace("/manage?tab=eval");
  }, [router]);

  return (
    <main className="flex min-h-dvh items-center justify-center bg-background p-6 text-xs text-ws-muted">
      <Link href="/manage?tab=eval" className="underline hover:text-foreground">
        Redirecting to Evaluation Console…
      </Link>
    </main>
  );
}
