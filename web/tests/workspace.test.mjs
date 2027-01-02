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

test("createUploadQueueController runs 1 active FIFO, auto-clears Ready items, keeps Failed, and supports cancel", async () => {
  const { createUploadQueueController, summarizeUploadQueue } = await import("../components/workspace/uploadQueue.ts");

  let releaseFirst;
  const firstStarted = new Promise((resolve) => {
    releaseFirst = resolve;
  });
  let firstGate;
  const unblockFirst = new Promise((resolve) => {
    firstGate = resolve;
  });

  let maxConcurrent = 0;
  let activeNow = 0;
  const startedOrder = [];
  const snapshots = [];
  const settledReady = [];

  const controller = createUploadQueueController({
    autoClearDelayMs: 25,
    onChange: (items) => {
      snapshots.push(items.map((i) => ({ id: i.id, fileName: i.fileName, status: i.status, statusCode: i.statusCode })));
    },
    onFileSettled: (item) => {
      if (item.status === "ready") settledReady.push(item.fileName);
    },
    enqueueFile: async (file) => {
      activeNow++;
      maxConcurrent = Math.max(maxConcurrent, activeNow);
      startedOrder.push(file.name);
      if (file.name === "1-first.md") {
        releaseFirst();
        await unblockFirst;
      }
      if (file.name === "2-fail.pdf") {
        activeNow--;
        const err = new Error("Document limit reached (10/10).");
        err.status = 429;
        throw err;
      }
      return { id: `doc-${file.name}`, jobId: `job-${file.name}` };
    },
    pollJob: async (jobId) => {
      activeNow--;
      return `Indexed (${jobId})`;
    },
  });

  const f1 = new File(["1"], "1-first.md", { type: "text/markdown" });
  const f2 = new File(["2"], "2-fail.pdf", { type: "application/pdf" });
  const f3 = new File(["3"], "3-cancel.md", { type: "text/markdown" });
  const f4 = new File(["4"], "4-last.md", { type: "text/markdown" });

  const runPromise = controller.enqueue([f1, f2, f3], "nb-1");
  await firstStarted;

  // Drop 4th file while #1 is still uploading/active and cancel #3 while it is queued.
  void controller.enqueue([f4], "nb-1");
  const midItems = controller.getItems();
  assert.equal(midItems.length, 4);
  const midSummary = summarizeUploadQueue(midItems);
  assert.equal(midSummary.active, 1);
  assert.equal(midSummary.queued, 3);
  assert.deepEqual(midItems.map((i) => [i.fileName, i.status]), [
    ["1-first.md", "uploading"],
    ["2-fail.pdf", "queued"],
    ["3-cancel.md", "queued"],
    ["4-last.md", "queued"],
  ]);

  const cancelTarget = midItems.find((i) => i.fileName === "3-cancel.md");
  controller.dismissOrCancel(cancelTarget.id);
  assert.equal(summarizeUploadQueue(controller.getItems()).queued, 2);

  firstGate();
  await runPromise;

  // Wait for Ready auto-clear (25ms) to remove 1-first.md and 4-last.md while preserving 2-fail.pdf.
  await new Promise((resolve) => setTimeout(resolve, 60));

  assert.equal(maxConcurrent, 1);
  assert.deepEqual(startedOrder, ["1-first.md", "2-fail.pdf", "4-last.md"]);
  assert.deepEqual(settledReady, ["1-first.md", "4-last.md"]);

  const remaining = controller.getItems();
  assert.equal(remaining.length, 1);
  assert.equal(remaining[0].fileName, "2-fail.pdf");
  assert.equal(remaining[0].status, "failed");
  assert.equal(remaining[0].statusCode, 429);
  controller.dispose();
});

test("reprocessDocument forwards fromStage query and preserves API origin and cookies", async (t) => {
  const api = await import("../components/workspace/api.ts");
  assert.equal(typeof api.reprocessDocument, "function");
  const fetchMock = t.mock.method(globalThis, "fetch", async () =>
    Response.json({ id: "doc-v2", version: 2, jobId: "job-v2", status: "Queued", startStage: "embed" }, { status: 202 }));

  const res = await api.reprocessDocument("doc-v1", "embed");
  assert.equal(res.version, 2);
  assert.equal(res.startStage, "embed");
  const [url, init] = fetchMock.mock.calls[0].arguments;
  assert.equal(url, origin + "/api/documents/doc-v1/reprocess?fromStage=embed");
  assert.equal(init.method, "POST");
  assert.equal(init.credentials, "include");

  const label = api.formatJobProgress({
    status: "Processing",
    currentStage: "Ocr",
    totalPages: 29,
    processedPages: 14,
    stages: {
      render: { status: "Ready", completed: 29, total: 29, cached: 29, durationMs: 12 },
      layout: { status: "Ready", completed: 29, total: 29, cached: 29, durationMs: 25 },
      ocr: { status: "Processing", completed: 14, total: 29, cached: 4, durationMs: 8000 },
      embed: { status: "Pending", completed: 0, total: 0, cached: 0, durationMs: 0 },
    },
  });
  assert.match(label, /OCR/i);
  assert.match(label, /14\/29/);
});

test("waitForJob without explicit finite cap does not false-fail long local OCR jobs after 150 polls (75s)", async (t) => {
  const { waitForJob } = await import("../components/workspace/api.ts");
  let polls = 0;
  const origSetTimeout = globalThis.setTimeout;
  t.mock.method(globalThis, "fetch", async () => {
    polls += 1;
    if (polls < 165) {
      return Response.json({ status: "Processing", currentStage: "Ocr", totalPages: 4, processedPages: 2 });
    }
    return Response.json({ status: "Ready", currentStage: "Embed", totalPages: 4, processedPages: 4 });
  });
  globalThis.setTimeout = (fn, _ms, ...args) => origSetTimeout(fn, 0, ...args);
  try {
    const label = await waitForJob("job-ewd", () => {});
    assert.match(label, /4\/4/);
    assert.equal(polls, 165);
  } finally {
    globalThis.setTimeout = origSetTimeout;
  }
});

test("dismissWorkspaceDocument sends preserveLogs=true and partitionCitations prioritizes cited indices cleanly", async (t) => {
  const { dismissWorkspaceDocument, partitionCitations } = await import("../components/workspace/api.ts");
  const fetchMock = t.mock.method(globalThis, "fetch", async () => new Response(null, { status: 204 }));
  await dismissWorkspaceDocument("doc-failed-1");
  const [url, init] = fetchMock.mock.calls[0].arguments;
  assert.equal(url, origin + "/api/documents/doc-failed-1?preserveLogs=true");
  assert.equal(init.method, "DELETE");
  assert.equal(init.credentials, "include");

  const citations = Array.from({ length: 207 }, (_, i) => ({
    index: i + 1,
    chunkId: `c-${i + 1}`,
    documentId: "doc-1",
    fileName: "TuringComputing.pdf",
    snippet: `Snippet ${i + 1}`,
    score: 1 - i * 0.001,
  }));
  const partitioned = partitionCitations("See definition in [42] and proof in [199].", citations, 8);
  assert.equal(partitioned.visible.length, 8);
  assert.equal(partitioned.hiddenCount, 199);
  assert.equal(partitioned.visible[0].index, 42);
  assert.equal(partitioned.visible[1].index, 199);
});

test("summarizeEvalCoverage supports both legacy EvalReport JSON and new coverage telemetry", async () => {
  const { summarizeEvalCoverage } = await import("../components/manage/evalSummary.ts");

  const legacy = summarizeEvalCoverage({
    totalQueries: 13,
    cases: [
      { query: "q1", expectedSourceFile: "a.md", hitAtK: true, reciprocalRank: 1, retrievalMs: 10, topSources: ["a.md"], faithfulnessScore: 1, citationAccuracy: 0 },
      { query: "q2", expectedSourceFile: "a.md", hitAtK: true, reciprocalRank: 1, retrievalMs: 12, topSources: ["a.md"], faithfulnessScore: null, citationAccuracy: null },
    ],
  });
  assert.equal(legacy.judgedCases, 1);
  assert.equal(legacy.lowCoverage, true);
  assert.equal(legacy.citationRecall, null);

  const modern = summarizeEvalCoverage({
    totalQueries: 10,
    judgedCases: 10,
    judgeCoverage: 1.0,
    citationRecall: 0.9,
    cases: [],
  });
  assert.equal(modern.judgedCases, 10);
  assert.equal(modern.judgeCoverage, 1.0);
  assert.equal(modern.lowCoverage, false);
  assert.equal(modern.citationRecall, 0.9);
});

test("summarizeAccountTelemetry and updateProvisionedAccount enforce two-way PATCH contract", async (t) => {
  const {
    formatCompactTokens,
    summarizeAccountTelemetry,
    updateProvisionedAccount,
  } = await import("../components/manage/accountUsage.ts");

  assert.equal(formatCompactTokens(0), "0");
  assert.equal(formatCompactTokens(840), "840");
  assert.equal(formatCompactTokens(18400), "18k");
  assert.equal(formatCompactTokens(1_250_000), "1.3M");

  const summary = summarizeAccountTelemetry({
    isRevoked: false,
    expiresAtUtc: "2099-01-01T00:00:00Z",
    requestsUsedToday: 44,
    maxRequestsPerDay: 50,
    maxOcrPagesPerFile: 20,
    maxOcrPagesPerDay: 150,
    maxTotalOcrPages: 100,
    totalOcrPagesUsed: 92,
    usage: {
      ocrPagesToday: 42,
      ocrApiCallsToday: 11,
      ocrInputTokensToday: 12000,
      ocrOutputTokensToday: 6000,
      chatCallsToday: 5,
      chatInputTokensToday: 20000,
      chatOutputTokensToday: 4000,
      embeddingCallsToday: 2,
      embeddingTokensToday: 6000,
      totalOcrApiCalls: 30,
      totalOcrInputTokens: 40000,
      totalOcrOutputTokens: 15000,
      totalChatCalls: 20,
      totalChatInputTokens: 50000,
      totalChatOutputTokens: 12000,
      totalEmbeddingTokens: 18000,
    },
  }, Date.parse("2026-12-26T00:00:00Z"));

  assert.equal(summary.statusKind, "active");
  assert.equal(summary.reqPct, 88);
  assert.equal(summary.apiCallsToday, 18);
  assert.equal(summary.ocrSummary, "OCR: 42/150p today · 92/100p cap");
  assert.equal(summary.tokenSummary, "Tok: 18k OCR · 24k Chat · 6k Emb");
  assert.equal(summary.highUsage, true);

  const disabledSummary = summarizeAccountTelemetry({
    isRevoked: true,
    expiresAtUtc: "2020-01-01T00:00:00Z",
    requestsUsedToday: 0,
    maxRequestsPerDay: 50,
  }, Date.parse("2026-12-26T00:00:00Z"));
  assert.equal(disabledSummary.statusKind, "disabled");

  const calls = [];
  t.mock.method(globalThis, "fetch", async (url, init) => {
    calls.push({ url, init });
    return Response.json({ id: "acc-1", isRevoked: true });
  });

  await updateProvisionedAccount("http://127.0.0.1:5080", "acc-1", {
    isRevoked: true,
    extendHours: 48,
  });
  assert.equal(calls[0].url, "http://127.0.0.1:5080/api/admin/accounts/acc-1");
  assert.equal(calls[0].init.method, "PATCH");
  assert.equal(calls[0].init.credentials, "include");
  assert.equal(new Headers(calls[0].init.headers).get("X-Admin-Key"), null);
  assert.deepEqual(JSON.parse(calls[0].init.body), { isRevoked: true, extendHours: 48 });
});

test("apiJson handles HTTP 204 No Content without throwing JSON parse error", async (t) => {
  const { apiJson } = await import("../components/workspace/api.ts");
  t.mock.method(globalThis, "fetch", async () => new Response(null, { status: 204 }));
  const result = await apiJson("/api/documents/doc-1", { method: "DELETE" });
  assert.equal(result, undefined);
});

test("AudioPlayer surfaces fallbackReason in WebSpeech mode and uses light-dark tokens", async () => {
  const fs = await import("node:fs");
  const player = fs.readFileSync(new URL("../components/workspace/AudioPlayer.tsx", import.meta.url), "utf8");
  assert.match(player, /overview\.fallbackReason/);
  assert.match(player, /text-tone-amber/);
  assert.match(player, /text-tone-indigo/);
  assert.doesNotMatch(player, /text-indigo-400/);
});

test("upload queue persists across route switches, guards unload and logout formally, and formats cited-first references", async () => {
  const fs = await import("node:fs");
  const workspaceHook = fs.readFileSync(new URL("../components/workspace/useWorkspace.ts", import.meta.url), "utf8");
  const notebooksPanel = fs.readFileSync(new URL("../components/manage/NotebooksPanel.tsx", import.meta.url), "utf8");
  const layoutFile = fs.readFileSync(new URL("../app/layout.tsx", import.meta.url), "utf8");
  const homePage = fs.readFileSync(new URL("../app/page.tsx", import.meta.url), "utf8");
  const managePage = fs.readFileSync(new URL("../app/manage/page.tsx", import.meta.url), "utf8");
  const chatPanel = fs.readFileSync(new URL("../components/workspace/ChatWorkspacePanel.tsx", import.meta.url), "utf8");

  assert.doesNotMatch(workspaceHook, /uploadController\.current\?\.dispose\(/);
  assert.doesNotMatch(notebooksPanel, /uploadController\.current\?\.dispose\(/);
  assert.match(workspaceHook, /useGlobalUploadQueue/);
  assert.match(notebooksPanel, /useGlobalUploadQueue/);
  assert.match(layoutFile, /UploadLifecycleGuard/);
  assert.match(homePage, /SignOutConfirmModal/);
  assert.match(managePage, /SignOutConfirmModal/);
  assert.match(chatPanel, /partitionReferencedCitations/);
  assert.match(chatPanel, /formatCitationLabel/);

  const { createGlobalUploadStore } = await import("../components/workspace/uploadQueueStore.ts");
  const { createUploadQueueController } = await import("../components/workspace/uploadQueue.ts");
  const { formatCitationLabel, partitionReferencedCitations } = await import("../components/workspace/api.ts");

  let releaseFirst;
  const firstActive = new Promise((resolve) => {
    releaseFirst = resolve;
  });
  let unblockFirst;
  const firstGate = new Promise((resolve) => {
    unblockFirst = resolve;
  });
  const settledNames = [];
  const store = createGlobalUploadStore(
    (callbacks) => createUploadQueueController({
      autoClearDelayMs: 10,
      onChange: callbacks.onChange,
      onFileSettled: callbacks.onFileSettled,
      enqueueFile: async (file, _nbId, signal) => {
        if (file.name === "1.pdf") {
          releaseFirst();
          await firstGate;
        }
        signal?.throwIfAborted();
        return { id: `doc-${file.name}`, jobId: `job-${file.name}` };
      },
      pollJob: async (jobId) => `Ready (${jobId})`,
    }),
    10,
  );

  let ui1Mounted = true;
  const unsub1 = store.subscribeState(() => {
    if (!ui1Mounted) throw new Error("Unsubscribed view listener should not be invoked.");
  });
  const unsubSettled = store.subscribeSettled((_nbId, item) => {
    settledNames.push(item.fileName);
  });

  const batch = ["1.pdf", "2.pdf", "3.pdf", "4.pdf", "5.pdf"].map(
    (name) => new File(["x"], name, { type: "application/pdf" }),
  );
  const runBatch = store.enqueue("nb-a", batch);
  await firstActive;

  // Simulate navigating away from / to /manage while files #2..#5 stay queued.
  ui1Mounted = false;
  unsub1();
  assert.equal(store.hasActiveUploads(), true);
  assert.equal(store.getAllActiveCount(), 5);
  assert.equal(store.getItems("nb-a").length, 5);

  // Re-subscribe on /manage?tab=notebooks mid-flight, then finish remaining queue items.
  const manageSnapshots = [];
  const unsub2 = store.subscribeState(() => {
    manageSnapshots.push(store.getItems("nb-a").map((i) => `${i.fileName}:${i.status}`));
  });
  unblockFirst();
  await runBatch;
  await new Promise((resolve) => setTimeout(resolve, 35));
  unsub2();
  unsubSettled();

  assert.deepEqual(settledNames, ["1.pdf", "2.pdf", "3.pdf", "4.pdf", "5.pdf"]);
  assert.equal(store.hasActiveUploads(), false);
  assert.equal(store.getAllActiveCount(), 0);
  assert.ok(manageSnapshots.length >= 4);

  // Test stopAll() aborts active transfer and clears pending queued files.
  let abortedObserved = false;
  let releaseHang;
  const hangStarted = new Promise((resolve) => {
    releaseHang = resolve;
  });
  const abortableStore = createGlobalUploadStore((callbacks) => createUploadQueueController({
    autoClearDelayMs: 50,
    onChange: callbacks.onChange,
    onFileSettled: callbacks.onFileSettled,
    enqueueFile: (_file, _nbId, signal) => new Promise((_resolve, reject) => {
      releaseHang();
      signal?.addEventListener("abort", () => {
        abortedObserved = true;
        reject(new DOMException("Aborted", "AbortError"));
      }, { once: true });
    }),
    pollJob: async () => "Ready",
  }), 50);

  const abortedRun = abortableStore.enqueue("nb-b", [
    new File(["1"], "hang.pdf", { type: "application/pdf" }),
    new File(["2"], "queued.pdf", { type: "application/pdf" }),
  ]);
  await hangStarted;
  assert.equal(abortableStore.getAllActiveCount(), 2);
  abortableStore.stopAll();
  await abortedRun;
  assert.equal(abortedObserved, true);
  assert.equal(abortableStore.hasActiveUploads(), false);
  assert.deepEqual(abortableStore.getItems("nb-b"), []);

  // Test cited-first partitionReferencedCitations & filename-aware formatCitationLabel.
  const all9 = Array.from({ length: 9 }, (_, i) => ({
    index: i + 1,
    chunkId: `c-${i + 1}`,
    documentId: "doc-nd141",
    fileName: "01_nghi-dinh-141-2026.pdf",
    pageNumber: 1,
    snippet: `Snippet ${i + 1}`,
    score: 0.9 - i * 0.05,
    sourceMeta: i === 1 ? { page: 1, figureIndex: 14 } : { page: 1 },
  }));
  const citedOnly = partitionReferencedCitations("Quy định tại [5] và hoàn thuế [9].", all9);
  assert.deepEqual(citedOnly.visible.map((c) => c.index), [5, 9]);
  assert.equal(citedOnly.uncitedCount, 7);
  assert.equal(citedOnly.hasExplicitCitations, true);
  assert.equal(citedOnly.citedIndices.has(5), true);
  assert.equal(citedOnly.citedIndices.has(2), false);

  const fallback = partitionReferencedCitations("SELECT SUM(Sales) = 100", all9);
  assert.equal(fallback.visible.length, 8);
  assert.equal(fallback.uncitedCount, 1);
  assert.equal(fallback.hasExplicitCitations, false);

  assert.equal(formatCitationLabel(all9[4]), "01_nghi-dinh-141-2026.pdf · p.1");
  assert.equal(formatCitationLabel(all9[1]), "01_nghi-dinh-141-2026.pdf · p.1 · Figure 14");
  assert.equal(formatCitationLabel({
    index: 1, chunkId: "x", documentId: "d2", fileName: "sales.xlsx", snippet: "", score: 1,
    sourceMeta: { sheet: "Sheet1", rowStart: 2, rowEnd: 10 },
  }), "sales.xlsx · Sheet1 · rows 2–10");
  assert.equal(formatCitationLabel({
    index: 1, chunkId: "m", documentId: "d3", fileName: "guide.md", sectionTitle: "Remote Policy", snippet: "", score: 1,
  }), "guide.md · Remote Policy");
});

test("global upload store tracks per-notebook active summaries and headers mount GlobalUploadBadge", async () => {
  const fs = await import("node:fs");
  const homePage = fs.readFileSync(new URL("../app/page.tsx", import.meta.url), "utf8");
  const managePage = fs.readFileSync(new URL("../app/manage/page.tsx", import.meta.url), "utf8");
  const queueHook = fs.readFileSync(new URL("../components/workspace/useGlobalUploadQueue.ts", import.meta.url), "utf8");
  const workspaceHook = fs.readFileSync(new URL("../components/workspace/useWorkspace.ts", import.meta.url), "utf8");
  const notebooksPanel = fs.readFileSync(new URL("../components/manage/NotebooksPanel.tsx", import.meta.url), "utf8");

  assert.match(homePage, /<GlobalUploadBadge\b/);
  assert.match(managePage, /<GlobalUploadBadge\b/);
  assert.match(queueHook, /export function useActiveUploadSummaries/);
  assert.match(workspaceHook, /new URLSearchParams\(window\.location\.search\)\.get\("notebookId"\)/);
  assert.match(notebooksPanel, /initialNotebookId/);

  const { createGlobalUploadStore } = await import("../components/workspace/uploadQueueStore.ts");
  const { createUploadQueueController } = await import("../components/workspace/uploadQueue.ts");

  let releaseAlpha;
  const alphaGate = new Promise((resolve) => {
    releaseAlpha = resolve;
  });
  let releaseAlphaStarted;
  const alphaStarted = new Promise((resolve) => {
    releaseAlphaStarted = resolve;
  });
  let releaseBeta;
  const betaGate = new Promise((resolve) => {
    releaseBeta = resolve;
  });
  let releaseBetaStarted;
  const betaStarted = new Promise((resolve) => {
    releaseBetaStarted = resolve;
  });

  const store = createGlobalUploadStore(
    (callbacks) => createUploadQueueController({
      autoClearDelayMs: 5,
      onChange: callbacks.onChange,
      onFileSettled: callbacks.onFileSettled,
      enqueueFile: async (file, nbId, signal) => {
        if (nbId === "nb-alpha" && file.name === "a1.pdf") {
          releaseAlphaStarted();
          await alphaGate;
        }
        if (nbId === "nb-beta" && file.name === "b1.pdf") {
          releaseBetaStarted();
          await betaGate;
        }
        signal?.throwIfAborted();
        return { id: `doc-${file.name}`, jobId: `job-${file.name}` };
      },
      pollJob: async () => "Ready",
    }),
    5,
  );

  assert.equal(
    typeof store.getActiveUploadSummaries,
    "function",
    "uploadQueueStore must expose getActiveUploadSummaries()",
  );
  assert.deepEqual(store.getActiveUploadSummaries(), []);
  assert.equal(store.getActiveUploadSummaries(), store.getActiveUploadSummaries());

  const runAlpha = store.enqueue(
    "nb-alpha",
    [
      new File(["1"], "a1.pdf", { type: "application/pdf" }),
      new File(["2"], "a2.pdf", { type: "application/pdf" }),
    ],
    "Research Alpha",
  );
  const runBeta = store.enqueue(
    "nb-beta",
    [new File(["3"], "b1.pdf", { type: "application/pdf" })],
    "Beta Docs",
  );

  await Promise.all([alphaStarted, betaStarted]);

  const active = store.getActiveUploadSummaries();
  assert.equal(active.length, 2);
  assert.equal(store.getActiveUploadSummaries(), active);
  assert.equal(active[0].notebookId, "nb-alpha");
  assert.equal(active[0].notebookTitle, "Research Alpha");
  assert.equal(active[0].totalPending, 2);
  assert.equal(active[0].activeCount, 1);
  assert.equal(active[0].queuedCount, 1);
  assert.equal(active[0].currentFileName, "a1.pdf");
  assert.equal(active[1].notebookId, "nb-beta");
  assert.equal(active[1].notebookTitle, "Beta Docs");
  assert.equal(active[1].totalPending, 1);

  releaseAlpha();
  releaseBeta();
  await Promise.all([runAlpha, runBeta]);
  await new Promise((resolve) => setTimeout(resolve, 25));

  assert.deepEqual(store.getActiveUploadSummaries(), []);
  const emptyRef = store.getActiveUploadSummaries();
  assert.equal(store.getActiveUploadSummaries(), emptyRef);
});

test("public demo isolates User vs Admin UI surfaces and surfaces 503 DEMO_OFFLINE cleanly", async (t) => {
  const fs = await import("node:fs");
  const homePage = fs.readFileSync(new URL("../app/page.tsx", import.meta.url), "utf8");
  const managePage = fs.readFileSync(new URL("../app/manage/page.tsx", import.meta.url), "utf8");
  const loginPage = fs.readFileSync(new URL("../app/login/page.tsx", import.meta.url), "utf8");
  const viewerPanel = fs.readFileSync(new URL("../components/workspace/SourceViewerPanel.tsx", import.meta.url), "utf8");

  assert.match(homePage, /const isAdminUser = Boolean\(quota && \(quota\.isBypass \|\| quota\.role === "Admin"\)\)/);
  assert.match(homePage, /<SourceViewerPanel\s+key=\{citation\.documentId\}[^]*isAdmin=\{isAdminUser\}/);
  assert.match(managePage, /if \(!canAccessManage\)/);
  assert.match(loginPage, /allowAdminTab/);
  assert.match(viewerPanel, /isAdmin = true/);
  assert.match(viewerPanel, /if \(!isAdmin \|\| mode !== "pdf" \|\| showsFigure\)/);

  const { isDemoOfflineError, fetchDemoBackendStatus } = await import("../lib/authClient.ts");
  t.mock.method(globalThis, "fetch", async () => Response.json(
    { code: "DEMO_OFFLINE", error: "Origin sleeping", contactEmail: "owner@example.com" },
    { status: 503 },
  ));

  const status = await fetchDemoBackendStatus();
  assert.equal(status.offline, true);
  assert.equal(status.contactEmail, "owner@example.com");

  await assert.rejects(apiRequest("/api/auth/login"), (err) => {
    const info = isDemoOfflineError(err);
    assert.equal(info.offline, true);
    assert.equal(info.contactEmail, "owner@example.com");
    assert.equal(failureFrom(err).code, "DEMO_OFFLINE");
    assert.equal(failureFrom(err).contactEmail, "owner@example.com");
    return true;
  });
});

test("Check again refreshes demo availability without reloading the invite form or redeeming a token", async (t) => {
  const { readFileSync } = await import("node:fs");
  const { fetchDemoBackendStatus } = await import("../lib/authClient.ts");
  let online = false;
  const request = t.mock.method(globalThis, "fetch", async () => online
    ? Response.json({ status: "ok" })
    : Response.json({ code: "DEMO_OFFLINE" }, { status: 503 }));
  assert.equal((await fetchDemoBackendStatus()).offline, true);
  online = true;
  assert.equal((await fetchDemoBackendStatus()).offline, false);
  assert.equal(request.mock.calls.length, 2);
  for (const { arguments: [url, options] } of request.mock.calls) {
    assert.equal(url, origin + "/api/health");
    assert.equal(options.body, undefined);
    assert.equal(options.cache, "no-store");
  }

  const login = readFileSync(new URL("../app/login/page.tsx", import.meta.url), "utf8");
  assert.doesNotMatch(login, /location\.reload\(/);
  assert.match(login, /\bInvited\b/);
});

test("user redirects stay local and avoid management shortcuts", async () => {
  const { sanitizeUserNextPath, sanitizeNextPath } = await import("../lib/authClient.ts");
  for (const path of ["/admin?tab=accounts", "/manage#settings", "/eval", "/notebooks", "/a/../manage", "/%61dmin"]) {
    assert.equal(sanitizeUserNextPath(path), "/", path);
  }
  assert.equal(sanitizeNextPath("/\\example.org"), "/");
  assert.equal(sanitizeUserNextPath("/?notebookId=123"), "/?notebookId=123");
});

test("a live origin with an unavailable OCR engine is not a sleeping demo", async (t) => {
  const { fetchDemoBackendStatus, fetchSessionStatus } = await import("../lib/authClient.ts");
  t.mock.method(globalThis, "fetch", async () => Response.json(
    { code: "OCR_ENGINE_UNAVAILABLE", error: "Missing engine" }, { status: 503 },
  ));
  await assert.rejects(fetchSessionStatus(), { code: "OCR_ENGINE_UNAVAILABLE" });
  assert.equal((await fetchDemoBackendStatus()).offline, false);
});

test("public entry checks the session before mounting workspace and offers manual access by email", async (t) => {
  const { readFileSync } = await import("node:fs");
  const home = readFileSync(new URL("../app/page.tsx", import.meta.url), "utf8");
  const login = readFileSync(new URL("../app/login/page.tsx", import.meta.url), "utf8");
  const { fetchSessionStatus, accessRequestHref } = await import("../lib/authClient.ts");
  const request = t.mock.method(globalThis, "fetch", async () => new Response(null, { status: 401 }));
  assert.equal(await fetchSessionStatus(), null);
  assert.match(home, /fetchSessionStatus\(.*\.signal\)/);
  assert.match(home, /router\.replace\(.*login/);
  assert.match(home, /authorized \? <AuthorizedWorkspace \/> : null/);
  assert.match(login, /href=\{accessRequestHref\(\)\}/);
  assert.match(login, /Request demo access/i);
  const mail = new URL(accessRequestHref());
  assert.equal(mail.protocol, "mailto:");
  assert.equal(mail.pathname, "hieu.phamgc@gmail.com");
  assert.match(mail.searchParams.get("subject"), /DocMind/);
  assert.match(mail.searchParams.get("body"), /preferred time/i);
  assert.equal(request.mock.calls.length, 1);
});

test("library questions use the same origin and never send an invitation to the .NET proxy", async (t) => {
  const { readFileSync } = await import("node:fs");
  const login = readFileSync(new URL("../app/login/page.tsx", import.meta.url), "utf8");
  assert.match(login, /href="\/hoi-dap-tai-lieu"/);
  const { askLibrary } = await import("../lib/libraryClient.ts");
  const request = t.mock.method(globalThis, "fetch", async () => Response.json({answer:"a",sources:[]}));
  await askLibrary("a question", "finance");
  const [url, init] = request.mock.calls[0].arguments;
  assert.equal(url, "/api/library/ask");
  assert.equal(init.credentials, "include");
  assert.deepEqual(JSON.parse(init.body), {question:"a question",document:"finance"});
});

test("library conversation sends bounded history to the same-origin POST stream and rejects incomplete replies", async t => {
  const client = await import("../lib/libraryClient.ts");
  assert.equal(typeof client.streamLibrary, "function");
  const signal = new AbortController().signal;
  const turns = Array.from({length:7},(_,i)=>({question:"Q"+i,answer:"A"+i,sources:[{content:"omitted"}]}));
  const events = [{type:"sources",sources:[]},{type:"token",delta:"Xin chào"},{type:"done"}];
  const fetch = t.mock.method(globalThis, "fetch", async () => new Response(events.map(e=>"data: "+JSON.stringify(e)+"\n\n").join("")));
  const seen = [];
  await client.streamLibrary("còn gì?", "freight", turns, signal, e=>seen.push(e));
  assert.deepEqual(seen, events);
  const [url, init] = fetch.mock.calls[0].arguments;
  assert.equal(url,"/api/library/ask");
  assert.equal(init.method,"POST");
  assert.equal(new Headers(init.headers).get("accept"),"text/event-stream");
  assert.equal(init.signal, signal);
  assert.equal(init.credentials, "include");
  const body=JSON.parse(init.body);
  assert.equal(body.history.length,4);
  assert.deepEqual(body.history[0],{question:"Q3",answer:"A3"});
  events.pop();
  await assert.rejects(client.streamLibrary("test","",[],signal,()=>{}), /interrupted/);
});

test("readChatStream surfaces friendly error on malformed JSON frames and preserves messageId on done", async () => {
  const { readChatStream } = await import("../components/workspace/chatStream.ts");
  const badSse = 'data: {"type":"token","delta":"Hello "}\n\ndata: {broken-json\n\n';
  await assert.rejects(
    readChatStream(new Response(badSse, { headers: { "Content-Type": "text/event-stream" } }), () => {}),
    /malformed stream data/i,
  );
  const goodSse = 'data: {"type":"token","delta":"Hello "}\n\ndata: {"type":"done","messageId":"msg-123"}\n\n';
  const events = [];
  await readChatStream(new Response(goodSse, { headers: { "Content-Type": "text/event-stream" } }), (event) => {
    events.push(event);
  });
  assert.deepEqual(events, [
    { type: "token", delta: "Hello " },
    { type: "done", messageId: "msg-123" },
  ]);
});

test("uploadQueueController isolates onFileSettled errors and allows canceling active uploads", async () => {
  const { createUploadQueueController } = await import("../components/workspace/uploadQueue.ts");
  let latest = [];
  let releaseFirst;
  const firstStarted = new Promise((resolve) => {
    releaseFirst = resolve;
  });
  let abortedFirst = false;

  const controller = createUploadQueueController({
    autoClearDelayMs: 60_000,
    onChange: (items) => { latest = items; },
    onFileSettled: async () => { throw new Error("UI refresh failed"); },
    enqueueFile: async (file, _nb, signal) => {
      if (file.name === "a.pdf") {
        signal?.addEventListener("abort", () => { abortedFirst = true; }, { once: true });
        releaseFirst();
        await new Promise((_, reject) => {
          signal?.addEventListener("abort", () => reject(new DOMException("Aborted", "AbortError")), { once: true });
        });
      }
      return { id: "doc-b", status: "Ready" };
    },
    pollJob: async () => "Ready",
  });

  const fileA = new File(["a"], "a.pdf", { type: "application/pdf" });
  const fileB = new File(["b"], "b.pdf", { type: "application/pdf" });
  const drainPromise = controller.enqueue([fileA, fileB], "nb-1");
  await firstStarted;
  const activeItem = latest.find((item) => item.fileName === "a.pdf");
  assert.equal(activeItem?.status, "uploading");
  controller.dismissOrCancel(activeItem.id);
  await drainPromise;

  assert.equal(abortedFirst, true);
  assert.equal(latest.some((item) => item.fileName === "a.pdf"), false);
  const bItem = latest.find((item) => item.fileName === "b.pdf");
  assert.equal(bItem?.status, "ready");
  controller.dispose();
});

test("uploadQueueController polls processing jobs concurrently without blocking subsequent uploads", async () => {
  const { createUploadQueueController } = await import("../components/workspace/uploadQueue.ts");
  let latest = [];
  let releasePollA;
  const pollAStarted = new Promise((resolve) => {
    releasePollA = resolve;
  });
  let resolvePollA;
  let uploadedBWhileAPolling = false;

  const controller = createUploadQueueController({
    autoClearDelayMs: 60_000,
    onChange: (items) => { latest = items; },
    enqueueFile: async (file) => {
      if (file.name === "b.pdf") {
        uploadedBWhileAPolling = latest.some((item) => item.fileName === "a.pdf" && item.status === "processing");
        return { id: "doc-b", status: "Ready" };
      }
      return { id: "doc-a", jobId: "job-a", status: "Queued" };
    },
    pollJob: async () => {
      releasePollA();
      await new Promise((resolve) => {
        resolvePollA = resolve;
      });
      return "Ready";
    },
  });

  const fileA = new File(["a"], "a.pdf", { type: "application/pdf" });
  const fileB = new File(["b"], "b.pdf", { type: "application/pdf" });
  const drainPromise = controller.enqueue([fileA, fileB], "nb-1");
  await pollAStarted;
  // Wait a microtask so file B finishes uploading while file A is still polling.
  await new Promise((resolve) => setTimeout(resolve, 10));
  assert.equal(uploadedBWhileAPolling, true);
  assert.equal(latest.find((item) => item.fileName === "b.pdf")?.status, "ready");
  resolvePollA();
  await drainPromise;
  assert.equal(latest.find((item) => item.fileName === "a.pdf")?.status, "ready");
  controller.dispose();
});

test("chat feedback contract uses vote field matching FeedbackEndpoints", async () => {
  const { readFileSync } = await import("node:fs");
  const useWorkspaceSource = readFileSync(new URL("../components/workspace/useWorkspace.ts", import.meta.url), "utf8");
  const panelSource = readFileSync(new URL("../components/workspace/ChatWorkspacePanel.tsx", import.meta.url), "utf8");
  assert.match(useWorkspaceSource, /jsonBody\(\{\s*vote\s*\},\s*"PUT"\)/);
  assert.doesNotMatch(useWorkspaceSource, /updated\.rating|jsonBody\(\{\s*rating\s*\}/);
  assert.match(panelSource, /message\.feedback\?\.vote === "up"/);
  assert.doesNotMatch(panelSource, /message\.feedback\?\.rating/);
});

test("SourceViewerPanel previews image uploads inline and ChatWorkspacePanel collapses Rewritten Query by default", async () => {
  const { readFileSync } = await import("node:fs");
  const viewerSource = readFileSync(new URL("../components/workspace/SourceViewerPanel.tsx", import.meta.url), "utf8");
  const panelSource = readFileSync(new URL("../components/workspace/ChatWorkspacePanel.tsx", import.meta.url), "utf8");
  assert.match(viewerSource, /export type ViewerKind =[^;\n]*"image"/);
  assert.match(viewerSource, /mode === "image"/);
  assert.doesNotMatch(panelSource, /<details\s+open\b[^>]*>[\s\S]*?Rewritten Query/);
});

test("validateUploadFiles enforces 13 shared extensions, non-zero size, and max byte cap", async () => {
  const { ACCEPTED_UPLOAD_EXTENSIONS, validateUploadFiles } = await import("../components/workspace/notebookUpload.ts");
  assert.equal(ACCEPTED_UPLOAD_EXTENSIONS.length, 13);
  assert.ok(ACCEPTED_UPLOAD_EXTENSIONS.includes(".doc"));
  assert.ok(ACCEPTED_UPLOAD_EXTENSIONS.includes(".xml"));

  const okFile = new File(["hello"], "spec.xml", { type: "application/xml" });
  const emptyFile = new File([], "empty.pdf", { type: "application/pdf" });
  const badExt = new File(["binary"], "malware.exe", { type: "application/octet-stream" });
  const tooBig = new File(["x".repeat(2048)], "huge.txt", { type: "text/plain" });

  const res = validateUploadFiles([okFile, emptyFile, badExt, tooBig], 1024);
  assert.deepEqual(res.valid.map((f) => f.name), ["spec.xml"]);
  assert.equal(res.rejected.length, 3);
  assert.match(res.rejected[0].reason, /empty/i);
  assert.match(res.rejected[1].reason, /unsupported/i);
  assert.match(res.rejected[2].reason, /limit/i);
});

test("markdownParser parses headings, tables, code blocks, lists, citations, and strips XSS/images safely", async () => {
  const { parseInlineTokens, parseMarkdownBlocks } = await import("../components/workspace/markdownParser.ts");

  const md = [
    "## Summary",
    "",
    "| Item | Price |",
    "| --- | --- |",
    "| Pipe | 100 [1] |",
    "",
    "```sql",
    "SELECT * FROM quotes;",
    "```",
    "",
    "- First point **bold**",
    "- [Click](javascript:alert(1)) and ![tracker](https://evil.test/p.png)",
  ].join("\n");

  const blocks = parseMarkdownBlocks(md);
  assert.equal(blocks[0].type, "heading");
  assert.equal(blocks[1].type, "table");
  assert.deepEqual(blocks[1].headers, ["Item", "Price"]);
  assert.deepEqual(blocks[1].rows, [["Pipe", "100 [1]"]]);
  assert.equal(blocks[2].type, "code");
  assert.equal(blocks[3].type, "ul");

  const unsafeTokens = parseInlineTokens("[Click](javascript:alert(1)) ![track](https://evil.test/p.png) <script>alert(1)</script> [2]");
  assert.equal(unsafeTokens.some((t) => t.type === "link"), false);
  assert.equal(unsafeTokens.some((t) => t.type === "citation" && t.index === 2), true);
  assert.equal(unsafeTokens.some((t) => t.type === "text" && t.text.includes("[Image: track]")), true);
});

test("Wave 5 UI guardrails: IME composition, visibility polling, Cross-Encoder + Feedback Triage, and confirmReindex", async () => {
  const { readFileSync } = await import("node:fs");
  const chatPanel = readFileSync(new URL("../components/workspace/ChatWorkspacePanel.tsx", import.meta.url), "utf8");
  const useWs = readFileSync(new URL("../components/workspace/useWorkspace.ts", import.meta.url), "utf8");
  const nbPanel = readFileSync(new URL("../components/manage/NotebooksPanel.tsx", import.meta.url), "utf8");
  const evalPanel = readFileSync(new URL("../components/manage/EvalPanel.tsx", import.meta.url), "utf8");
  const routingSec = readFileSync(new URL("../components/manage/settings/AiRoutingSection.tsx", import.meta.url), "utf8");
  const nextCfg = readFileSync(new URL("../next.config.ts", import.meta.url), "utf8");
  const invitePage = readFileSync(new URL("../app/invite/page.tsx", import.meta.url), "utf8");

  assert.match(chatPanel, /isComposing/);
  assert.match(chatPanel, /CitedMarkdown/);
  assert.match(chatPanel, /ttftMs/);
  assert.match(useWs, /document\.hidden/);
  assert.match(useWs, /catch \(error\)/);
  assert.match(nbPanel, /document\.hidden/);
  assert.doesNotMatch(evalPanel, /LlmReranker/);
  assert.match(evalPanel, /Cross-Encoder/);
  assert.match(evalPanel, /FullPipeline/);
  assert.match(evalPanel, /\/api\/eval\/run\/stream/);
  assert.match(evalPanel, /\/api\/chat\/feedback/);
  assert.match(evalPanel, /\/api\/eval\/feedback\/run/);
  assert.match(routingSec, /confirmReindex/);
  assert.match(routingSec, /Re-embed Pending/);
  assert.match(nextCfg, /X-Frame-Options/);
  assert.doesNotMatch(invitePage, /Single-use credential/);
});

test("L4 logoutSession uses keepalive and useGuardedSignOut surfaces logout failure instead of swallowing", async () => {
  const { readFileSync } = await import("node:fs");
  const { logoutSession } = await import("../lib/authClient.ts");
  const guardedHook = readFileSync(new URL("../components/auth/useGuardedSignOut.ts", import.meta.url), "utf8");

  const calls = [];
  const origFetch = globalThis.fetch;
  globalThis.fetch = async (url, init) => {
    calls.push({ url: String(url), init });
    return new Response(null, { status: 204 });
  };
  try {
    await logoutSession();
  } finally {
    globalThis.fetch = origFetch;
  }

  assert.equal(calls.length, 1);
  assert.match(calls[0].url, /\/api\/auth\/logout$/);
  assert.equal(calls[0].init?.method, "POST");
  assert.equal(calls[0].init?.keepalive, true);
  assert.doesNotMatch(guardedHook, /logoutSession\(\)\.catch\(\(\)\s*=>\s*\{\}\)/);
});

test("Batch 3 UX fixes: Markdown hr/br/ol merge & start, Stop/Send keys, Admin redirect, and collapsed uncited fallback", async () => {
  const { readFileSync } = await import("node:fs");
  const { parseInlineTokens, parseMarkdownBlocks } = await import("../components/workspace/markdownParser.ts");

  const md = [
    "| Function | Details |",
    "| --- | --- |",
    "| GOVERN | - Policy<br>- Audit<br/>- Review |",
    "",
    "---",
    "",
    "1. First item",
    "",
    "2. Second item",
    "",
    "3. Third item",
    "",
    "5. Continuing from five",
  ].join("\n");

  const blocks = parseMarkdownBlocks(md);
  assert.equal(blocks[0].type, "table");
  assert.equal(blocks[1].type, "hr");
  assert.equal(blocks[2].type, "ol");
  assert.equal(blocks[2].start, 1);
  assert.deepEqual(blocks[2].items, ["First item", "Second item", "Third item", "Continuing from five"]);

  const cellTokens = parseInlineTokens("- Policy<br>- Audit<br/>- Review");
  assert.equal(cellTokens.filter((t) => t.type === "br").length, 2);
  assert.equal(cellTokens.some((t) => t.type === "text" && t.text.includes("<br")), false);

  const chatPanel = readFileSync(new URL("../components/workspace/ChatWorkspacePanel.tsx", import.meta.url), "utf8");
  const loginPage = readFileSync(new URL("../app/login/page.tsx", import.meta.url), "utf8");
  assert.match(chatPanel, /key="chat-stop-btn"/);
  assert.match(chatPanel, /key="chat-send-btn"/);
  assert.match(chatPanel, /Show retrieved sources/);
  assert.match(loginPage, /window\.location\.assign\(sanitizeNextPath\(nextPath, "\/manage"\)\)/);
});

test("Phase 3 Admin OCR Inspector & Notebook Agent Prompt contracts", async (t) => {
  const {
    adminApproveDocument,
    adminRejectDocument,
    adminSaveChunk,
    buildPipelineStages,
    fetchInspectorDocuments,
  } = await import("../components/manage/ocr-inspector/adminApi.ts");

  const calls = [];
  t.mock.method(globalThis, "fetch", async (url, init) => {
    calls.push({ url, init });
    return Response.json({
      id: "chunk-1",
      documentId: "doc-1",
      chunkIndex: 0,
      content: "Fixed",
      tokenEstimate: 2,
      isOcr: true,
      needsReview: false,
      rowVersion: 2,
      ocrQualityStatus: "Verified",
      needsReviewPageCount: 0,
      tenantIds: [],
      notebooks: [],
      documents: [],
    });
  });

  await fetchInspectorDocuments({ needsReview: true });
  assert.equal(calls[0].url, `${origin}/api/admin/ocr-inspector/documents?needsReview=true`);

  await adminSaveChunk("chunk-1", "Fixed text", { rowVersion: 1, errorCategory: "digit_strikethrough" });
  assert.equal(calls[1].url, `${origin}/api/admin/ocr-inspector/chunks/chunk-1`);
  assert.equal(new Headers(calls[1].init.headers).get("If-Match"), '"1"');
  assert.deepEqual(JSON.parse(calls[1].init.body), {
    content: "Fixed text",
    markReviewed: true,
    errorCategory: "digit_strikethrough",
    reason: null,
  });

  await adminApproveDocument("doc-1", "Looks good");
  assert.equal(calls[2].url, `${origin}/api/admin/ocr-inspector/documents/doc-1/approve`);

  await adminRejectDocument("doc-1", "Blurry scan");
  assert.equal(calls[3].url, `${origin}/api/admin/ocr-inspector/documents/doc-1/reject`);

  const fullPageStages = buildPipelineStages(
    {
      pageNumber: 1,
      imageWidth: 1600,
      imageHeight: 2200,
      extractionMethod: "FullPageVision",
      layoutModelPath: "none (fullpage_v2)",
      regionCropPaddingPx: 0,
      maxRegionsPerBatch: 1,
      totalDetected: 1,
      discardedNoiseCount: 0,
      duplicateCount: 0,
      keptRegionCount: 1,
      cacheHits: 0,
      cacheMisses: 1,
      pageOutcome: "Ready",
      timings: { popplerMs: 40, onnxMs: 0, xyCutMs: 0, cropMs: 0, visionOcrMs: 900 },
      rawDetections: [],
      regions: [],
      batches: [],
      capturedAtUtc: "2027-01-01T00:00:00Z",
    },
    [],
    false,
  );
  assert.equal(fullPageStages[1].primary, "Skipped (fullpage_v2)");
});

test("Manage panel admin re-login links encode valid ManageTab slugs (including ?tab=ocr)", async () => {
  const { readFileSync } = await import("node:fs");
  const { resolve } = await import("node:path");
  const { sanitizeNextPath } = await import("../lib/authClient.ts");

  const managePageSrc = readFileSync(resolve("app/manage/page.tsx"), "utf8");
  const tabMatch = managePageSrc.match(/type\s+ManageTab\s*=\s*([^;]+);/);
  assert.ok(tabMatch, "Expected ManageTab union in app/manage/page.tsx");
  const validTabs = new Set([...tabMatch[1].matchAll(/"([^"]+)"/g)].map((m) => m[1]));
  assert.ok(validTabs.has("ocr"));

  const targets = [
    ["components/manage/ocr-inspector/InspectorFilterToolbar.tsx", "/manage?tab=ocr"],
    ["components/manage/SettingsPanel.tsx", "/manage?tab=settings"],
    ["components/manage/AccountsPanel.tsx", "/manage?tab=accounts"],
  ];

  for (const [relPath, expectedNext] of targets) {
    const src = readFileSync(resolve(relPath), "utf8");
    const hrefMatch = src.match(/href="(\/login\?tab=admin&next=[^"]+)"/);
    assert.ok(hrefMatch, `Expected admin re-login href in ${relPath}`);
    const href = hrefMatch[1];
    assert.ok(
      href.includes(`next=${encodeURIComponent(expectedNext)}`),
      `${relPath} should URL-encode next=${expectedNext}, got ${href}`,
    );
    const parsedUrl = new URL(href, "https://docmind.invalid");
    const nextVal = sanitizeNextPath(parsedUrl.searchParams.get("next"));
    assert.equal(nextVal, expectedNext);
    const tabSlug = new URL(nextVal, "https://docmind.invalid").searchParams.get("tab");
    assert.ok(validTabs.has(tabSlug), `Tab slug '${tabSlug}' in ${relPath} must exist in ManageTab`);
  }
});

test("OCR learning analytics and golden dataset export API helpers build expected admin routes", async (t) => {
  const { API_URL: origin } = await import("../lib/httpClient.ts");
  const { fetchOcrAnalytics, exportOcrGoldenDataset } = await import(
    "../components/manage/ocr-inspector/adminApi.ts"
  );

  const calls = [];
  t.mock.method(globalThis, "fetch", async (url, init) => {
    calls.push({ url, init });
    return Response.json({
      totalOcrDocuments: 10,
      verifiedDocuments: 9,
      needsReviewDocuments: 1,
      rejectedDocuments: 0,
      needsReviewRate: 0.1,
      totalCorrections: 2,
      averageCer: 0.04,
      byPipelineMode: [],
      correctionsByCategory: [],
      correctionsByModel: [],
      schemaVersion: "docmind-ocr-golden-v1",
      exportedAtUtc: "2027-01-02T00:00:00Z",
      sampleCount: 0,
      samples: [],
    });
  });

  await fetchOcrAnalytics("tenant-123");
  assert.equal(calls[0].url, `${origin}/api/admin/ocr-inspector/analytics?tenantId=tenant-123`);

  await exportOcrGoldenDataset({ tenantId: "tenant-123", limit: 150, anonymized: true });
  assert.equal(
    calls[1].url,
    `${origin}/api/admin/ocr-inspector/golden-dataset?tenantId=tenant-123&limit=150&anonymized=true`,
  );
});
