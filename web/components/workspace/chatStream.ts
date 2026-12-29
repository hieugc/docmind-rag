import type { Citation, RetrievalMetrics } from "./types";

export type ChatEvent = {
  type: string;
  sessionId?: string;
  messageId?: string;
  citations?: Citation[];
  metrics?: RetrievalMetrics;
  delta?: string;
  error?: string;
};

export async function readChatStream(response: Response, applyEvent: (event: ChatEvent) => void) {
  const reader = response.body?.pipeThrough(new TextDecoderStream()).getReader();
  if (!reader) throw new Error("The server returned an empty stream.");
  try {
    let buffer = "";
    let completed = false;
    for (;;) {
      const next = await reader.read();
      if (next.done) break;
      buffer += next.value.replace(/\r\n/g, "\n");
      const frames = buffer.split("\n\n");
      buffer = frames.pop() ?? "";
      for (const frame of frames) {
        const data = frame.split("\n").filter((line) => line.startsWith("data:")).map((line) => line.slice(5).trimStart()).join("\n");
        if (!data) continue;
        let event: ChatEvent;
        try {
          event = JSON.parse(data) as ChatEvent;
        } catch {
          throw new Error("Received malformed stream data from the server.");
        }
        applyEvent(event);
        if (event.type === "done") completed = true;
      }
    }
    if (!completed) throw new Error("The response was interrupted.");
  } finally {
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}
