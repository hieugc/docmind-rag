"use client";

import { useEffect } from "react";
import Link from "next/link";
import { useRouter } from "next/navigation";

export default function NotesRedirectPage() {
  const router = useRouter();

  useEffect(() => {
    router.replace("/manage?tab=notes");
  }, [router]);

  return (
    <main className="flex min-h-dvh items-center justify-center bg-background p-6 text-xs text-ws-muted">
      <Link href="/manage?tab=notes" className="underline hover:text-foreground">
        Redirecting to Notes Console…
      </Link>
    </main>
  );
}
