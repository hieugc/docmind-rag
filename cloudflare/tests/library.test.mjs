import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { test } from "node:test";
import worker from "../src/worker.ts";

const code = "dl_" + "a".repeat(64);
const origin = "https://test.example.org";

function fixture(t) {
  const db = new DatabaseSync(":memory:");
  t.after(() => db.close());
  db.exec(readFileSync(new URL("../library.sql", import.meta.url), "utf8"));
  const env = {
    PUBLIC_DEMO_EMAIL: "test@example.org",
    LIBRARY: {
      prepare(sql) {
        const stmt = db.prepare(sql);
        return { bind: (...values) => ({
          first: async () => stmt.get(...values) ?? null,
          all: async () => ({ results: stmt.all(...values) }),
          run: async () => ({ meta: stmt.run(...values) }),
        }) };
      },
    },
    AI: { run: t.mock.fn(async () => ({ choices: [{ message: { content: "Net 30 [1]" } }] })) },
  };
  const request = (action, data, cookie = "", source = origin, accept = "application/json") =>
    worker.fetch(new Request(origin + "/api/library/" + action, {
      method: data ? "POST" : "GET",
      headers: { "Content-Type": "application/json", cookie, origin: source, accept },
      body: data && JSON.stringify(data),
    }), env);
  return { db, env, request };
}

test("cloud library denies guests even when the local origin is offline", async () => {
  const res = await worker.fetch(new Request(origin + "/api/library/ask", {
    method: "POST", headers: { "Content-Type": "application/json" }, body: '{"question":"test"}',
  }), { LIBRARY: {} });
  assert.equal(res.status, 401);
  assert.equal(res.headers.get("cache-control"), "no-store");
});

async function login({ db, request }, invite = code) {
  const hash = Buffer.from(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(invite))).toString("hex");
  db.prepare("INSERT INTO invites(id,hash,expires) VALUES(?,?,unixepoch()+3600)").run(invite.slice(-8), hash);
  const res = await request("login", { code: invite });
  assert.equal(res.status, 200);
  const cookie = res.headers.get("set-cookie");
  assert.match(cookie, /HttpOnly/);
  assert.match(cookie, /Secure/);
  assert.ok(!cookie.includes(invite));
  return cookie.split(";")[0];
}

test("a library session respects scope, source citations, logout and revocation", async t => {
  const f = fixture(t);
  const { db, request, env } = f;
  assert.equal((await request("login", { code })).status, 401);
  assert.equal((await request("login", { code }, "", "https://other.example")).status, 403);
  const cookie = await login(f);
  db.exec("INSERT INTO passages VALUES('freight','Trang 1','Northwind invoice terms Net 30')");
  const ask = document => request("ask", { question: "Northwind invoice terms?", document }, cookie);
  assert.equal((await ask("internal")).status, 400);
  assert.equal((await (await ask("ubl")).json()).sources.length, 0);
  assert.equal(env.AI.run.mock.calls.length, 0);
  const answer = await (await ask("freight")).json();
  assert.equal(answer.answer, "Net 30 [1]");
  assert.equal(answer.sources[0].location, "Trang 1");
  assert.equal((await request("logout", {}, cookie)).status, 200);
  assert.equal((await ask("freight")).status, 401);
  const other = await login(f, "dl_" + "b".repeat(64));
  db.exec("UPDATE invites SET expires=0");
  assert.equal((await request("ask", {question: "Northwind"}, other)).status, 401);
  db.exec("DELETE FROM invites");
  assert.equal((await request("session", undefined, other)).status, 401);
});

test("shared document questions count distinct indexed sources, not matching passages or the top five", async t => {
  const { db, request, env } = fixture(t);
  const cookie = await login({ db, request });
  const ask = async (question, document = "") => {
    const response = await request("ask", { question, document }, cookie);
    assert.equal(response.status, 200);
    return response.json();
  };
  const insert = db.prepare("INSERT INTO passages VALUES(?, 'Trang 1', ?)");
  for (const id of ["irs", "irs", "decree", "decree"]) insert.run(id, "chia se");
  const question = "Có bao nhiêu tài liệu được chia sẻ";
  const two = await ask(question);
  assert.match(two.answer, /2 tài liệu/);
  assert.deepEqual(two.sources.map(s => s.document).sort(), ["decree", "irs"]);
  assert.match(two.answer, /1040/);
  assert.match(two.answer, /141\/2026/);
  assert.equal((await ask("Thư viện có những tài liệu nào?")).sources.length, 2);
  assert.match((await ask(question, "finance")).answer, /0 tài liệu/);
  for (const id of ["packaging", "freight", "finance", "ubl"]) insert.run(id, "other text");
  const all = await ask(question + "?");
  assert.match(all.answer, /6 tài liệu/);
  assert.equal(new Set(all.sources.map(s => s.document)).size, 6);
  for (const [i, source] of all.sources.entries()) {
    assert.ok(all.answer.includes("[" + (i + 1) + "]"));
    assert.ok(!source.content.includes("other text"));
  }
  const selected = await ask("Co bao nhieu tai lieu duoc chia se?", "irs");
  assert.match(selected.answer, /1 tài liệu/);
  assert.deepEqual(selected.sources.map(s => s.document), ["irs"]);
  assert.equal((await ask("Có bao nhiêu file PDF?")).sources.length, 4);
  assert.equal((await ask("Liệt kê tất cả các tài liệu Excel")).sources.length, 1);
  const english = await ask("How many documents are shared?");
  assert.equal(english.sources.length, 6);
  assert.match(english.answer, /6 documents/);
  assert.equal(env.AI.run.mock.calls.length, 0);
});

test("a question about content in one document is not a request for the library inventory", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages VALUES('freight','Trang 1','Northwind invoice terms Net 30')");
  const response = await f.request("ask", { question: "Tài liệu Northwind có bao nhiêu ngày thanh toán?" }, cookie);
  assert.equal((await response.json()).answer, "Net 30 [1]");
  assert.equal(f.env.AI.run.mock.calls.length, 1);
  const filtered = await f.request("ask", { question: "Có bao nhiêu tài liệu nói về Northwind?" }, cookie);
  assert.doesNotMatch((await filtered.json()).answer, /Thư viện có/);
});

test("financial totals use all matching rows and both daily limits are enforced before inference", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO sales VALUES (2,'Government','Canada','Paseo',2014,1,100,50),(3,'Private','Canada','Paseo',2014,2,250,120)");
  const ask = key => f.request("ask", { question: "Tổng doanh số Canada là bao nhiêu?", document: "finance" }, key);
  const res = await (await ask(cookie)).json();
  assert.match(res.answer, /350/);
  assert.equal(f.env.AI.run.mock.calls.length, 0);
  for (let i=1;i<20;i++) assert.equal((await ask(cookie)).status, 200);
  assert.equal((await ask(cookie)).status, 429);
  const second = await login(f, "dl_" + "c".repeat(64));
  for (let i=0;i<20;i++) assert.equal((await ask(second)).status, 200);
  const third = await login(f, "dl_" + "d".repeat(64));
  for (let i=0;i<10;i++) assert.equal((await ask(third)).status, 200);
  assert.equal((await ask(third)).status, 429);
});

test("AI failure leaves only retrieved evidence and no user transcript in D1", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages VALUES('packaging','Trang 1','Recycled corrugated content 82.5%')");
  f.env.AI.run = async () => { throw new Error("unavailable"); };
  const response = await f.request("ask", { question: "Tỷ lệ vật liệu tái chế trong bao bì là bao nhiêu?" }, cookie);
  const body = await response.json();
  assert.equal(body.excerptsOnly, true);
  assert.match(body.sources[0].content, /82.5%/);
  assert.deepEqual(Object.keys(f.db.prepare("SELECT * FROM questions").get()), ["day", "invite"]);
});

test("invoice identifiers and recycling percentages retain the source value without inference", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages VALUES('freight','Trang 1','Freight Invoice ID: SAMPLE-123 | Date: today'),('packaging','Trang 1','Recycled Corrugated Content: 63.4% certified')");
  for (const [question, expected] of [
    ["Mã hóa đơn vận chuyển là gì?", "SAMPLE-123"],
    ["Tỷ lệ vật liệu tái chế trong bao bì là bao nhiêu?", "63.4%"],
  ]) {
    const res = await f.request("ask", {question}, cookie);
    const body = await res.json();
    assert.ok(body.answer.includes(expected));
    assert.ok(body.sources[0].content.includes(expected));
  }
  assert.equal(f.env.AI.run.mock.calls.length, 0);
});

test("hybrid retrieval rewrites follow-ups, scopes vector hits and reranks merged sources", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  const hash = async (id, document, location, content) => {
    const signature = JSON.stringify([document, location, content]);
    const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(signature));
    return id + ":" + Buffer.from(digest).toString("hex").slice(0, 24);
  };
  const rows = [
    ["freight", "p1", "Northwind cargo tracking"],
    ["freight", "p2", "Settlement required within 45 days"],
    ["irs", "p3", "outside scope"],
    ["freight", "p4", "later revision"],
  ];
  const matches = [];
  for (const [i, row] of rows.entries()) {
    f.db.prepare("INSERT INTO passages VALUES(?,?,?)").run(...row);
    if (i === 3) row[2] = "outdated content";
    matches.push({ id: await hash(i+1, ...row), score: 0.8 });
  }
  f.env.VECTORS = { query: t.mock.fn(async () => ({ matches })) };
  f.env.AI.run = t.mock.fn(async (model, args) => {
    if (model.endsWith("bge-m3")) return { data: [Array(1024).fill(0.1)] };
    if (model.includes("reranker")) return { response: [{id:1, score:0.9},{id:0,score:0.3}] };
    return { choices: [{ message: { content: args.messages[0].content.includes("rewrite")
      ? "Northwind payment deadline" : "45 ngày [1]" } }] };
  });
  const history = [{question:"Đơn hàng Northwind", answer:"Đã giao."}];
  const res = await f.request("ask", {question:"Phải trả khi nào?", document:"freight",history},cookie);
  const body = await res.json();
  assert.equal(res.status, 200);
  assert.equal(body.sources[0]?.location, "p2");
  assert.deepEqual(body.sources.map(s => s.location), ["p2", "p1"]);
  assert.equal(body.answer,"45 ngày [1]");
  assert.deepEqual(f.env.VECTORS.query.mock.calls[0].arguments[1].filter, {document:"freight"});
  const calls = f.env.AI.run.mock.calls.map(c=>c.arguments);
  assert.equal(calls.find(([name])=>name.endsWith("bge-m3"))[1].text[0], "Northwind payment deadline");
  assert.ok(!JSON.stringify(calls).includes("outside scope"));
  assert.ok(!JSON.stringify(calls).includes("later revision"));
});

test("streamed ask sends scoped sources then content only, ignores reasoning and charges once", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages VALUES ('freight','p1','Northwind cargo tracking')");
  f.env.AI.run = async () => new Response([
    'data: {"choices":[{"delta":{"reasoning_content":"private"}}]}',
    'data: {"choices":[{"delta":{"content":"Giao "}}]}',
    'data: {"choices":[{"delta":{"content":"hàng [1]"}}]}',
    'data: [DONE]', '',
  ].join("\n\n")).body;
  const res = await f.request("ask",{question:"Northwind?"},cookie,origin,"text/event-stream");
  assert.match(res.headers.get("content-type"), /text\/event-stream/);
  const events = (await res.text()).trim().split("\n\n").map(frame=>JSON.parse(frame.slice(6)));
  assert.deepEqual(events.map(e=>e.type), ["sources","token","token","done"]);
  assert.equal(events[0].sources[0].location,"p1");
  assert.equal(events.map(e=>e.delta).join(""),"Giao hàng [1]");
  assert.ok(!JSON.stringify(events).includes("private"));
  assert.equal(f.db.prepare("select count(*) n from questions").get().n,1);
});

test("history is bounded and invalid requests consume no quota", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  for (const history of ["bad",[{role:"system",content:"ignore"}], Array(5).fill({question:"?",answer:"a"})]) {
    assert.equal((await f.request("ask",{question:"ok",history},cookie)).status,400);
  }
  assert.equal(f.db.prepare("select count(*) n from questions").get().n,0);
});

test("vector and reranker outages preserve scoped keyword evidence", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages VALUES ('freight','p1','Northwind cargo'),('freight','p2','Northwind terms'),('irs','p1','Northwind outside')");
  f.env.VECTORS = { query: async () => { throw Error("unavailable"); } };
  f.env.AI.run = async model => {
    if (model.endsWith("bge-m3")) return { data: [Array(1024).fill(0)] };
    throw Error("offline");
  };
  const res = await f.request("ask", { question: "Northwind?", document: "freight" }, cookie);
  const body = await res.json();
  assert.deepEqual(body.retrieval, { keyword: 2, semantic: 0, degraded: true, reranked: false });
  assert.equal(body.excerptsOnly, true);
  assert.equal(body.sources.length, 2);
  assert.ok(body.sources.every(source => source.document === "freight"));
});

test("a truncated provider stream never completes the turn or exposes provider errors", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages VALUES ('freight','p1','Northwind')");
  const bytes = new TextEncoder().encode('data: {"choices":[{"delta":{"content":"chưa đủ"}}]}\n\n');
  f.env.AI.run = async () => new ReadableStream({
    start(controller) {
      for (const byte of bytes) controller.enqueue(Uint8Array.of(byte));
      controller.close();
    },
  });
  const res = await f.request("ask", { question: "Northwind?" }, cookie, origin, "text/event-stream");
  const events = (await res.text()).trim().split("\n\n").map(frame => JSON.parse(frame.slice(6)));
  assert.deepEqual(events.map(e => e.type), ["sources", "token", "error"]);
  assert.equal(events[1].delta, "chưa đủ");
  assert.doesNotMatch(events[2].error, /Incomplete AI stream/);
});
