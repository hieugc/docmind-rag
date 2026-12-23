import assert from "node:assert/strict";
import { test } from "node:test";
import { readChatStream } from "../components/workspace/chatStream.ts";
import { messagesAfterChatError } from "../components/workspace/api.ts";

const token = { type: "token", delta: "Partial answer" };
const done = { type: "done" };
const frame = (event) => `data: ${JSON.stringify(event)}\n\n`;

function streamResponse(...chunks) {
  const encoder = new TextEncoder();
  return new Response(new ReadableStream({
    start(controller) {
      for (const chunk of chunks) controller.enqueue(encoder.encode(chunk));
      controller.close();
    },
  }), { headers: { "Content-Type": "text/event-stream" } });
}

test("clean EOF before done reports interruption and keeps partial text", async () => {
  const messages = [{ id: "question", content: "Query" }, { id: "answer", content: "" }];
  await assert.rejects(readChatStream(streamResponse(frame(token)), (event) => {
    messages[1].content = event.delta;
  }), (error) => {
    assert.equal(error.message, "The response was interrupted.");
    assert.equal(messagesAfterChatError(messages, "question", "answer", error)[1].content, token.delta);
    return true;
  });
});

test("truncated done frame does not mark the stream complete", async () => {
  await assert.rejects(readChatStream(streamResponse(frame(token), frame(done).slice(0, -1)), () => {}),
    /The response was interrupted/);
});

test("complete stream delivers ordered citations, tokens and done across chunks", async () => {
  const citations = { type: "citations", citations: [], sessionId: "session" };
  const events = [];
  const end = frame(done);
  await readChatStream(streamResponse(frame(citations) + frame(token) + end.slice(0, 8), end.slice(8)),
    (event) => events.push(event));
  assert.deepEqual(events, [citations, token, done]);
});
