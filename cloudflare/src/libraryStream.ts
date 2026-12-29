import { chatModel, type Turn } from "./libraryRetrieval.ts";
import { prepareQuestion, prompt, unavailable } from "./librarySearch.ts";

async function* tokenStream(source: ReadableStream<Uint8Array>) {
  const reader = source.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  try {
    for (;;) {
      const next = await reader.read();
      buffer += decoder.decode(next.value, { stream: !next.done });
      const lines = buffer.split("\n");
      buffer = next.done ? "" : lines.pop() ?? "";
      for (const line of lines) {
        if (!line.startsWith("data:")) continue;
        const payload = line.slice(5).trim();
        if (payload === "[DONE]") return;
        if (!payload) continue;
        const event = JSON.parse(payload);
        if (event.error) throw Error("Provider error");
        const choice = event.choices?.[0];
        const delta = choice?.delta?.content ?? event.response;
        if (typeof delta === "string" && delta) yield delta;
        if (choice?.finish_reason && choice.finish_reason !== "stop") throw Error("Truncated answer");
      }
      if (next.done) throw Error("Incomplete AI stream");
    }
  } finally {
    await reader.cancel().catch(() => {});
  }
}

export function streamQuestion(env: Env, question: string, document: string, history: Turn[]) {
  const { readable, writable } = new TransformStream<Uint8Array, Uint8Array>();
  const writer = writable.getWriter();
  const encoder = new TextEncoder();
  const send = (event: object) => writer.write(encoder.encode("data: " + JSON.stringify(event) + "\n\n"));

  async function produce() {
    try {
      const { sources, retrieval, query, answer } = await prepareQuestion(env, question, document, history);
      await send({ type: "sources", sources, retrieval });
      if (query) {
        const stream = await env.AI.run(chatModel, { ...prompt(query, sources), stream: true });
        let received = false;
        for await (const delta of tokenStream(stream)) {
          if (delta.trim()) received = true;
          await send({ type: "token", delta });
        }
        if (!received) throw Error("Empty AI response");
      } else {
        await send({ type: "token", delta: answer });
      }
      await send({ type: "done" });
    } catch {
      await send({ type: "error", error: unavailable }).catch(() => {});
    } finally {
      await writer.close().catch(() => {});
    }
  }
  void produce();
  return new Response(readable, { headers: {
    "Content-Type": "text/event-stream; charset=utf-8", "Cache-Control": "no-store, no-transform",
    "X-Robots-Tag": "noindex",
  } });
}
