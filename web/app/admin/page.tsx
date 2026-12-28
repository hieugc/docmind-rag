"use client";

import { useEffect } from "react";
import Link from "next/link";
import { useRouter } from "next/navigation";

export default function AdminRedirectPage() {
  const router = useRouter();

  useEffect(() => {
    router.replace("/manage?tab=accounts");
  }, [router]);

  return (
    <main className="flex min-h-dvh items-center justify-center bg-background p-6 text-xs text-ws-muted">
      <Link href="/manage?tab=accounts" className="underline hover:text-foreground">
        Redirecting to Management Console…
      </Link>
    </main>
  );
}
