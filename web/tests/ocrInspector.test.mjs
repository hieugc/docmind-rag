import assert from "node:assert/strict";
import { test } from "node:test";

const origin = "https://api.example.invalid";
process.env.NEXT_PUBLIC_API_URL = origin;
const {
  adminPurgeDocument,
  adminReprocessDocument,
  adminRequest,
  buildOverlayBoxes,
  buildPipelineStages,
  fetchAdminSettings,
  listProvisionedAccounts,
  patchProvisionedAccount,
  provisionAccount,
  purgeAccountData,
  resetAdminSettings,
  testAdminAiConfig,
  updateAdminSettings,
} = await import(
  "../components/manage/ocr-inspector/adminApi.ts"
);
const {
  buildSettingsPatch,
  computeEffectiveFullCtxPreview,
  resolveProviderCapabilities,
  snapshotToDraft,
  snapshotToRouting,
} = await import(
  "../components/manage/settings/settingsSchema.ts"
);

test("adminReprocessDocument sends selected fromStage query and X-Admin-Key", async (t) => {
  const fetchMock = t.mock.method(globalThis, "fetch", async () =>
    Response.json({ id: "doc-v2", version: 2, jobId: "job-v2", status: "Queued", startStage: "ocr" }, { status: 202 }));

  const res = await adminReprocessDocument("adm-1", "doc-v1", "ocr");
  assert.equal(res.startStage, "ocr");
  const [url, init] = fetchMock.mock.calls[0].arguments;
  assert.equal(url, origin + "/api/admin/ocr-inspector/documents/doc-v1/reprocess?fromStage=ocr");
  assert.equal(init.method, "POST");
  assert.equal(init.credentials, "include");
  assert.equal(new Headers(init.headers).get("X-Admin-Key"), "adm-1");
});

test("adminRequest sends X-Admin-Key, cookies, and handles 401/403/429", async (t) => {
  const fetch = t.mock.method(globalThis, "fetch", async () => Response.json({ documents: [] }));
  await adminRequest("/api/admin/ocr-inspector/documents", "secret-admin-key");
  const [url, options] = fetch.mock.calls[0].arguments;
  assert.equal(url, origin + "/api/admin/ocr-inspector/documents");
  assert.equal(options.credentials, "include");
  assert.equal(new Headers(options.headers).get("X-Admin-Key"), "secret-admin-key");

  for (const [status, regex] of [
    [401, /authentication/i],
    [403, /admin role/i],
    [429, /rate limit/i],
  ]) {
    t.mock.method(globalThis, "fetch", async () => Response.json({ resetAtUtc: "2026-12-25T00:00:00Z" }, { status }));
    await assert.rejects(adminRequest("/api/admin/ocr-inspector/documents", ""), (err) => {
      assert.equal(err.status, status);
      assert.match(err.message, regex);
      return true;
    });
  }
});

test("buildOverlayBoxes maps XyCut vs raw ONNX order and toggles abandon noise", () => {
  const diagnostics = {
    pageNumber: 2,
    imageWidth: 1000,
    imageHeight: 2000,
    extractionMethod: "LayoutDecoupledVision",
    layoutModelPath: "doclayout_yolo.onnx",
    regionCropPaddingPx: 10,
    maxRegionsPerBatch: 6,
    totalDetected: 3,
    discardedNoiseCount: 1,
    duplicateCount: 0,
    keptRegionCount: 2,
    cacheHits: 1,
    cacheMisses: 1,
    pageOutcome: "Failed",
    errorMessage: "Vision OCR response has an invalid schema.",
    timings: { popplerMs: 118, onnxMs: 84, xyCutMs: 12, cropMs: 29, visionOcrMs: 1420 },
    rawDetections: [
      { rawIndex: 0, regionType: "abandon", left: 0, top: 0, right: 1000, bottom: 100, confidence: 0.99, isNoise: true, isDuplicate: false, keptOrderIndex: null },
      { rawIndex: 1, regionType: "plain_text", left: 100, top: 800, right: 900, bottom: 1200, confidence: 0.91, isNoise: false, isDuplicate: false, keptOrderIndex: 1 },
      { rawIndex: 2, regionType: "title", left: 100, top: 200, right: 900, bottom: 400, confidence: 0.97, isNoise: false, isDuplicate: false, keptOrderIndex: 0 },
    ],
    regions: [
      {
        orderIndex: 0,
        rawIndex: 2,
        regionType: "title",
        left: 100,
        top: 200,
        right: 900,
        bottom: 400,
        bbox: [40, 600, 360, 640],
        confidence: 0.97,
        batchIndex: 0,
        promptTask: "ocr.vision.text",
        promptVersion: 1,
        promptHash: "abc123",
        cacheHit: true,
        attempts: 0,
        outcome: "Pass",
        errorMessage: null,
        markdownText: "Heading",
        needsReview: false,
        assetName: null,
      },
      {
        orderIndex: 1,
        rawIndex: 1,
        regionType: "plain_text",
        left: 100,
        top: 800,
        right: 900,
        bottom: 1200,
        bbox: [40, 320, 360, 480],
        confidence: 0.91,
        batchIndex: 1,
        promptTask: "ocr.vision.text",
        promptVersion: 1,
        promptHash: "abc123",
        cacheHit: false,
        attempts: 2,
        outcome: "Failed",
        errorMessage: "Vision OCR response has an invalid schema.",
        markdownText: null,
        needsReview: false,
        assetName: null,
      },
    ],
    batches: [
      { batchIndex: 0, attempts: 0, outcome: "Pass", cacheHits: 1, cacheMisses: 0, regionOrderIndices: [0], errorMessage: null },
      { batchIndex: 1, attempts: 2, outcome: "Failed", cacheHits: 0, cacheMisses: 1, regionOrderIndices: [1], errorMessage: "Vision OCR response has an invalid schema." },
    ],
    capturedAtUtc: "2026-12-25T00:00:00Z",
  };

  const withoutAbandon = buildOverlayBoxes(diagnostics, { showAbandon: false, orderMode: "xycut" });
  assert.equal(withoutAbandon.length, 2);
  assert.equal(withoutAbandon[0].regionType, "title");
  assert.equal(withoutAbandon[0].labelIndex, 1);
  assert.equal(withoutAbandon[0].leftPct, 10);
  assert.equal(withoutAbandon[0].topPct, 10);

  const withAbandonOnnx = buildOverlayBoxes(diagnostics, { showAbandon: true, orderMode: "onnx" });
  assert.equal(withAbandonOnnx.length, 3);
  assert.equal(withAbandonOnnx[0].regionType, "abandon");
  assert.equal(withAbandonOnnx[0].isNoise, true);
  assert.equal(withAbandonOnnx[1].regionType, "plain_text");
  assert.equal(withAbandonOnnx[1].labelIndex, 2);

  const stages = buildPipelineStages(diagnostics, [], false);
  assert.equal(stages.length, 6);
  assert.equal(stages[4].status, "error");
  assert.equal(stages[5].status, "warning");
});

test("admin settings API helpers use centralized origin, X-Admin-Key, and preserve patches", async (t) => {
  const sampleSnapshot = {
    settings: { renderScalePx: 2000 },
    defaults: { renderScalePx: 2000 },
    overrides: {},
    baseline: { embeddingProvider: "OpenAI", embeddingModel: "text-embedding-3-small" },
  };
  const fetchMock = t.mock.method(globalThis, "fetch", async () => Response.json(sampleSnapshot));

  const fetched = await fetchAdminSettings("k1");
  assert.equal(fetched.baseline.embeddingModel, "text-embedding-3-small");
  assert.equal(fetchMock.mock.calls[0].arguments[0], origin + "/api/admin/settings");

  await updateAdminSettings("k1", { renderScalePx: 1600, inspectorListLimit: null });
  const [putUrl, putInit] = fetchMock.mock.calls[1].arguments;
  assert.equal(putUrl, origin + "/api/admin/settings");
  assert.equal(putInit.method, "PUT");
  assert.deepEqual(JSON.parse(putInit.body), { renderScalePx: 1600, inspectorListLimit: null });

  await resetAdminSettings("k1");
  const [resetUrl, resetInit] = fetchMock.mock.calls[2].arguments;
  assert.equal(resetUrl, origin + "/api/admin/settings/reset");
  assert.equal(resetInit.method, "POST");

  await testAdminAiConfig("k1");
  const [probeUrl, probeInit] = fetchMock.mock.calls[3].arguments;
  assert.equal(probeUrl, origin + "/api/admin/settings/test-ai");
  assert.equal(probeInit.method, "POST");
  assert.equal(new Headers(probeInit.headers).get("X-Admin-Key"), "k1");

  t.mock.method(globalThis, "fetch", async () => new Response(null, { status: 204 }));
  await adminPurgeDocument("k1", "doc-99");
  assert.equal(globalThis.fetch.mock.calls[0].arguments[0], origin + "/api/admin/ocr-inspector/documents/doc-99");
  assert.equal(globalThis.fetch.mock.calls[0].arguments[1].method, "DELETE");
});

test("account admin helpers reuse adminRequest with X-Admin-Key and credentials", async (t) => {
  const fetchMock = t.mock.method(globalThis, "fetch", async (url, init) => {
    if (init?.method === "POST") return Response.json({ inviteToken: "dm_tok" });
    if (init?.method === "PATCH") return Response.json({ id: "acc-1", isRevoked: true });
    return Response.json([{ id: "acc-1", label: "Demo User" }]);
  });

  const list = await listProvisionedAccounts("k-acct");
  assert.equal(list.length, 1);
  assert.equal(fetchMock.mock.calls[0].arguments[0], origin + "/api/admin/accounts");
  assert.equal(new Headers(fetchMock.mock.calls[0].arguments[1].headers).get("X-Admin-Key"), "k-acct");

  const created = await provisionAccount("k-acct", {
    label: "Tester",
    email: null,
    password: null,
    maxNotebooks: 3,
    maxDocuments: 5,
    maxRequestsPerDay: 50,
    ttlHours: 48,
    seedSampleDocs: false,
    maxOcrPagesPerFile: 20,
    maxOcrPagesPerDay: 150,
    maxTotalOcrPages: 100,
  });
  assert.equal(created.inviteToken, "dm_tok");

  const patched = await patchProvisionedAccount("k-acct", "acc-1", { isRevoked: true });
  assert.equal(patched.isRevoked, true);
  assert.equal(fetchMock.mock.calls[2].arguments[0], origin + "/api/admin/accounts/acc-1");
});

test("settingsSchema builds clear and override patches and synthesizes capabilities without hardcoded stale models", () => {
  const baseSettings = {
    renderScalePx: 2000,
    popplerTimeoutSeconds: 15,
    layoutConfidenceThreshold: 0.25,
    regionCropPaddingPx: 10,
    maxRegionsPerBatch: 6,
    maxRegionsPerPage: 500,
    needsReviewThreshold: 0.75,
    visionOcrTimeoutSeconds: 45,
    maxOcrParallelism: 3,
    maxOcrPagesPerFile: 30,
    maxOcrPagesPerDay: 300,
    inspectorListLimit: 100,
    maxDiagnosticsBytes: 4194304,
    defaultMaxDocumentsPerAccount: 10,
    ocrProvider: "OpenAI",
    ocrModel: "gpt-4.1-mini",
    chatProvider: "OpenAI",
    chatModel: "gpt-4.1-mini",
    chatContextWindowTokens: 0,
    chatMaxOutputTokens: null,
    fullContextMaxTokens: 40000,
    effectiveFullContextMaxTokens: 40000,
    embeddingProvider: "OpenAI",
    embeddingModel: "text-embedding-3-small",
  };
  const snapshot = {
    settings: { ...baseSettings, renderScalePx: 2400 },
    defaults: { ...baseSettings },
    overrides: { renderScalePx: 2400 },
    baseline: { embeddingProvider: "OpenAI", embeddingModel: "text-embedding-3-small" },
  };

  const drafts = snapshotToDraft(snapshot);
  const routing = snapshotToRouting(snapshot);
  assert.equal(drafts.renderScalePx, "2400");
  assert.equal(computeEffectiveFullCtxPreview("40000", "32768"), 19660);

  const patch = buildSettingsPatch(
    snapshot,
    { ...drafts, maxOcrParallelism: "2" },
    new Set(["renderScalePx"]),
    { ...routing, chatModel: "gpt-4o-mini" },
    new Set(),
  );
  assert.deepEqual(patch, {
    renderScalePx: null,
    maxOcrParallelism: 2,
    chatModel: "gpt-4o-mini",
  });

  const resolved = resolveProviderCapabilities(snapshot);
  assert.equal(resolved.length, 1);
  assert.deepEqual(resolved[0].models, ["gpt-4.1-mini"]);
  assert.deepEqual(resolved[0].embeddingModels, ["text-embedding-3-small"]);
});

test("client app and component files contain no hardcoded dev admin key or duplicate API_URL", async () => {
  const fs = await import("node:fs");
  const path = await import("node:path");
  const scanDirs = [path.resolve("app"), path.resolve("components")];
  for (const dir of scanDirs) {
    for (const entry of fs.readdirSync(dir, { recursive: true, withFileTypes: true })) {
      if (!entry.isFile() || !/\.(ts|tsx)$/.test(entry.name)) continue;
      const fullPath = path.join(entry.parentPath, entry.name);
      const source = fs.readFileSync(fullPath, "utf8");
      assert.equal(source.includes("docmind-admin-dev-key"), false, `Unexpected dev admin key in ${fullPath}`);
      assert.equal(source.includes("http://localhost:5080"), false, `Unexpected hardcoded localhost:5080 in ${fullPath}`);
    }
  }
});

test("frontend modules route all HTTP calls through web/lib/httpClient.ts and PdfCanvas loads strictly by path", async () => {
  const fs = await import("node:fs");
  const path = await import("node:path");
  const httpClientPath = path.resolve("lib/httpClient.ts");
  assert.equal(fs.existsSync(httpClientPath), true, "Expected centralized web/lib/httpClient.ts");

  const scanDirs = [path.resolve("app"), path.resolve("components"), path.resolve("lib")];
  for (const dir of scanDirs) {
    for (const entry of fs.readdirSync(dir, { recursive: true, withFileTypes: true })) {
      if (!entry.isFile() || !/\.(ts|tsx|mjs)$/.test(entry.name)) continue;
      const fullPath = path.join(entry.parentPath, entry.name);
      if (fullPath === httpClientPath) continue;
      const source = fs.readFileSync(fullPath, "utf8");
      assert.equal(/\bfetch\s*\(/.test(source), false, `Unexpected direct fetch() call in ${fullPath}; route via lib/httpClient.ts`);
    }
  }

  const pdfCanvasSource = fs.readFileSync(path.resolve("components/workspace/PdfCanvas.tsx"), "utf8");
  assert.match(pdfCanvasSource, /onErrorRef/, "PdfCanvas should store onError in a ref");
  assert.match(pdfCanvasSource, /\},\s*\[path\]\);/, "PdfCanvas loader useEffect dependency array must be strictly [path]");

  const homePageSource = fs.readFileSync(path.resolve("app/page.tsx"), "utf8");
  assert.match(homePageSource, /<SourceViewerPanel\s+key=\{citation\.documentId\}/, "SourceViewerPanel must key on citation.documentId so same-PDF citations reuse PdfCanvas");

  const httpCore = await import("../lib/httpClient.ts");
  const workspaceApi = await import("../components/workspace/api.ts");
  assert.equal(workspaceApi.apiRequest, httpCore.apiRequest);
  assert.equal(workspaceApi.apiJson, httpCore.apiJson);
  assert.equal(adminRequest, httpCore.adminRequest);
});

test("purgeAccountData sends DELETE /api/admin/accounts/{id}/data with X-Admin-Key", async (t) => {
  const fetchMock = t.mock.method(globalThis, "fetch", async () => Response.json({
    accountId: "acct-1",
    tenantId: "ten-1",
    deletedDocuments: 3,
    deletedNotebooks: 1,
    deletedSessions: 2,
    revoked: false,
  }));

  const res = await purgeAccountData("adm-secret", "acct-1");
  assert.equal(res.deletedDocuments, 3);
  const [url, init] = fetchMock.mock.calls[0].arguments;
  assert.equal(url, origin + "/api/admin/accounts/acct-1/data");
  assert.equal(init.method, "DELETE");
  assert.equal(init.credentials, "include");
  assert.equal(new Headers(init.headers).get("X-Admin-Key"), "adm-secret");
});

test("account reset requires explicit confirmation of permanent file and workspace deletion", async () => {
  const fs = await import("node:fs");
  const path = await import("node:path");
  const panel = fs.readFileSync(path.resolve("components/manage/AccountsPanel.tsx"), "utf8");
  assert.match(panel, /window\.confirm\([^]*permanently delete[^]*vectors[^]*uploaded files/i);
  assert.ok(panel.indexOf("window.confirm(") < panel.indexOf("await purgeAccountData("));
});
