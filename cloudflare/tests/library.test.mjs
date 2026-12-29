import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { test } from "node:test";
import { normalize } from "../src/libraryOverview.ts";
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
  db.exec("INSERT INTO passages(document,location,content,search_content) VALUES('freight','Trang 1','Northwind invoice terms Net 30','northwind invoice terms net 30')");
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
  const insert = db.prepare("INSERT INTO passages(document,location,content,search_content) VALUES(?, 'Trang 1', ?, ?)");
  for (const id of ["irs", "irs", "decree", "decree"]) insert.run(id, "chia se", "chia se");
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
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES('freight','Trang 1','Northwind invoice terms Net 30','northwind invoice terms net 30')");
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
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES('packaging','Trang 1','Recycled corrugated content 82.5%','recycled corrugated content 82.5%')");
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
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES('freight','Trang 1','Freight Invoice ID: SAMPLE-123 | Date: today','freight invoice id: sample-123 | date: today'),('packaging','Trang 1','Recycled Corrugated Content: 63.4% certified','recycled corrugated content: 63.4% certified')");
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
    f.db.prepare("INSERT INTO passages(document,location,content,search_content) VALUES(?,?,?,?)").run(...row, normalize(row[2]));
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
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES ('freight','p1','Northwind cargo tracking','northwind cargo tracking')");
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
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES ('freight','p1','Northwind cargo','northwind cargo'),('freight','p2','Northwind terms','northwind terms'),('irs','p1','Northwind outside','northwind outside')");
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
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES ('freight','p1','Northwind','northwind')");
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

function overviewFixture(t) {
  const f = fixture(t);
  const insert = f.db.prepare("INSERT INTO passages(document,location,content,search_content) VALUES(?,?,?,?)");
  const ids = ["decree", "finance", "freight", "irs", "packaging", "ubl"];
  for (let n = 0; n < 20; n++) insert.run("decree", "Trang 1", "Mô tả ngắn gọn " + n, normalize("Mô tả ngắn gọn " + n));
  for (const id of ids) insert.run(id, "p2", "Evidence for " + id, normalize("Evidence for " + id));
  f.env.AI.run = t.mock.fn(async (_, args) => {
    const { documents } = JSON.parse(args.messages[1].content);
    const content = documents
      ? JSON.stringify(Object.fromEntries(documents.toReversed().map(d => [d.id, "Summary " + d.id])))
      : "unrelated rewrite";
    return { choices: [{ message: { content } }] };
  });
  return { ...f, ids };
}

test("library overview covers every current document once, even with skewed keyword hits", async t => {
  const f = overviewFixture(t);
  const cookie = await login(f);
  const question = "mô tả ngắn gọn tất cả tài liệu";
  const answer = await (await f.request("ask", { question }, cookie)).json();
  assert.deepEqual(answer.sources.map(s => s.document), f.ids);
  for (const [i, id] of f.ids.entries()) {
    const line = answer.answer.split("\n").find(l => l.startsWith("[" + (i + 1) + "]"));
    assert.ok(line?.includes("Summary " + id));
    assert.match(answer.sources[i].content, new RegExp("Evidence for " + id));
  }
  assert.equal(f.env.AI.run.mock.calls.length, 1);
  f.db.exec("DELETE FROM passages WHERE document='ubl'");
  const prior = [{ question: "Doanh thu?", answer: "10" }];
  const again = await (await f.request("ask", { question, history: prior }, cookie)).json();
  assert.deepEqual(again.sources.map(s => s.document), f.ids.slice(0, 5));
  assert.equal(f.env.AI.run.mock.calls.length, 2);
});

test("follow-ups retain the numbered PDF list, resolve ordinals and respect the selected source", async t => {
  const f = overviewFixture(t);
  const cookie = await login(f);
  const ask = async (question, history = [], document = "") =>
    (await f.request("ask", { question, history, document }, cookie)).json();
  const question = "Liệt kê các tài liệu PDF";
  const history = [{ question, answer: (await ask(question)).answer }];
  const summary = await ask("Mô tả ngắn gọn từng cái", history);
  assert.deepEqual(summary.sources.map(s => s.document), ["decree", "freight", "irs", "packaging"]);
  assert.doesNotMatch(JSON.stringify(f.env.AI.run.mock.calls), /Evidence for (finance|ubl)/);
  history.push({ question: "Mô tả ngắn gọn từng cái", answer: summary.answer });
  assert.deepEqual((await ask("Tài liệu thứ hai nói gì?", history)).sources.map(s => s.document), ["freight"]);
  assert.deepEqual((await ask("Tóm tắt tài liệu số 9", history)).sources, []);
  assert.deepEqual((await ask("Tóm tắt tài liệu thứ 2", history, "irs")).sources, []);
  assert.deepEqual((await ask("Briefly describe all documents", [], "irs")).sources.map(s => s.document), ["irs"]);
  assert.deepEqual((await ask("Tóm tắt tất cả tài liệu XML", history)).sources.map(s => s.document), ["ubl"]);
  assert.equal((await ask("Tóm tắt tất cả tài liệu", history)).sources.length, 6);
  assert.equal((await ask("Có bao nhiêu tài liệu?", history)).sources.length, 6);
});

test("SSE overview keeps verifiable excerpts when generation fails and counts once", async t => {
  const f = overviewFixture(t);
  const cookie = await login(f);
  f.env.AI.run = async () => { throw Error("private upstream error"); };
  const response = await f.request("ask", {question: "Tóm tắt các file Excel"}, cookie, origin, "text/event-stream");
  const frames = (await response.text()).trim().split("\n\n").map(frame => JSON.parse(frame.slice(6)));
  assert.deepEqual(frames.map(e => e.type), ["sources", "token", "done"]);
  assert.deepEqual(frames[0].sources.map(s => s.document), ["finance"]);
  assert.match(frames[1].delta, /Báo cáo tài chính/);
  assert.match(frames[1].delta, /trích đoạn/i);
  assert.doesNotMatch(frames[1].delta, /private upstream/);
  assert.equal(f.db.prepare("SELECT count(*) n FROM questions").get().n, 1);
});

test("an overview preserves the next turn's references even with long or incomplete model output", async t => {
  const f = overviewFixture(t);
  const cookie = await login(f);
  f.env.AI.run = async () => ({ choices: [{ message: { content: JSON.stringify({
    ...Object.fromEntries(f.ids.map(id => [id, "A long description ".repeat(9)])),
    irs: null, ubl: "A fake [8] citation", private: "not in catalog",
  }) } }] });
  const ask = async (question, history = []) => (await f.request("ask", { question, history }, cookie)).json();
  const question = "Tóm tắt từng tài liệu";
  const { answer, sources } = await ask(question);
  assert.equal(sources.length, 6);
  assert.ok(answer.length <= 800);
  assert.doesNotMatch(answer, /fake|not in catalog/);
  assert.match(answer, /Evidence for ubl/);
  const history = [{ question, answer }];
  assert.deepEqual((await ask("Mô tả tài liệu thứ 6", history)).sources.map(s => s.document), ["ubl"]);
  assert.deepEqual((await ask("Tài liệu đó nói về gì?", history)).sources, []);
  assert.deepEqual((await ask("Mô tả ngắn gọn", history)).sources.map(s => s.document), f.ids);
});

test("specific questions with summary language keep the detailed query path", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  f.db.exec("INSERT INTO passages(document,location,content,search_content) VALUES ('freight','p1','Northwind terms Net 30','northwind terms net 30'),('irs','p1','Tax form','tax form')");
  const question = "Tóm tắt điều khoản thanh toán của Northwind trong tất cả tài liệu";
  const body = await (await f.request("ask", { question }, cookie)).json();
  assert.equal(body.answer, "Net 30 [1]");
  assert.deepEqual(body.sources.map(s => s.document), ["freight"]);
});

test("an implicit group and a short numbered follow-up keep the prior subset", async t => {
  const f = overviewFixture(t);
  const cookie = await login(f);
  const ask = async (question, history = []) => (await f.request("ask", { question, history }, cookie)).json();
  const question = "Liệt kê tài liệu PDF";
  const history = [{ question, answer: (await ask(question)).answer }];
  for (const follow of ["Tóm tắt những tài liệu trên", "Mô tả tất cả", "Tóm tắt chúng"]) {
    assert.deepEqual((await ask(follow, history)).sources.map(s => s.document), ["decree", "freight", "irs", "packaging"]);
  }
  assert.deepEqual((await ask("Còn tài liệu thứ 2 thì sao?", history)).sources.map(s => s.document), ["freight"]);
});

test("Vietnamese đ/Đ FTS5 lexical search finds accented decree passages", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  const text = "Nghị định 141/2026 về hóa đơn điện tử và đồng Việt Nam";
  f.db.prepare("INSERT INTO passages(document,location,content,search_content) VALUES(?,?,?,?)")
    .run("decree", "Trang 1", text, normalize(text));
  const body = await (await f.request("ask", { question: "điện đồng" }, cookie)).json();
  assert.equal(body.retrieval.keyword, 1);
  assert.equal(body.sources[0].document, "decree");
});

test("Mục 1 and Tóm tắt Điều 5 route to detail retrieval, and English 'my' does not match Mỹ", async t => {
  const f = overviewFixture(t);
  const cookie = await login(f);
  const text = "Nghị định 141 Mục 1 Điều 5 quy định hóa đơn điện tử unrelated rewrite";
  f.db.prepare("INSERT INTO passages(document,location,content,search_content) VALUES(?,?,?,?)")
    .run("decree", "Trang 2", text, normalize(text));
  const ask = async (question, history = []) => (await f.request("ask", { question, history }, cookie)).json();
  const listAnswer = (await ask("Liệt kê tài liệu")).answer;
  const history = [{ question: "Liệt kê tài liệu", answer: listAnswer }];

  const muc1 = await ask("Mục 1 của Nghị định 141 nói về gì?", history);
  assert.equal(muc1.sources[0].document, "decree");
  assert.equal(muc1.answer, "unrelated rewrite");

  const dieu5 = await ask("Tóm tắt Điều 5 của Nghị định 141", history);
  assert.equal(dieu5.sources[0].document, "decree");
  assert.equal(dieu5.answer, "unrelated rewrite");

  f.db.exec("INSERT INTO sales VALUES(1,'Government','Canada','Paseo',2025,10,100,20),(2,'Government','United States of America','Paseo',2025,10,999,200)");
  const canada = await ask("What are my sales in Canada?");
  assert.match(canada.answer, /Canada/);
  assert.doesNotMatch(canada.answer, /United States of America/);
});

test("streamed request body exceeding 24 KiB without Content-Length returns 413", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  const bigQuestion = "x".repeat(25000);
  const payload = JSON.stringify({ question: bigQuestion });
  const stream = new ReadableStream({
    start(c) {
      c.enqueue(new TextEncoder().encode(payload));
      c.close();
    },
  });
  const res = await worker.fetch(new Request(origin + "/api/library/ask", {
    method: "POST",
    headers: { "Content-Type": "application/json", cookie, origin },
    body: stream,
    duplex: "half",
  }), f.env);
  assert.equal(res.status, 413);
});

test("orphan Vectorize hit sharing a rowid does not overwrite a valid signature", async t => {
  const f = fixture(t);
  const cookie = await login(f);
  const doc = "freight";
  const loc = "Trang 1";
  const content = "Northwind invoice terms Net 30";
  f.db.prepare("INSERT INTO passages(document,location,content,search_content) VALUES(?,?,?,?)")
    .run(doc, loc, content, normalize(content));
  const row = f.db.prepare("SELECT rowid AS id FROM passages LIMIT 1").get();
  const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(JSON.stringify([doc, loc, content])));
  const validSig = Array.from(new Uint8Array(hash, 0, 12), b => b.toString(16).padStart(2, "0")).join("");
  const orphanSig = "0".repeat(24);
  f.env.AI = {
    run: async (model) => {
      if (model === "@cf/baai/bge-m3") return { data: [Array(1024).fill(0.1)] };
      return { choices: [{ message: { content: "Net 30 [1]" } }] };
    },
  };
  f.env.VECTORS = {
    query: async () => ({
      matches: [
        { id: `${row.id}:${validSig}`, score: 0.9 },
        { id: `${row.id}:${orphanSig}`, score: 0.95 },
      ],
    }),
  };
  const res = await (await f.request("ask", { question: "unmatchedkeywordquery" }, cookie)).json();
  assert.equal(res.retrieval.keyword, 0);
  assert.equal(res.retrieval.semantic, 1);
  assert.equal(res.sources.length, 1);
  assert.equal(res.sources[0].document, doc);
  assert.equal(res.sources[0].location, loc);
});
