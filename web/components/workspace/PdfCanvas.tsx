"use client";

import { useEffect, useRef, useState } from "react";
import type { PDFDocumentLoadingTask, PDFDocumentProxy, RenderTask } from "pdfjs-dist";
import { API_URL } from "./api";

export function PdfCanvas({ path, page, bbox, onError }: { path: string; page: number; bbox?: number[] | null; onError: (error: unknown) => void }) {
  const canvas = useRef<HTMLCanvasElement>(null);
  const holder = useRef<HTMLDivElement>(null);
  const highlightRef = useRef<HTMLDivElement>(null);
  const onErrorRef = useRef(onError);
  const [width, setWidth] = useState(0);
  const [loadedDoc, setLoadedDoc] = useState<{ path: string; doc: PDFDocumentProxy } | null>(null);
  const [renderKey, setRenderKey] = useState(0);
  const [highlight, setHighlight] = useState<{ left: number; top: number; width: number; height: number }>();
  const activeDoc = loadedDoc?.path === path ? loadedDoc.doc : null;
  const pages = activeDoc?.numPages;

  useEffect(() => {
    onErrorRef.current = onError;
  }, [onError]);

  useEffect(() => {
    const element = holder.current;
    if (!element) return;
    let timer: number | undefined;
    const resize = new ResizeObserver(([entry]) => {
      const next = Math.floor(entry.contentRect.width);
      if (!next) return;
      window.clearTimeout(timer);
      timer = window.setTimeout(() => setWidth((prev) => (prev === next ? prev : next)), 120);
    });
    resize.observe(element);
    return () => {
      window.clearTimeout(timer);
      resize.disconnect();
    };
  }, []);

  useEffect(() => {
    let alive = true;
    let loading: PDFDocumentLoadingTask | undefined;
    void (async () => {
      const pdf = await import("pdfjs-dist");
      if (!alive) return;
      pdf.GlobalWorkerOptions.workerSrc = new URL("pdfjs-dist/build/pdf.worker.min.mjs", import.meta.url).toString();
      loading = pdf.getDocument({ url: `${API_URL}${path}`, withCredentials: true });
      const document = await loading.promise;
      if (!alive) {
        void loading.destroy().catch(() => {});
        return;
      }
      setLoadedDoc({ path, doc: document });
    })().catch((error) => { if (alive) onErrorRef.current(error); });
    return () => {
      alive = false;
      void loading?.destroy().catch(() => {});
    };
  }, [path]);

  const activeRenderRef = useRef<RenderTask | null>(null);

  useEffect(() => {
    if (!activeDoc || !width) return;
    let alive = true;
    let rendering: RenderTask | undefined;
    let sourcePage: Awaited<ReturnType<typeof activeDoc.getPage>> | undefined;
    void (async () => {
      if (activeRenderRef.current) {
        activeRenderRef.current.cancel();
        await activeRenderRef.current.promise.catch(() => {});
        activeRenderRef.current = null;
      }
      if (!alive) return;
      sourcePage = await activeDoc.getPage(page);
      if (!alive || !canvas.current) return;
      const base = sourcePage.getViewport({ scale: 1 });
      const viewport = sourcePage.getViewport({ scale: width / base.width });
      const ratio = Math.min(window.devicePixelRatio, 2);
      const element = canvas.current;
      element.width = Math.floor(viewport.width * ratio);
      element.height = Math.floor(viewport.height * ratio);
      element.style.aspectRatio = `${viewport.width} / ${viewport.height}`;
      if (bbox?.length === 4 && bbox.every(Number.isFinite)) {
        const [x1, y1] = viewport.convertToViewportPoint(bbox[0], bbox[1]);
        const [x2, y2] = viewport.convertToViewportPoint(bbox[2], bbox[3]);
        setHighlight({
          left: 100 * Math.min(x1, x2) / viewport.width,
          top: 100 * Math.min(y1, y2) / viewport.height,
          width: 100 * Math.abs(x2 - x1) / viewport.width,
          height: 100 * Math.abs(y2 - y1) / viewport.height,
        });
      } else {
        setHighlight(undefined);
      }
      rendering = sourcePage.render({ canvas: element, viewport, transform: ratio === 1 ? undefined : [ratio, 0, 0, ratio, 0, 0] });
      activeRenderRef.current = rendering;
      await rendering.promise;
      if (alive) setRenderKey((current) => current + 1);
    })().catch((error) => {
      if (alive) onErrorRef.current(error);
    }).finally(() => {
      if (rendering && activeRenderRef.current === rendering) activeRenderRef.current = null;
      sourcePage?.cleanup();
    });
    return () => {
      alive = false;
      rendering?.cancel();
    };
  }, [activeDoc, bbox, page, width]);

  useEffect(() => {
    if (highlight && highlightRef.current) {
      highlightRef.current.scrollIntoView({ block: "center", behavior: "smooth" });
    }
  }, [highlight, renderKey]);

  return (
    <div className="min-w-0">
      <p className="mb-2 font-mono text-[11px] text-ws-muted tabular-nums">Page {page}{pages ? ` of ${pages}` : ""}</p>
      <div ref={holder} className="relative w-full overflow-hidden rounded-xl border border-ws-line bg-background">
        <canvas ref={canvas} aria-label={`PDF page ${page}`} className="block h-auto w-full" />
        {highlight && <div ref={highlightRef} aria-label="Citation bounding box" className="pointer-events-none absolute border-2 border-indigo-500 bg-indigo-500/10"
          style={{ left: `${highlight.left}%`, top: `${highlight.top}%`, width: `${highlight.width}%`, height: `${highlight.height}%` }}>
          <span className="absolute top-0 left-0 rounded-br bg-primary px-1.5 py-0.5 font-mono text-[10px] text-white">bbox</span>
        </div>}
      </div>
    </div>
  );
}
