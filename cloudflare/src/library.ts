import { answerQuestion, documents } from "./librarySearch.ts";

import { streamQuestion } from "./libraryStream.ts";
import type { Turn } from "./libraryRetrieval.ts";

function isHistory(value: unknown): value is Turn[] {
  return Array.isArray(value) && value.length <= 4 && value.every(turn =>
    typeof turn?.question === "string" && turn.question.length <= 500 &&
    typeof turn?.answer === "string" && turn.answer.length <= 800);
}

const cookieName = "dm_library";
const cookieFlags = "Path=/api/library/; Secure; HttpOnly; SameSite=Strict";

class PayloadTooLargeError extends Error {}

async function readBoundedJson(request: Request, maxBytes: number): Promise<Record<string, unknown> | null> {
  const declared = Number(request.headers.get("Content-Length") ?? 0);
  if (Number.isFinite(declared) && declared > maxBytes) throw new PayloadTooLargeError();
  if (!request.body) return null;
  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel();
      throw new PayloadTooLargeError();
    }
    chunks.push(value);
  }
  const merged = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.byteLength;
  }
  try {
    const parsed = JSON.parse(new TextDecoder().decode(merged));
    return parsed && typeof parsed === "object" && !Array.isArray(parsed)
      ? parsed as Record<string, unknown>
      : null;
  } catch {
    return null;
  }
}

function json(body: unknown, status = 200, cookie?: string) {
  const headers = new Headers({
    "Cache-Control": "no-store",
    "X-Robots-Tag": "noindex",
    "X-Frame-Options": "DENY",
    "X-Content-Type-Options": "nosniff",
    "Referrer-Policy": "no-referrer"
  });
  if (cookie) headers.set("Set-Cookie", cookie);
  return Response.json(body, { status, headers });
}

function unauthorized() {
  return json({ error: "Mã mời thư viện không hợp lệ hoặc đã hết hạn." }, 401);
}

async function digest(value: string) {
  const bytes = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(value));
  return Array.from(new Uint8Array(bytes), byte => byte.toString(16).padStart(2, "0")).join("");
}

async function login(db: D1Database, code: unknown) {
  if (typeof code !== "string" || !/^dl_[a-f0-9]{64}$/.test(code)) return unauthorized();
  const session = crypto.randomUUID();
  const invite = await db.prepare(
    "INSERT INTO sessions(hash,invite,expires) SELECT ?,id,min(expires,unixepoch()+86400) FROM invites WHERE hash=? AND expires>unixepoch() RETURNING expires"
  ).bind(await digest(session), await digest(code)).first();
  if (!invite) return unauthorized();
  return json({ active: true }, 200, `${cookieName}=${session}; Max-Age=86400; ${cookieFlags}`);
}

async function route(request: Request, env: Env) {
  const url = new URL(request.url);
  const action = url.pathname.slice("/api/library/".length);
  if (!["login", "logout", "session", "ask"].includes(action)) return json({}, 404);
  if (request.method !== (action === "session" ? "GET" : "POST")) return json({}, 405);
  const origin = request.headers.get("Origin");
  if (origin && origin !== url.origin) return json({ error: "Yêu cầu khác nguồn." }, 403);

  const db = env.LIBRARY;
  let input: Record<string, unknown> = {};
  if (action !== "session") {
    if (request.headers.get("Content-Type")?.split(";")[0] !== "application/json") return json({}, 415);
    const maxBytes = action === "ask" ? 24576 : 4096;
    let body: Record<string, unknown> | null;
    try {
      body = await readBoundedJson(request, maxBytes);
    } catch (err) {
      if (err instanceof PayloadTooLargeError) return json({}, 413);
      throw err;
    }
    if (!body) return json({}, 400);
    input = body;
  }
  if (action === "login") return login(db, input.code);
  const session = request.headers.get("Cookie")?.split(";").map(c => c.trim())
    .find(c => c.startsWith(cookieName + "="))?.slice(cookieName.length + 1);
  if (!session || session.length !== 36) return unauthorized();
  const hash = await digest(session);
  if (action === "logout") {
    await db.prepare("DELETE FROM sessions WHERE hash=?").bind(hash).run();
    return json({ active: false }, 200, `${cookieName}=; Max-Age=0; ${cookieFlags}`);
  }
  const invite = await db.prepare(
    "SELECT i.id FROM sessions s JOIN invites i ON i.id=s.invite WHERE s.hash=? AND s.expires>unixepoch() AND i.expires>unixepoch()"
  ).bind(hash).first<{ id: string }>();
  if (!invite) return unauthorized();
  if (action === "session") return json({ active: true });

  const question = typeof input.question === "string" ? input.question.trim() : "";
  const document = input.document ?? "";
  if (!question || question.length > 500 || typeof document !== "string" || (document && !documents.includes(document))) {
    return json({ error: "Chọn nguồn hợp lệ và nhập câu hỏi tối đa 500 ký tự." }, 400);
  }
  const history = input.history ?? [];
  if (!isHistory(history)) return json({ error: "Ngữ cảnh hội thoại không hợp lệ." }, 400);
  const turns = history.map(({question, answer}) => ({question, answer}));
  // Record no question text. One write serializes both daily limits across Worker instances.
  const slot = await db.prepare(`INSERT INTO questions(day,invite)
    SELECT date('now'),? WHERE (SELECT count(*) FROM questions WHERE day=date('now')) < 50
    AND (SELECT count(*) FROM questions WHERE day=date('now') AND invite=?) < 20 RETURNING day`)
    .bind(invite.id, invite.id).first();
  if (!slot) return json({ error: "Đã hết lượt hỏi hôm nay. Vui lòng thử lại sau 07:00 giờ Việt Nam." }, 429);
  if (request.headers.get("Accept")?.includes("text/event-stream")) {
    return streamQuestion(env, question, document, turns);
  }
  return json(await answerQuestion(env, question, document, turns));
}

export async function handleLibrary(request: Request, env: Env): Promise<Response> {
  try {
    return await route(request, env);
  } catch {
    return json({ error: "Thư viện tạm thời không phản hồi. Vui lòng thử lại." }, 503);
  }
}
