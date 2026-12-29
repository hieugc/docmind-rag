"use client";

import { useEffect, useRef, useState } from "react";
import { ArrowRight, ArrowUpRight, KeyRound, LogOut, Send } from "lucide-react";
import { PUBLIC_DEMO_EMAIL } from "@/lib/authClient";
import { HttpError } from "@/lib/httpClient";
import { askLibrary, enterLibrary, exitLibrary, librarySession, type LibraryAnswer } from "@/lib/libraryClient";

const titles: Record<string, string> = {
  decree: "Nghị định 141/2026 · PDF",
  freight: "Hóa đơn vận chuyển · PDF",
  packaging: "Chứng nhận bao bì · PDF",
  irs: "Biểu mẫu 1040 · PDF",
  finance: "Báo cáo tài chính · Excel",
  ubl: "Hóa đơn UBL · XML",
};
const examples = [
  ["finance", "Quốc gia nào có doanh số cao nhất?"],
  ["freight", "Mã hóa đơn vận chuyển là gì?"],
  ["packaging", "Tỷ lệ vật liệu tái chế trong bao bì là bao nhiêu?"],
];
const requestLink = "mailto:" + PUBLIC_DEMO_EMAIL + "?subject=" +
  encodeURIComponent("DocMind – Xin mã mời Hỏi đáp tài liệu") + "&body=" +
  encodeURIComponent("Chào Hiếu, mình muốn trải nghiệm Hỏi đáp tài liệu. Bạn gửi giúp mình mã mời thư viện nhé.");

export default function Library() {
  const [active, setActive] = useState<boolean | null>(null);
  const [code, setCode] = useState("");
  const [busy, setBusy] = useState(false);
  const [question, setQuestion] = useState("");
  const [document, setDocument] = useState("");
  const [result, setResult] = useState<LibraryAnswer | null>(null);
  const [error, setError] = useState("");
  const pending = useRef<AbortController | null>(null);
  const editor = useRef<HTMLTextAreaElement>(null);

  useEffect(() => {
    const controller = new AbortController();
    void librarySession(controller.signal).then(session => {
      if (!controller.signal.aborted) setActive(session.active);
    }).catch(err => {
      if (controller.signal.aborted) return;
      setActive(false);
      if (!(err instanceof HttpError && err.status === 401)) setError("Không thể kiểm tra phiên. Vui lòng thử lại.");
    });
    return () => {
      controller.abort();
      pending.current?.abort();
    };
  }, []);

  async function submit(action: "enter" | "exit" | "ask") {
    if (busy) return;
    setBusy(true);
    setError("");
    setResult(null);
    const controller = new AbortController();
    pending.current = controller;
    try {
      if (action === "ask") {
        setResult(await askLibrary(question.trim(), document, controller.signal));
      } else if (action === "enter") {
        await enterLibrary(code.trim());
        setCode("");
        setActive(true);
      } else {
        await exitLibrary();
        setActive(false);
        setQuestion("");
        setDocument("");
      }
    } catch (err) {
      if (controller.signal.aborted) return;
      if (err instanceof HttpError && err.status === 401) {
        setActive(false);
        setCode("");
        setQuestion("");
        setDocument("");
      }
      setError(err instanceof HttpError ? err.message : "Chưa kết nối được thư viện. Vui lòng thử lại.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="mt-7 space-y-6">
      <section className="dm-card flex flex-col gap-4 p-5 shadow-sm sm:p-6">
        {active === null ? <p role="status">Đang kiểm tra phiên…</p> : !active ? (
          <>
            <h2 className="flex items-center gap-2 font-semibold"><KeyRound className="size-4 text-tone-indigo" /> Mã mời thư viện</h2>
            <form className="flex flex-col gap-2 sm:flex-row" onSubmit={e => { e.preventDefault(); void submit("enter"); }}>
              <input aria-label="Mã mời thư viện" value={code} onChange={e => setCode(e.target.value)}
                className="dm-field h-11 flex-1" type="password" autoComplete="one-time-code"
                required maxLength={80} placeholder="Nhập mã bắt đầu bằng dl_" />
              <button className="dm-button dm-primary h-11 px-5 text-sm" disabled={busy || !code.trim()}>
                {busy ? "Đang kiểm tra…" : "Mở thư viện"} <ArrowRight className="size-4" />
              </button>
            </form>
            <p className="text-sm text-ws-muted">Mã thư viện khác với token workspace.{" "}
              <a href={requestLink} className="font-medium text-tone-indigo underline underline-offset-2">Xin mã qua email</a>
            </p>
          </>
        ) : (
          <form className="flex flex-col gap-4" onSubmit={e => { e.preventDefault(); void submit("ask"); }}>
            <div className="flex items-center justify-between gap-2">
              <label htmlFor="library-source" className="text-sm font-semibold">Nguồn tài liệu</label>
              <button type="button" className="flex items-center gap-1.5 text-xs text-ws-muted" disabled={busy} onClick={() => void submit("exit")}>
                <LogOut className="size-4" /> Đăng xuất
              </button>
            </div>
            <select id="library-source" className="dm-field w-full" disabled={busy} value={document}
              onChange={e => { setDocument(e.target.value); setResult(null); }}>
              <option value="">Tất cả tài liệu</option>
              {Object.entries(titles).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
            </select>
            <textarea aria-label="Câu hỏi" ref={editor} className="dm-field min-h-24 resize-y" maxLength={500}
              value={question} disabled={busy} onChange={e => { setQuestion(e.target.value); setResult(null); }}
              placeholder="Bạn muốn tìm hiểu điều gì?" required />
            <div className="flex flex-wrap items-center justify-between gap-3">
              <span className="text-xs text-ws-muted">Tối đa 20 câu/ngày cho mỗi mã</span>
              <button className="dm-button dm-primary h-10 px-4 text-sm" disabled={busy || !question.trim()}>
                {busy ? "Đang xử lý…" : "Gửi câu hỏi"} <Send className="size-4" />
              </button>
            </div>
          </form>
        )}
        {error && <p role="alert" className="text-sm text-tone-rose">{error}</p>}
      </section>
      {result && (
        <section className="dm-card space-y-4 p-5 sm:p-6">
          <h2 className="font-semibold">Câu trả lời</h2>
          <p role="status" className="whitespace-pre-wrap text-sm leading-6 wrap-anywhere">{result.answer}</p>
          {result.sources.map((source, i) => (
            <details key={i} className="border-t border-ws-line pt-3 text-sm">
              <summary className="cursor-pointer font-medium text-tone-indigo">[{i + 1}] {titles[source.document]} · {source.location}</summary>
              <p className="mt-2 leading-6 text-ws-muted wrap-anywhere">{source.content}</p>
            </details>
          ))}
          <p className="text-xs text-ws-muted">Dữ liệu mẫu có thể có lỗi nhận dạng. Hãy kiểm tra nguồn trước khi sử dụng.</p>
        </section>
      )}
      <section>
        <h2 className="mb-2 text-sm font-semibold">Câu hỏi gợi ý</h2>
        {examples.map(([id, question]) => (
          <button key={id} className="flex w-full items-center justify-between gap-4 border-b border-ws-line py-3 text-left text-sm enabled:hover:text-tone-indigo disabled:cursor-default disabled:text-ws-muted"
            disabled={!active || busy} onClick={() => {
              setQuestion(question);
              setDocument(id);
              setResult(null);
              editor.current?.focus();
            }}>
            {question}{active && <ArrowUpRight className="size-4 shrink-0" />}
          </button>
        ))}
      </section>
    </div>
  );
}
