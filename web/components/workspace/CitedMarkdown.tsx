"use client";

import { Fragment } from "react";
import { formatCitationLabel } from "./api";
import { parseInlineTokens, parseMarkdownBlocks } from "./markdownParser";
import type { Citation } from "./types";

function InlineContent({
  text,
  citations,
  onCitation,
}: {
  text: string;
  citations?: Citation[];
  onCitation?: (citation: Citation, all: Citation[]) => void;
}) {
  const tokens = parseInlineTokens(text);
  const all = citations ?? [];

  return (
    <>
      {tokens.map((token, idx) => {
        if (token.type === "br") {
          return <br key={idx} />;
        }
        if (token.type === "citation") {
          const matched = all.find((item) => item.index === token.index);
          if (matched && onCitation) {
            return (
              <button
                type="button"
                key={idx}
                title={formatCitationLabel(matched)}
                onClick={() => onCitation(matched, all)}
                className="mx-0.5 rounded border border-indigo-500/40 bg-indigo-500/10 px-1 font-mono text-xs text-tone-indigo"
              >
                {token.raw}
              </button>
            );
          }
          return <Fragment key={idx}>{token.raw}</Fragment>;
        }
        if (token.type === "code") {
          return (
            <code key={idx} className="rounded bg-ws-rail px-1 py-0.5 font-mono text-xs">
              {token.text}
            </code>
          );
        }
        if (token.type === "strong") {
          return (
            <strong key={idx} className="font-semibold">
              {token.text}
            </strong>
          );
        }
        if (token.type === "em") {
          return (
            <em key={idx} className="italic">
              {token.text}
            </em>
          );
        }
        if (token.type === "link") {
          return (
            <a
              key={idx}
              href={token.href}
              target="_blank"
              rel="noopener noreferrer"
              className="text-tone-indigo underline hover:opacity-80"
            >
              {token.label}
            </a>
          );
        }
        return <Fragment key={idx}>{token.text}</Fragment>;
      })}
    </>
  );
}

export function CitedMarkdown({
  content,
  citations,
  onCitation,
}: {
  content: string;
  citations?: Citation[];
  onCitation?: (citation: Citation, all: Citation[]) => void;
}) {
  const blocks = parseMarkdownBlocks(content);
  if (blocks.length === 0) return null;

  return (
    <div className="space-y-2.5 break-words text-sm leading-relaxed">
      {blocks.map((block, index) => {
        switch (block.type) {
          case "heading": {
            const cls =
              block.level <= 2
                ? "mt-3 text-base font-semibold tracking-tight text-foreground first:mt-0"
                : "mt-2 text-sm font-semibold text-foreground first:mt-0";
            return (
              <p key={index} className={cls}>
                <InlineContent text={block.text} citations={citations} onCitation={onCitation} />
              </p>
            );
          }
          case "hr":
            return <hr key={index} className="my-3 border-ws-line" />;
          case "code":
            return (
              <pre
                key={index}
                className="overflow-x-auto rounded-lg border border-ws-line bg-ws-rail p-3 font-mono text-xs leading-relaxed text-foreground"
              >
                <code>{block.code}</code>
              </pre>
            );
          case "table":
            return (
              <div key={index} className="overflow-x-auto rounded-lg border border-ws-line">
                <table className="w-full border-collapse text-left text-xs">
                  <thead className="border-b border-ws-line bg-ws-rail text-ws-muted">
                    <tr>
                      {block.headers.map((header, hIdx) => (
                        <th key={hIdx} scope="col" className="px-2.5 py-1.5 font-medium">
                          <InlineContent text={header} citations={citations} onCitation={onCitation} />
                        </th>
                      ))}
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-ws-line">
                    {block.rows.map((row, rIdx) => (
                      <tr key={rIdx} className="hover:bg-ws-hover">
                        {block.headers.map((_, cIdx) => (
                          <td key={cIdx} className="px-2.5 py-1.5 align-top">
                            <InlineContent text={row[cIdx] ?? ""} citations={citations} onCitation={onCitation} />
                          </td>
                        ))}
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            );
          case "blockquote":
            return (
              <blockquote
                key={index}
                className="border-l-2 border-indigo-500/50 bg-ws-rail/60 py-1 pl-3 pr-2 text-xs text-ws-muted"
              >
                {block.lines.map((line, lIdx) => (
                  <p key={lIdx}>
                    <InlineContent text={line} citations={citations} onCitation={onCitation} />
                  </p>
                ))}
              </blockquote>
            );
          case "ul":
            return (
              <ul key={index} className="list-disc space-y-1 pl-5">
                {block.items.map((item, iIdx) => (
                  <li key={iIdx}>
                    <InlineContent text={item} citations={citations} onCitation={onCitation} />
                  </li>
                ))}
              </ul>
            );
          case "ol":
            return (
              <ol key={index} start={block.start} className="list-decimal space-y-1 pl-5">
                {block.items.map((item, iIdx) => (
                  <li key={iIdx}>
                    <InlineContent text={item} citations={citations} onCitation={onCitation} />
                  </li>
                ))}
              </ol>
            );
          case "paragraph":
            return (
              <p key={index} className="whitespace-pre-wrap">
                <InlineContent text={block.text} citations={citations} onCitation={onCitation} />
              </p>
            );
        }
      })}
    </div>
  );
}
