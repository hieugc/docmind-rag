import assert from "node:assert/strict";
import { test } from "node:test";

const origin = "https://api.example.invalid";
process.env.NEXT_PUBLIC_API_URL = origin;
const { apiRequest, failureFrom, jsonBody } = await import("../components/workspace/api.ts");

test("workspace POST preserves origin, cookies, cancellation and unread SSE body", async (t) => {
  const signal = new AbortController().signal;
  const frames = 'data: {"type":"token","delta":"hi"}\n\ndata: {"type":"done"}\n\n';
  const fetch = t.mock.method(globalThis, "fetch", async () =>
    new Response(frames, { headers: { "Content-Type": "text/event-stream" } }));
  const response = await apiRequest("/api/chat/stream", { ...jsonBody({ query: "hi" }), signal });
  const [url, options] = fetch.mock.calls[0].arguments;
  assert.equal(url, origin + "/api/chat/stream");
  assert.equal(options.method, "POST");
  assert.equal(options.credentials, "include");
  assert.equal(options.signal, signal);
  assert.equal(new Headers(options.headers).get("Content-Type"), "application/json");
  assert.deepEqual(JSON.parse(options.body), { query: "hi" });
  assert.equal(response.bodyUsed, false);
  assert.equal(await response.text(), frames);
});

for (const [status, expected] of [[401, /sign in/i], [403, /cannot access/i], [429, /quota/i]]) {
  test(`workspace reports HTTP ${status} and preserves reset time`, async (t) => {
    const resetAtUtc = "2026-12-24T00:00:00Z";
    t.mock.method(globalThis, "fetch", async () => Response.json({ resetAtUtc }, { status }));
    await assert.rejects(apiRequest("/api/chat/stream"), (error) => {
      const failure = failureFrom(error);
      assert.equal(failure.status, status);
      assert.match(failure.message, expected);
      assert.equal(failure.resetAtUtc, resetAtUtc);
      return true;
    });
  });
}

for (const [status, code] of [[409, "session_notebook_mismatch"], [404, "session_unavailable"]]) {
  test(`rejecting a session removes both optimistic turns for ${code}`, async (t) => {
    const { messagesAfterChatError } = await import("../components/workspace/api.ts");
    t.mock.method(globalThis, "fetch", async () => Response.json({ error: "Start a new chat.", code }, { status }));
    const error = await apiRequest("/api/chat/stream").catch((reason) => reason);
    assert.equal(failureFrom(error).message, "Start a new chat.");
    const saved = { id: "saved", content: "original" };
    const optimistic = [saved, { id: "user", content: "rejected" }, { id: "assistant", content: "" }];
    assert.deepEqual(messagesAfterChatError(optimistic, "user", "assistant", error), [saved]);
    const partial = [saved, { id: "assistant", content: "partial answer" }];
    assert.deepEqual(messagesAfterChatError(partial, "user", "assistant", new Error("Interrupted")), partial);
  });
}

test("job polling displays page routes and review count until indexing is ready", async (t) => {
  const { waitForJob } = await import("../components/workspace/api.ts");
  const progress = {
    totalPages: 8,
    processedPages: 3,
    routes: { native: 2, vision: 1 },
    reviewPages: [2],
    layoutStats: { totalRegionsDetected: 12, discardedNoiseRegions: 3, ocrRegionsProcessed: 9, ocrCacheHits: 4, duplicateSegments: 0 },
  };
  const updates = [];
  const fetch = t.mock.method(globalThis, "fetch", async () => Response.json({
    ...progress, status: updates.length ? "Ready" : "Processing",
  }));
  const finalLabel = await waitForJob("job", (value) => updates.push(value), undefined, 2, 0);
  assert.match(updates[0], /3\/8 pages · native 2 · vision 1 · review 1/);
  assert.match(finalLabel, /9 regions/);
  assert.match(finalLabel, /3 noise/);
  assert.match(finalLabel, /4 cached/);
  assert.equal(fetch.mock.calls.length, 2);
  assert.equal(fetch.mock.calls[0].arguments[0], origin + "/api/jobs/job");
  assert.equal(fetch.mock.calls[0].arguments[1].credentials, "include");
});

test("unfinished, failed, or cancelled jobs do not report success", async (t) => {
  const { waitForJob } = await import("../components/workspace/api.ts");
  let job = { status: "Queued" };
  const fetch = t.mock.method(globalThis, "fetch", async () => Response.json(job));
  await assert.rejects(waitForJob("job", () => {}, undefined, 1, 0), /still processing/i);
  job = { status: "Failed", errorMessage: "OCR file limit exceeded." };
  await assert.rejects(waitForJob("job", () => {}, undefined, 1, 0), /OCR file limit/);
  await assert.rejects(waitForJob("job", () => {}, AbortSignal.abort(), 1, 0), { name: "AbortError" });
  assert.equal(fetch.mock.calls.length, 2);
});

test("checkEngineReadiness returns OCR_ENGINE_UNAVAILABLE when /health/ready returns 503", async (t) => {
  const { checkEngineReadiness } = await import("../components/workspace/api.ts");
  t.mock.method(globalThis, "fetch", async () =>
    Response.json({ code: "OCR_ENGINE_UNAVAILABLE", error: "Layout model doclayout_yolo.onnx is missing." }, { status: 503 }));
  const status = await checkEngineReadiness();
  assert.equal(status.ready, false);
  assert.equal(status.code, "OCR_ENGINE_UNAVAILABLE");
  assert.match(status.error, /doclayout_yolo\.onnx/);
});

test("enqueueFilesInQueue isolates single-file 429 failures and runs polling across queued files", async () => {
  const { enqueueFilesInQueue } = await import("../components/workspace/uploadQueue.ts");
  const latestByFile = new Map();
  const settledFiles = [];
  const files = [
    new File(["a"], "one.md", { type: "text/markdown" }),
    new File(["b"], "two.pdf", { type: "application/pdf" }),
    new File(["c"], "three.md", { type: "text/markdown" }),
  ];

  const results = await enqueueFilesInQueue(files, "nb-1", {
    onUpdate: (item) => latestByFile.set(item.fileName, item),
    onSettled: (item) => {
      if (item.status === "ready" || item.status === "failed") settledFiles.push(item.fileName);
    },
    enqueueFile: async (file) => {
      if (file.name === "two.pdf") {
        const err = new Error("Document quota reached (10/10).");
        err.status = 429;
        throw err;
      }
      return { id: `doc-${file.name}`, jobId: `job-${file.name}` };
    },
    pollJob: async (jobId, onProgress) => {
      onProgress("Processing Page 1/2");
      return `Indexed (${jobId})`;
    },
  });

  assert.equal(results.length, 3);
  assert.equal(latestByFile.get("one.md").status, "ready");
  assert.equal(latestByFile.get("two.pdf").status, "failed");
  assert.equal(latestByFile.get("two.pdf").statusCode, 429);
  assert.equal(latestByFile.get("three.md").status, "ready");
  assert.deepEqual(settledFiles.sort(), ["one.md", "three.md", "two.pdf"]);
});

test("authClient sanitizes redirect targets and posts admin/user credentials cleanly", async (t) => {
  const {
    loginWithAdminKey,
    loginWithPassword,
    sanitizeNextPath,
    sanitizeUserNextPath,
  } = await import("../lib/authClient.ts");

  assert.equal(sanitizeNextPath("/manage?tab=settings", "/"), "/manage?tab=settings");
  assert.equal(sanitizeNextPath("//evil.example", "/"), "/");
  assert.equal(sanitizeNextPath("https://evil.example", "/"), "/");
  assert.equal(sanitizeUserNextPath("/manage?tab=accounts"), "/");
  assert.equal(sanitizeUserNextPath("/notes"), "/notes");

  const fetchMock = t.mock.method(globalThis, "fetch", async () =>
    Response.json({ role: "Admin", label: "Admin Workspace" }));
  await loginWithAdminKey("secret-key");
  await loginWithPassword("alice@example.com", "Password123!");

  assert.equal(fetchMock.mock.calls[0].arguments[0], origin + "/api/auth/admin/login");
  assert.equal(fetchMock.mock.calls[0].arguments[1].credentials, "include");
  assert.equal(fetchMock.mock.calls[1].arguments[0], origin + "/api/auth/login");
  assert.deepEqual(JSON.parse(fetchMock.mock.calls[1].arguments[1].body), {
    email: "alice@example.com",
    password: "Password123!",
  });
});
