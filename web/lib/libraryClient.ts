import { readChatStream } from "../components/workspace/chatStream.ts";
import { apiJson, apiRequest, jsonBody } from "./httpClient.ts";

export interface LibraryAnswer {
  answer: string;
  sources: { document: string; location: string; content: string }[];
}

function library<T>(action: string, init: RequestInit) {
  return apiJson<T>("/api/library/" + action, { ...init, baseUrl: "", cache: "no-store" });
}

export const librarySession = (signal: AbortSignal) => library<{ active: boolean }>("session", { signal });
export const enterLibrary = (code: string) => library("login", jsonBody({ code }));
export const exitLibrary = () => library("logout", jsonBody({}));
export const askLibrary = (question: string, document: string, signal?: AbortSignal) =>
  library<LibraryAnswer>("ask", { ...jsonBody({ question, document }), signal });

export interface LibraryTurn extends LibraryAnswer {
  question: string;
  retrieval?: LibraryRetrieval;
}

export interface LibraryRetrieval {
  keyword: number;
  semantic: number;
  reranked: boolean;
  degraded: boolean;
}

type LibraryEvent =
  | { type: "sources"; sources: LibraryAnswer["sources"]; retrieval?: LibraryRetrieval }
  | { type: "token"; delta: string }
  | { type: "done" };

export async function streamLibrary(
  question: string,
  document: string,
  turns: LibraryTurn[],
  signal: AbortSignal,
  onEvent: (event: LibraryEvent) => void,
) {
  const history = turns.slice(-4).map(turn => ({
    question: turn.question.slice(0, 500),
    answer: turn.answer.slice(0, 800),
  }));
  const response = await apiRequest("/api/library/ask", {
    ...jsonBody({ question, document, history }),
    headers: { "Content-Type": "application/json", Accept: "text/event-stream" },
    signal, baseUrl: "", cache: "no-store",
  });
  await readChatStream(response, event => {
    if (signal.aborted) return;
    if (event.type === "error") throw new Error(event.error || "Luồng trả lời bị gián đoạn.");
    if (event.type === "sources" && "sources" in event && Array.isArray(event.sources)) {
      onEvent(event as LibraryEvent);
    } else if (event.type === "token" && event.delta) {
      onEvent({ type: "token", delta: event.delta });
    } else if (event.type === "done") {
      onEvent({ type: "done" });
    }
  });
}
