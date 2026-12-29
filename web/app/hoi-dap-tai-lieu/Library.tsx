"use client";

import { useEffect, useRef, useState } from "react";
import { ArrowRight, ArrowUpRight, KeyRound, LogOut, MessageSquarePlus, Send, Square } from "lucide-react";
import { PUBLIC_DEMO_EMAIL } from "@/lib/authClient";
import { HttpError } from "@/lib/httpClient";
import { enterLibrary, exitLibrary, librarySession, streamLibrary, type LibraryTurn } from "@/lib/libraryClient";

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
  const [turns, setTurns] = useState<LibraryTurn[]>([]);
  const [draft, setDraft] = useState<LibraryTurn | null>(null);
  const [failed, setFailed] = useState<LibraryTurn | null>(null);
  const log = useRef<HTMLDivElement>(null);
  const follow = useRef(true);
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

  useEffect(() => {
    const thread = log.current;
    const latest = thread?.lastElementChild;
    if (thread && latest && follow.current) {
      thread.scrollTop = thread.scrollHeight - Math.max(thread.clientHeight, latest.clientHeight + 16);
    }
  }, [turns, draft]);

  function reset(nextSource: string) {
    setDocument(nextSource);
    setTurns([]);
    setDraft(null);
    setFailed(null);
    setQuestion("");
    setError("");
    follow.current = true;
  }

  async function submit(action: "enter" | "exit" | "ask") {
    if (pending.current || (action === "ask" && !question.trim())) return;
    setBusy(true);
    setError("");
    setFailed(null);
    const controller = new AbortController();
    pending.current = controller;
    let turn: LibraryTurn = { question: question.trim(), answer: "", sources: [] };
    try {
      if (action === "ask") {
        follow.current = true;
        setDraft(turn);
        setQuestion("");
        await streamLibrary(turn.question, document, turns, controller.signal, event => {
          if (event.type === "sources") turn = { ...turn, sources: event.sources, retrieval: event.retrieval };
          if (event.type === "token") turn = { ...turn, answer: turn.answer + event.delta };
          setDraft(turn);
        });
        if (!controller.signal.aborted) setTurns(current => [...current, turn]);
      } else if (action === "enter") {
        await enterLibrary(code.trim());
        setCode("");
        setActive(true);
      } else {
        await exitLibrary();
        setActive(false);
        reset("");
      }
    } catch (err) {
      if (controller.signal.aborted) return;
      if (err instanceof HttpError && err.status === 401) {
        setActive(false);
        setCode("");
        reset("");
      } else if (action === "ask") {
        setQuestion(turn.question);
        if (turn.sources.length) setFailed({ ...turn, answer: "" });
      }
      setError(err instanceof HttpError ? err.message : "Chưa nhận đủ câu trả lời. Vui lòng thử lại.");
    } finally {
      if (controller.signal.aborted && action === "ask") setQuestion(turn.question);
      pending.current = null;
      setDraft(null);
      setBusy(false);
    }
  }

  return (
    <div className="mt-6 space-y-6">
      <section className="dm-card flex flex-col gap-4 p-4 shadow-sm sm:p-6">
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
          <>
            <div className="flex flex-wrap items-center justify-between gap-3">
              <label htmlFor="library-source" className="text-sm font-semibold">Nguồn tài liệu</label>
              <div className="flex flex-wrap items-center gap-4">
                <button type="button" className="flex items-center gap-1.5 text-xs font-medium text-tone-indigo disabled:opacity-50"
                  disabled={busy} onClick={() => { reset(document); editor.current?.focus(); }}>
                  <MessageSquarePlus className="size-4" /> Hỏi mới
                </button>
                <button type="button" className="flex items-center gap-1.5 text-xs text-ws-muted" disabled={busy} onClick={() => void submit("exit")}>
                  <LogOut className="size-4" /> Đăng xuất
                </button>
              </div>
            </div>
            <select id="library-source" className="dm-field w-full" disabled={busy} value={document}
              onChange={e => reset(e.target.value)}>
              <option value="">Tất cả tài liệu</option>
              {Object.entries(titles).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
            </select>

            {(turns.length > 0 || draft || failed) && (
              <div ref={log} role="log" aria-label="Hội thoại" aria-busy={!!draft}
                className="max-h-[48dvh] space-y-6 overflow-y-auto border-t border-ws-line pt-4 pr-2"
                onScroll={e => {
                  const el = e.currentTarget;
                  follow.current = el.scrollHeight - el.scrollTop - el.clientHeight < 70;
                }}>
                {turns.map((turn, index) => <Exchange key={index} turn={turn} />)}
                {draft && <Exchange turn={draft} pending />}
                {failed && <Exchange turn={failed} />}
              </div>
            )}
            <form className="flex flex-col gap-3" onSubmit={e => { e.preventDefault(); void submit("ask"); }}>
              <textarea aria-label="Câu hỏi" ref={editor} className="dm-field min-h-20 resize-y" maxLength={500}
                value={question} disabled={busy} onChange={e => setQuestion(e.target.value)}
                onKeyDown={e => {
                  if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
                    e.preventDefault();
                    e.currentTarget.form?.requestSubmit();
                  }
                }}
                placeholder={turns.length ? "Hỏi tiếp về câu trả lời trên…" : "Bạn muốn tìm hiểu điều gì?"} required />
              <div className="flex flex-wrap items-center justify-between gap-3">
                <span className="text-xs text-ws-muted">Tối đa 20 câu/ngày cho mỗi mã</span>
                {draft ? (
                  <button key="stop" type="button" className="dm-button h-10 px-4" onClick={() => pending.current?.abort()}>
                    <Square className="size-3" /> Dừng
                  </button>
                ) : (
                  <button key="send" type="submit" className="dm-button dm-primary h-10 px-4 text-sm" disabled={busy || !question.trim()}>
                    {turns.length ? "Gửi tiếp" : "Gửi câu hỏi"} <Send className="size-4" />
                  </button>
                )}
              </div>
            </form>
            <p className="border-t border-ws-line pt-3 text-xs leading-5 text-ws-muted">
              Đổi nguồn, tải lại trang hoặc chọn Hỏi mới để xóa hội thoại. Kiểm tra trích dẫn trước khi dùng câu trả lời.
            </p>
          </>
        )}
        {error && <p role="alert" className="text-sm text-tone-rose">{error}</p>}
      </section>
      {!turns.length && !draft && (
        <section>
          <h2 className="mb-2 text-sm font-semibold">Câu hỏi gợi ý</h2>
          {examples.map(([id, sample]) => (
            <button key={id} className="flex w-full items-center justify-between gap-4 border-b border-ws-line py-3 text-left text-sm enabled:hover:text-tone-indigo disabled:cursor-default disabled:text-ws-muted"
              disabled={!active || busy} onClick={() => {
                reset(id);
                setQuestion(sample);
                editor.current?.focus();
              }}>
              {sample}{active && <ArrowUpRight className="size-4 shrink-0" />}
            </button>
          ))}
        </section>
      )}
    </div>
  );
}

function Exchange({ turn, pending }: { turn: LibraryTurn; pending?: boolean }) {
  const article = useRef<HTMLElement>(null);

  function showSource(index: number) {
    const source = article.current?.querySelectorAll("details")[index];
    if (!source) return;
    source.open = true;
    source.querySelector("summary")?.focus({ preventScroll: true });
    source.scrollIntoView({ block: "nearest" });
  }

  function withCitations(text: string) {
    return text.split(/(\[\d+\]|【\d+】)/).map((part, i) => {
      if (i % 2 === 0) return part;
      const n = Number(part.slice(1, -1));
      if (!turn.sources[n - 1]) return part;
      return (
        <button key={i} type="button" aria-label={`Xem trích dẫn ${n}`}
          className="px-0.5 font-semibold text-tone-indigo hover:underline"
          onClick={() => showSource(n - 1)}>
          [{n}]
        </button>
      );
    });
  }

  return (
    <article ref={article} className="space-y-3 text-sm leading-6">
      <p className="ml-auto w-fit max-w-[90%] rounded-2xl rounded-br-sm bg-primary px-4 py-2 text-white wrap-anywhere">
        {turn.question}
      </p>
      <div className="space-y-2">
        <h2 className="text-xs font-semibold text-tone-indigo">DocMind</h2>
        <p className="whitespace-pre-wrap wrap-anywhere">
          {turn.answer ? turn.answer.split(/(\*\*[^*]+\*\*)/).map((part, i) =>
            i % 2 ? <strong key={i}>{withCitations(part.slice(2, -2))}</strong> : withCitations(part)
          ) : (pending ? (turn.sources.length ? "Đang trả lời…" : "Đang tìm nguồn…") : "Câu trả lời bị gián đoạn.")}
        </p>
        {turn.retrieval?.degraded && (
          <p className="text-xs text-tone-amber">Một phần tìm kiếm không khả dụng. Vui lòng đối chiếu nguồn.</p>
        )}
        {turn.sources.map((source, i) => (
          <details key={i} className="rounded-md border border-ws-line bg-ws-rail px-3 py-1.5 text-xs leading-5">
            <summary className="cursor-pointer font-medium text-tone-indigo">
              [{i + 1}] {titles[source.document]} · {source.location}
            </summary>
            <p className="mt-2 text-ws-muted wrap-anywhere">{source.content}</p>
          </details>
        ))}
      </div>
    </article>
  );
}
