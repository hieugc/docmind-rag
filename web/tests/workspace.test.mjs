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
