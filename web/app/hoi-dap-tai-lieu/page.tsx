import type { Metadata } from "next";
import Link from "next/link";
import { ArrowLeft, BookOpen } from "lucide-react";
import Library from "./Library";

export const metadata: Metadata = {
  title: "Hỏi đáp tài liệu AI | DocMind",
  description: "Đặt câu hỏi bằng tiếng Việt trên tài liệu PDF, Excel và XML có sẵn. Xem câu trả lời kèm trích dẫn từ thư viện mẫu DocMind, không cần tải tệp lên.",
  alternates: { canonical: "https://docmind-rag.hieu-phamgc.workers.dev/hoi-dap-tai-lieu" },
};

export default function LibraryPage() {
  return (
    <main lang="vi" className="min-h-dvh bg-ws-rail text-foreground">
      <header className="border-b border-ws-line bg-ws-card">
        <div className="mx-auto flex max-w-4xl items-center justify-between gap-3 px-5 py-4">
          <span className="flex items-center gap-2 font-semibold tracking-tight">
            <span className="dm-brand size-8"><BookOpen className="size-4" /></span>DocMind
          </span>
          <Link href="/login" className="inline-flex items-center gap-1.5 text-xs font-medium text-ws-muted hover:text-foreground">
            <ArrowLeft className="size-4" /> Đăng nhập workspace
          </Link>
        </div>
      </header>
      <div className="mx-auto max-w-3xl px-5 py-10 sm:py-16">
        <h1 className="text-3xl font-semibold tracking-tight sm:text-4xl">Hỏi đáp tài liệu</h1>
        <p className="mt-3 max-w-xl text-sm leading-6 text-ws-muted sm:text-base">
          Hỏi AI về 6 tài liệu PDF, Excel và XML có sẵn. Đối chiếu câu trả lời với trích dẫn từ từng nguồn.
        </p>
        <Library />
      </div>
    </main>
  );
}
