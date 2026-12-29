"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { AlertTriangle, Download, RefreshCw, X } from "lucide-react";
import { API_URL, apiJson, apiRequest, jsonBody } from "./api";
import { PdfCanvas } from "./PdfCanvas";
import type { Citation, SourceMeta } from "./types";

export type ViewerKind = "pdf" | "image" | "sheet" | "xml" | "text";

export function viewerKind(citation: Citation): ViewerKind {
  if (/\.pdf$/i.test(citation.fileName)) return "pdf";
  if (/\.(png|jpe?g|webp|gif)$/i.test(citation.fileName)) return "image";
  if (/\.(xlsx|csv)$/i.test(citation.fileName)) return "sheet";
  if (/\.xml$/i.test(citation.fileName)) return "xml";
  return "text";
}

type Chunk = { id: string; content: string; isOcr: boolean; sourceMeta?: SourceMeta | null; ocrConfidence?: number | null; needsReview?: boolean };
type TablePreview = {
  sheet: string; columns: string[]; rows: { rowNumber: number; cells: string[] }[];
  hasMoreRows: boolean; hasMoreColumns: boolean;
};

export function SourceViewerPanel({ citation, siblings, answer, isAdmin = true, onChoose, onClose, onFailure }: {
  citation: Citation; siblings: Citation[]; answer?: string; isAdmin?: boolean;
  onChoose: (citation: Citation) => void; onClose: () => void; onFailure: (error: unknown) => void;
}) {
  const mode = viewerKind(citation);
  const path = `/api/documents/${citation.documentId}/content`;
  const meta = citation.sourceMeta;
  const page = meta?.page ?? citation.pageNumber ?? 1;
  const [chunks, setChunks] = useState<Chunk[]>([]);
  const [draftEdit, setDraftEdit] = useState<{ chunkId: string; text: string } | null>(null);
  const [status, setStatus] = useState<{ chunkId: string; text: string } | null>(null);
  const [working, setWorking] = useState(false);
  const [ocrPagesState, setOcrPagesState] = useState<{ documentId: string; pages: number[] } | null>(null);
  const previewKey = `${path}:${page}`;
  const [previewErrorState, setPreviewErrorState] = useState<{ key: string; message: string }>();
  const previewError = previewErrorState?.key === previewKey ? previewErrorState.message : undefined;
  const handlePdfError = useCallback((error: unknown) => {
    setPreviewErrorState({ key: previewKey, message: error instanceof Error ? error.message : "The PDF could not be rendered." });
  }, [previewKey]);
  const chunk = citation.chunkId ? chunks.find((item) => item.id === citation.chunkId) : undefined;
  const draft = draftEdit?.chunkId === citation.chunkId ? draftEdit.text : (chunk?.content ?? "");
  const statusText = status?.chunkId === citation.chunkId ? status.text : "";
  const setDraft = (text: string) => {
    if (citation.chunkId) setDraftEdit({ chunkId: citation.chunkId, text });
  };
  const displayMeta = chunk?.sourceMeta ?? meta;
  const showsFigure = chunk?.isOcr || citation.isOcr;
  const canReOcr = isAdmin
    && mode === "pdf"
    && !showsFigure
    && ocrPagesState?.documentId === citation.documentId
    && ocrPagesState.pages.includes(page);

  useEffect(() => {
    const request = new AbortController();
    void apiJson<Chunk[]>(`/api/documents/${citation.documentId}/chunks`, { signal: request.signal })
      .then((items) => setChunks(items))
      .catch((error) => { if (!request.signal.aborted) onFailure(error); });
    return () => request.abort();
  }, [citation.documentId, onFailure]);

  useEffect(() => {
    if (!isAdmin || mode !== "pdf" || showsFigure) return;
    const request = new AbortController();
    void apiJson<{ pages: number[] }>(`/api/documents/${citation.documentId}/ocr-pages`, { signal: request.signal })
      .then((result) => setOcrPagesState({ documentId: citation.documentId, pages: result.pages }))
      .catch((error) => { if (!request.signal.aborted) onFailure(error); });
    return () => request.abort();
  }, [citation.documentId, isAdmin, mode, onFailure, page, showsFigure]);

  async function reOcr() {
    setWorking(true);
    setStatus(null);
    try {
      const response = await apiJson<{ chunks: Chunk[] }>(`/api/documents/${citation.documentId}/pages/${page}/re-ocr`, { method: "POST" });
      const next = response.chunks.find((item) => displayMeta?.figureIndex && item.sourceMeta?.figureIndex === displayMeta.figureIndex)
        ?? response.chunks.find((item) => item.isOcr);
      if (next) {
        setChunks((current) => current.some((item) => item.id === next.id)
          ? current.map((item) => (item.id === next.id ? next : item))
          : [...current, next]);
        setDraftEdit({ chunkId: citation.chunkId, text: next.content });
      }
      setStatus({ chunkId: citation.chunkId, text: "Page re-OCR completed." });
    } catch (error) {
      onFailure(error);
    } finally {
      setWorking(false);
    }
  }

  async function save() {
    if (!chunk || !draft.trim()) return;
    setWorking(true);
    setStatus(null);
    try {
      await apiJson(`/api/chunks/${chunk.id}`, jsonBody({ content: draft, markReviewed: true }, "PATCH"));
      setChunks((current) => current.map((item) => (
        item.id === chunk.id ? { ...item, content: draft, needsReview: false } : item
      )));
      setStatus({ chunkId: citation.chunkId, text: "Saved and re-embedded." });
    } catch (error) {
      onFailure(error);
    } finally {
      setWorking(false);
    }
  }

  const tabs: { mode: ViewerKind; title: string }[] = [
    { mode: "pdf", title: "PDF View" },
    ...(mode === "image" ? [{ mode: "image" as const, title: "Image" }] : []),
    { mode: "sheet", title: "XLSX Sheet" },
    { mode: "xml", title: "XML XPath" },
    ...(mode === "text" ? [{ mode: "text" as const, title: "Source" }] : []),
  ];

  return (
    <section aria-label="Source viewer" className="flex h-full min-w-0 flex-col bg-ws-rail">
      <div className="flex flex-wrap items-center gap-x-2.5 border-b border-ws-line px-3">
        {tabs.map((tab) => {
          const linked = siblings.find((item) => viewerKind(item) === tab.mode);
          return <button type="button" key={tab.mode} aria-pressed={mode === tab.mode} disabled={mode !== tab.mode && !linked}
            onClick={() => { if (linked && mode !== tab.mode) onChoose(linked); }}
            className={`min-h-11 border-b-2 text-[11px] font-medium disabled:opacity-50 ${mode === tab.mode ? "border-indigo-500" : "border-transparent text-ws-muted"}`}>
            {tab.title}
          </button>;
        })}
        <button type="button" aria-label="Close source viewer" onClick={onClose} className="ml-auto p-1 text-ws-muted"><X size={15} /></button>
      </div>
      <div className="min-h-0 flex-1 space-y-3 overflow-y-auto p-3 sm:p-4">
        <header className="flex min-w-0 items-center gap-2">
          <p className="min-w-0 flex-1 truncate font-mono text-[11px] text-ws-muted" title={citation.fileName}>{citation.fileName}</p>
          <a href={`${API_URL}${path}`} aria-label="Download original document" className="shrink-0 text-tone-indigo"><Download size={15} /></a>
        </header>

        {mode === "pdf" && <>
          <PdfCanvas path={path} page={page} bbox={displayMeta?.bbox} onError={handlePdfError} />
          {previewError && <p role="alert" className="text-xs text-tone-amber">{previewError}</p>}
          {isAdmin && canReOcr && !showsFigure && <button type="button" className="ws-button" disabled={working} onClick={() => void reOcr()}>
            <RefreshCw size={13} /> Re-OCR Page (Bypass Cache)
          </button>}
        </>}
        {mode === "image" && (
          <div className="ws-card space-y-2 p-3">
            <ProtectedFigure route={path} fullSize alt={citation.fileName} />
            {(!chunk || !isAdmin) && (
              <p className="whitespace-pre-wrap break-words text-sm text-ws-muted">
                {chunk?.content || citation.snippet || "Open the original image to inspect it."}
              </p>
            )}
          </div>
        )}
        {mode === "sheet" && <SheetEvidence key={`${citation.documentId}-${meta?.sheet}-${meta?.rowStart}`} citation={citation} answer={answer} onFailure={onFailure} />}
        {mode === "xml" && <XmlEvidence path={path} xpath={meta?.xpath} onFailure={onFailure} />}
        {mode === "text" && (!chunk || !isAdmin) && <p className="ws-card whitespace-pre-wrap break-words p-3 text-sm">{chunk?.content || citation.snippet || "Open the original source to inspect it."}</p>}

        {mode === "pdf" && showsFigure && (
          <div className="ws-card space-y-2 p-3">
            <h3 className={`flex flex-wrap items-center gap-1 rounded-md p-2 text-xs ${(chunk?.needsReview ?? citation.needsReview) ? "bg-amber-500/15 text-tone-amber" : "text-ws-muted"}`}>
              <AlertTriangle size={14} /> Extracted Figure OCR
              {(chunk?.ocrConfidence ?? citation.ocrConfidence) != null && ` · ${Math.round((chunk?.ocrConfidence ?? citation.ocrConfidence ?? 0) * 100)}% confidence`}
              {(chunk?.needsReview ?? citation.needsReview) && " · Needs Review"}
            </h3>
            {displayMeta?.figureUrl && <ProtectedFigure route={displayMeta.figureUrl} />}
            <textarea aria-label="Extracted Figure OCR" rows={5} className="ws-field w-full resize-y font-mono text-xs"
              value={chunk ? draft : citation.snippet} readOnly={!isAdmin || !chunk}
              onChange={isAdmin ? (event) => setDraft(event.target.value) : undefined} />
            {isAdmin && (
              <div className="flex flex-wrap justify-end gap-2">
                <button type="button" className="ws-button" disabled={working} onClick={() => void reOcr()}><RefreshCw size={13} /> Re-OCR Page (Bypass Cache)</button>
                <button type="button" className="ws-button ws-primary" disabled={working || !chunk || !draft.trim()} onClick={() => void save()}>Save &amp; Re-embed</button>
              </div>
            )}
          </div>
        )}
        {(mode === "text" || mode === "image") && isAdmin && chunk && (
          <div className="ws-card p-3">
            <textarea aria-label="Chunk content" rows={8} className="ws-field w-full resize-y font-mono text-xs" value={draft}
              onChange={(event) => setDraft(event.target.value)} />
            <button type="button" className="ws-button ws-primary mt-2" disabled={working || !draft.trim()} onClick={() => void save()}>Save &amp; Re-embed</button>
          </div>
        )}
        {statusText && <p role="status" className="text-xs text-tone-emerald">{statusText}</p>}
      </div>
    </section>
  );
}

function ProtectedFigure({ route, fullSize = false, alt = "Extracted PDF figure" }: { route: string; fullSize?: boolean; alt?: string }) {
  const [image, setImage] = useState<string>();
  useEffect(() => {
    if (!route.startsWith("/api/documents/") || route.includes("..")) return;
    const request = new AbortController();
    let objectUrl: string | undefined;
    void apiRequest(route, { signal: request.signal }).then((res) => res.blob()).then((blob) => {
      if (request.signal.aborted) return;
      objectUrl = URL.createObjectURL(blob);
      setImage(objectUrl);
    }).catch(() => {});
    return () => { request.abort(); if (objectUrl) URL.revokeObjectURL(objectUrl); };
  }, [route]);
  // The image is read as an authenticated blob and stays local to the browser.
  // eslint-disable-next-line @next/next/no-img-element
  return image ? <img src={image} alt={alt} className={`${fullSize ? "max-h-[55dvh] w-full" : "max-h-40"} max-w-full rounded-md border border-ws-line object-contain`} /> : null;
}

function SheetEvidence({ citation, answer, onFailure }: { citation: Citation; answer?: string; onFailure: (error: unknown) => void }) {
  const meta = citation.sourceMeta;
  const start = meta?.rowStart ?? 1;
  const finish = meta?.rowEnd ?? start;
  const [offset, setOffset] = useState(Math.max(1, start - 3));
  const [preview, setPreview] = useState<TablePreview>();
  const [unavailable, setUnavailable] = useState(false);
  useEffect(() => {
    const request = new AbortController();
    const query = new URLSearchParams({ firstRow: String(offset) });
    if (meta?.sheet) query.set("sheet", meta.sheet);
    void apiJson<TablePreview>(`/api/documents/${citation.documentId}/table-preview?${query}`, { signal: request.signal })
      .then((data) => { setPreview(data); setUnavailable(false); })
      .catch((error) => { if (!request.signal.aborted) { setUnavailable(true); onFailure(error); } });
    return () => request.abort();
  }, [citation.documentId, meta?.sheet, offset, onFailure]);
  return <div className="space-y-3">
    {unavailable ? <p className="text-sm text-ws-muted">Sheet preview unavailable. Download the original spreadsheet.</p> : preview && (
      <section className="ws-card overflow-hidden">
        <h3 className="border-b border-ws-line p-2.5 font-mono text-xs">{preview.sheet} · rows {start}–{finish}</h3>
        <div className="max-h-[48dvh] max-w-full overflow-auto">
          <table className="w-full border-collapse whitespace-nowrap text-left text-xs">
            <thead className="sticky top-0 bg-ws-hover"><tr><th className="px-2 py-1.5">Row</th>{preview.columns.map((name, index) => <th className="px-2 py-1.5" key={index}>{name}</th>)}</tr></thead>
            <tbody>{preview.rows.map((row) => <tr data-cited={row.rowNumber >= start && row.rowNumber <= finish ? "true" : undefined} key={row.rowNumber}
              className={`border-t border-ws-line ${row.rowNumber >= start && row.rowNumber <= finish ? "bg-indigo-500/15" : ""}`}>
              <th scope="row" className="px-2 py-1.5 font-mono tabular-nums">{row.rowNumber}</th>
              {row.cells.map((cell, index) => <td key={index} className="max-w-52 truncate px-2 py-1.5" title={cell}>{cell}</td>)}
            </tr>)}</tbody>
          </table>
        </div>
        <div className="flex flex-wrap gap-1 px-2 py-2">
          {offset > 1 && <button type="button" className="ws-button" onClick={() => setOffset(Math.max(1, offset - 100))}>Previous rows</button>}
          {preview.hasMoreRows && <button type="button" className="ws-button" onClick={() => setOffset((preview.rows.at(-1)?.rowNumber ?? offset) + 1)}>Next rows</button>}
          {preview.hasMoreColumns && <span className="self-center text-[11px] text-ws-muted">Preview shows the first 120 columns.</span>}
        </div>
      </section>
    )}
    {answer && <div className="ws-card p-3">
      <h3 className="text-xs font-semibold text-tone-indigo">Referenced answer</h3>
      <p className="mt-1 whitespace-pre-wrap break-words text-xs">{answer}</p>
    </div>}
  </div>;
}

type XmlLine = { text: string; depth: number; focused: boolean };

function decodeXml(buffer: ArrayBuffer): string {
  const bytes = new Uint8Array(buffer);
  if ((bytes[0] === 0xff && bytes[1] === 0xfe) || (bytes[0] === 0x3c && bytes[1] === 0)) {
    return new TextDecoder("utf-16le").decode(bytes);
  }
  if ((bytes[0] === 0xfe && bytes[1] === 0xff) || (bytes[0] === 0 && bytes[1] === 0x3c)) {
    return new TextDecoder("utf-16be").decode(bytes);
  }
  const header = new TextDecoder().decode(bytes.subarray(0, 512));
  const encoding = /^\s*<\?xml\s+[^?]*encoding=["']([^"']+)["']/i.exec(header)?.[1];
  return new TextDecoder(encoding ?? "utf-8").decode(bytes);
}

function XmlEvidence({ path, xpath, onFailure }: { path: string; xpath?: string | null; onFailure: (error: unknown) => void }) {
  const [lines, setLines] = useState<XmlLine[]>([]);
  const focus = useRef<HTMLDivElement>(null);

  useEffect(() => {
    const request = new AbortController();
    void apiRequest(path, { signal: request.signal }).then((response) => response.arrayBuffer()).then((source) => {
      if (request.signal.aborted) return;
      const document = new DOMParser().parseFromString(decodeXml(source), "application/xml");
      if (document.querySelector("parsererror")) throw new Error("XML preview is unavailable for this document.");
      const root = document.documentElement;
      const nsMap = new Map<string, string>();
      if (root) {
        for (const attr of Array.from(root.attributes)) {
          if (attr.name === "xmlns") nsMap.set("", attr.value);
          else if (attr.name.startsWith("xmlns:")) nsMap.set(attr.name.slice(6), attr.value);
        }
      }
      const baseResolver = document.createNSResolver(root ?? document);
      const nsResolver: XPathNSResolver = {
        lookupNamespaceURI(prefix: string | null): string | null {
          if (!prefix) return nsMap.get("") ?? root?.namespaceURI ?? null;
          return nsMap.get(prefix) ?? baseResolver.lookupNamespaceURI(prefix) ?? null;
        },
      };
      let matched: Node | null = null;
      if (xpath) {
        try {
          matched = document.evaluate(xpath, document, nsResolver, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
        } catch {
          matched = null;
        }
      }
      const output: XmlLine[] = [];
      function walk(element: Element, depth: number) {
        if (output.length >= 2400 || depth > 120) return;
        const focused = element === matched;
        const attrs = Array.from(element.attributes).map((attribute) => ` ${attribute.name}="${attribute.value}"`).join("");
        if (element.childElementCount === 0) {
          output.push({ text: `<${element.tagName}${attrs}>${(element.textContent ?? "").slice(0, 1000)}</${element.tagName}>`, depth, focused });
          return;
        }
        output.push({ text: `<${element.tagName}${attrs}>`, depth, focused });
        for (const child of Array.from(element.children)) walk(child, depth + 1);
        output.push({ text: `</${element.tagName}>`, depth, focused: false });
      }
      const anchor = matched instanceof Element ? matched : null;
      if (anchor?.parentElement && anchor.parentElement.children.length > 80) {
        const adjacent = Array.from(anchor.parentElement.children);
        const index = adjacent.indexOf(anchor);
        output.push({ text: `<${anchor.parentElement.tagName}>`, depth: 0, focused: false });
        adjacent.slice(Math.max(0, index - 2), index + 3).forEach((element) => walk(element, 1));
        output.push({ text: `</${anchor.parentElement.tagName}>`, depth: 0, focused: false });
      } else {
        walk(anchor?.parentElement ?? document.documentElement, 0);
      }
      if (anchor && !output.some((line) => line.focused)) {
        output.length = 0;
        walk(anchor, 0);
      }
      setLines(output);
    }).catch((error) => { if (!request.signal.aborted) onFailure(error); });
    return () => request.abort();
  }, [path, xpath, onFailure]);

  useEffect(() => { focus.current?.scrollIntoView({ block: "nearest" }); }, [lines]);

  return <section className="ws-card overflow-hidden">
    <h3 className="border-b border-ws-line p-3 font-mono text-xs break-all text-tone-indigo">{xpath ?? "XML document"}</h3>
    <div className="max-h-[68dvh] overflow-auto p-2 font-mono text-xs leading-6">
      {lines.map((line, index) => <div key={index} ref={line.focused ? focus : undefined} data-xpath-selected={line.focused || undefined}
        style={{ paddingInlineStart: Math.min(line.depth, 12) * 10 }} className={`whitespace-pre-wrap break-all ${line.focused ? "rounded border border-indigo-500 bg-indigo-500/15 text-tone-indigo" : ""}`}>{line.text}</div>)}
    </div>
  </section>;
}
