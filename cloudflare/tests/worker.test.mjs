import assert from "node:assert/strict";
import { test } from "node:test";

const workerModule = await import("../src/worker.ts");
const worker = workerModule.default;

function createEnv(overrides = {}) {
  return {
    PUBLIC_DEMO_EMAIL: "hieu.phamgc@gmail.com",
    TUNNEL_ORIGIN_URL: "https://origin-demo.example.invalid",
    ASSETS: {
      async fetch(request) {
        return new Response(`asset:${new URL(request.url).pathname}`, { status: 200 });
      },
    },
    ...overrides,
  };
}

test("returns 503 DEMO_OFFLINE JSON with contactEmail when TUNNEL_ORIGIN_URL is blank or invalid", async () => {
  for (const origin of ["", "   ", "ftp://invalid.example"]) {
    const res = await worker.fetch(
      new Request("https://docmind.example.workers.dev/api/health"),
      createEnv({ TUNNEL_ORIGIN_URL: origin }),
    );
    assert.equal(res.status, 503);
    assert.equal(res.headers.get("Cache-Control"), "no-store");
    const body = await res.json();
    assert.equal(body.code, "DEMO_OFFLINE");
    assert.equal(body.contactEmail, "hieu.phamgc@gmail.com");
  }
});

test("maps network failure or Cloudflare tunnel 530 to 503 DEMO_OFFLINE", async (t) => {
  t.mock.method(globalThis, "fetch", async () => {
    throw new TypeError("fetch failed");
  });

  const downRes = await worker.fetch(
    new Request("https://docmind.example.workers.dev/api/notebooks"),
    createEnv(),
  );
  assert.equal(downRes.status, 503);
  assert.equal((await downRes.json()).code, "DEMO_OFFLINE");

  t.mock.method(globalThis, "fetch", async () => new Response("Origin DNS error", { status: 530 }));
  const tunnelRes = await worker.fetch(
    new Request("https://docmind.example.workers.dev/health/ready"),
    createEnv(),
  );
  assert.equal(tunnelRes.status, 503);
  assert.equal((await tunnelRes.json()).code, "DEMO_OFFLINE");
});

test("streams API and SSE responses through without buffering and preserves auth headers and Set-Cookie", async (t) => {
  const sseBody = 'data: {"type":"token","delta":"hello"}\n\ndata: {"type":"done"}\n\n';
  let capturedInput;
  let capturedInit;

  t.mock.method(globalThis, "fetch", async (input, init) => {
    capturedInput = input;
    capturedInit = init;
    return new Response(sseBody, {
      status: 200,
      headers: {
        "Content-Type": "text/event-stream",
        "Cache-Control": "no-cache",
        "Set-Cookie": "docmind_token=abc; HttpOnly; SameSite=Lax; Path=/",
      },
    });
  });

  const req = new Request("https://docmind.example.workers.dev/api/chat/stream?notebookId=nb-1", {
    method: "POST",
    headers: {
      Cookie: "docmind_token=session-cookie",
      "Content-Type": "application/json",
      Host: "docmind.example.workers.dev",
    },
    body: JSON.stringify({ query: "hello" }),
  });

  const res = await worker.fetch(req, createEnv());
  assert.equal(res.status, 200);
  assert.equal(String(capturedInput), "https://origin-demo.example.invalid/api/chat/stream?notebookId=nb-1");
  assert.equal(capturedInit.method, "POST");
  assert.equal(capturedInit.redirect, "manual");

  const forwardedHeaders = new Headers(capturedInit.headers);
  assert.equal(forwardedHeaders.get("Cookie"), "docmind_token=session-cookie");
  assert.equal(forwardedHeaders.get("X-Forwarded-Proto"), "https");
  assert.equal(forwardedHeaders.get("X-Forwarded-Host"), "docmind.example.workers.dev");
  assert.equal(forwardedHeaders.get("Host"), null);

  assert.equal(res.headers.get("Content-Type"), "text/event-stream");
  assert.equal(res.headers.get("Cache-Control"), "no-store");
  assert.match(res.headers.get("Set-Cookie") ?? "", /docmind_token=abc/);
  assert.equal(await res.text(), sseBody);
});

test("delegates non-API/non-health requests to ASSETS binding", async () => {
  const res = await worker.fetch(
    new Request("https://docmind.example.workers.dev/login"),
    createEnv(),
  );
  assert.equal(res.status, 200);
  assert.equal(await res.text(), "asset:/login");
});

test("preserves status codes, security headers and unconsumed upload streams", async (t) => {
  const req = new Request("https://demo.example/api/documents?name=A%20B", {
    method: "POST", body: "upload payload",
    headers: { "X-Admin-Key": "test", Connection: "X-Hop", "X-Hop": "remove" },
  });
  t.mock.method(globalThis, "fetch", async (input, init) => {
    assert.equal(String(input), "https://origin-demo.example.invalid/api/documents?name=A%20B");
    assert.equal(init.body, req.body);
    assert.equal(init.headers.get("X-Admin-Key"), "test");
    assert.equal(init.headers.has("X-Hop"), false);
    return Response.json({ code: "OCR_ENGINE_UNAVAILABLE" }, { status: 503 });
  });
  const response = await worker.fetch(req, createEnv());
  assert.equal(response.status, 503);
  assert.equal((await response.json()).code, "OCR_ENGINE_UNAVAILABLE");
  assert.equal(response.headers.get("Cache-Control"), "no-store");
});

test("passes the first SSE frame before the upstream finishes", { timeout: 2000 }, async (t) => {
  let stream;
  const body = new ReadableStream({ start(controller) { stream = controller; } });
  t.mock.method(globalThis, "fetch", async () => new Response(body, { headers: { "Content-Type": "text/event-stream" } }));
  const response = await worker.fetch(new Request("https://demo.example/api/chat/stream", { method: "POST" }), createEnv());
  stream.enqueue(new TextEncoder().encode("data: first\n\n"));
  const reader = response.body.getReader();
  assert.equal(new TextDecoder().decode((await reader.read()).value), "data: first\n\n");
  stream.close();
  assert.equal((await reader.read()).done, true);
});

test("preserves auth, quota and redirect responses", async (t) => {
  for (const status of [401, 403, 429, 307]) {
    t.mock.method(globalThis, "fetch", async () => new Response(null, {
      status, headers: { "Retry-After": "12", Location: "/login" },
    }));
    const response = await worker.fetch(new Request("https://demo.example/api/auth/me"), createEnv());
    assert.equal(response.status, status);
    assert.equal(response.headers.get("Retry-After"), "12");
    assert.equal(response.headers.get("Location"), "/login");
  }
});

test("blocks /api/library without trailing slash from proxying, strips dm_library cookie, and forwards Edge Secret + Client IP", async (t) => {
  let proxiedCalled = false;
  let capturedHeaders;
  t.mock.method(globalThis, "fetch", async (_input, init) => {
    proxiedCalled = true;
    capturedHeaders = new Headers(init.headers);
    return new Response("ok", { status: 200 });
  });

  const exactLib = await worker.fetch(new Request("https://demo.example/api/library"), createEnv({ LIBRARY: {} }));
  assert.equal(proxiedCalled, false);
  assert.equal(exactLib.status, 404);

  const apiReq = new Request("https://demo.example/api/notebooks", {
    headers: {
      Cookie: "docmind_token=abc; dm_library=secret-lib-cookie; theme=dark",
      "CF-Connecting-IP": "203.0.113.55",
      "X-DocMind-Edge-Secret": "spoofed",
      "X-DocMind-Client-IP": "1.2.3.4",
    },
  });
  await worker.fetch(apiReq, createEnv({ EDGE_SHARED_SECRET: "real-edge-secret" }));
  assert.equal(proxiedCalled, true);
  assert.equal(capturedHeaders.get("X-DocMind-Edge-Secret"), "real-edge-secret");
  assert.equal(capturedHeaders.get("X-DocMind-Client-IP"), "203.0.113.55");
  assert.ok(!capturedHeaders.get("Cookie").includes("dm_library"));
  assert.ok(capturedHeaders.get("Cookie").includes("docmind_token=abc"));
});
