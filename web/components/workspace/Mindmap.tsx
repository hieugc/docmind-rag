"use client";

import { useEffect, useId, useState } from "react";

export function Mindmap({ content }: { content: string }) {
  const instanceId = useId().replace(/[^a-z\d]/gi, "");
  const [image, setImage] = useState<string>();
  const [failed, setFailed] = useState(false);
  const [theme, setTheme] = useState<"dark" | "default">(() =>
    typeof window !== "undefined" && window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "default",
  );
  useEffect(() => {
    const mq = window.matchMedia("(prefers-color-scheme: dark)");
    const onChange = () => setTheme(mq.matches ? "dark" : "default");
    mq.addEventListener("change", onChange);
    return () => mq.removeEventListener("change", onChange);
  }, []);
  useEffect(() => {
    let alive = true;
    const start = content.search(/^\s*mindmap\s*$/m);
    const source = (start < 0 ? content : content.slice(start)).split("```")[0].trim();
    void import("mermaid").then(async ({ default: mermaid }) => {
      mermaid.initialize({ startOnLoad: false, securityLevel: "strict", theme, maxTextSize: 10_000 });
      const { svg } = await mermaid.render(`mindmap-${instanceId}`, source);
      if (alive) setImage(`data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`);
    }).catch(() => { if (alive) setFailed(true); });
    return () => { alive = false; };
  }, [content, instanceId, theme]);

  if (failed) return <pre className="whitespace-pre-wrap break-words p-3 text-xs">{content}</pre>;
  if (!image) return <p className="p-4 text-xs text-ws-muted">Rendering mindmap…</p>;
  return (
    // Mermaid returns a generated SVG data URL, which Next's image optimizer does not need to proxy.
    // eslint-disable-next-line @next/next/no-img-element
    <img src={image} alt="Mindmap of selected notebook sources" className="mx-auto block max-h-[65dvh] w-full object-contain p-5" />
  );
}
