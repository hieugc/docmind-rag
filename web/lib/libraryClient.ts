import { apiJson, jsonBody } from "./httpClient.ts";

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
