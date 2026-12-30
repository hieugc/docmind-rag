export type MarkdownBlock =
  | { type: "heading"; level: number; text: string }
  | { type: "hr" }
  | { type: "code"; lang: string; code: string }
  | { type: "table"; headers: string[]; rows: string[][] }
  | { type: "blockquote"; lines: string[] }
  | { type: "ul"; items: string[] }
  | { type: "ol"; start: number; items: string[] }
  | { type: "paragraph"; text: string };

export type InlineToken =
  | { type: "text"; text: string }
  | { type: "br" }
  | { type: "citation"; index: number; raw: string }
  | { type: "code"; text: string }
  | { type: "strong"; text: string }
  | { type: "em"; text: string }
  | { type: "link"; label: string; href: string };

const TABLE_SEP_RE = /^\s*\|?\s*:?-{2,}:?\s*(?:\|\s*:?-{2,}:?\s*)+\|?\s*$/;
const HR_RE = /^\s*(?:---+|\*\*\*+|___+)\s*$/;
const HEADING_RE = /^(#{1,6})\s+(.+)$/;
const UL_RE = /^\s*[-*•]\s+(.+)$/;
const OL_RE = /^\s*(\d{1,3})[.)]\s+(.+)$/;
const BLOCKQUOTE_RE = /^\s*>\s?(.*)$/;
const SAFE_HTTP_RE = /^https?:\/\/[^\s<>]+$/i;
const BR_RE = /^<br\s*\/?>$/i;

function splitTableRow(line: string): string[] {
  let trimmed = line.trim();
  if (trimmed.startsWith("|")) trimmed = trimmed.slice(1);
  if (trimmed.endsWith("|") && !trimmed.endsWith("\\|")) trimmed = trimmed.slice(0, -1);
  return trimmed.split(/(?<!\\)\|/).map((cell) => cell.replace(/\\\|/g, "|").trim());
}

export function parseMarkdownBlocks(content: string): MarkdownBlock[] {
  const normalized = content.replace(/\r\n/g, "\n");
  const lines = normalized.split("\n");
  const blocks: MarkdownBlock[] = [];
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];
    const trimmed = line.trim();

    if (!trimmed) {
      i++;
      continue;
    }

    // Fenced code block
    if (trimmed.startsWith("```")) {
      const lang = trimmed.slice(3).trim().slice(0, 32);
      const codeLines: string[] = [];
      i++;
      while (i < lines.length && !lines[i].trim().startsWith("```")) {
        codeLines.push(lines[i]);
        i++;
      }
      if (i < lines.length) i++;
      blocks.push({ type: "code", lang, code: codeLines.join("\n") });
      continue;
    }

    // Horizontal rule
    if (HR_RE.test(trimmed)) {
      blocks.push({ type: "hr" });
      i++;
      continue;
    }

    // Heading
    const headingMatch = HEADING_RE.exec(trimmed);
    if (headingMatch) {
      blocks.push({ type: "heading", level: headingMatch[1].length, text: headingMatch[2].trim() });
      i++;
      continue;
    }

    // GFM table
    if (trimmed.includes("|") && i + 1 < lines.length && TABLE_SEP_RE.test(lines[i + 1])) {
      const headers = splitTableRow(line);
      const rows: string[][] = [];
      i += 2;
      while (i < lines.length && lines[i].trim().includes("|") && !lines[i].trim().startsWith("```")) {
        rows.push(splitTableRow(lines[i]));
        i++;
      }
      blocks.push({ type: "table", headers, rows });
      continue;
    }

    // Blockquote
    if (BLOCKQUOTE_RE.test(line)) {
      const quoteLines: string[] = [];
      while (i < lines.length) {
        const m = BLOCKQUOTE_RE.exec(lines[i]);
        if (!m) break;
        quoteLines.push(m[1]);
        i++;
      }
      blocks.push({ type: "blockquote", lines: quoteLines });
      continue;
    }

    // Unordered list (coalesce items separated by blank lines into one list)
    if (UL_RE.test(line)) {
      const items: string[] = [];
      while (i < lines.length) {
        const m = UL_RE.exec(lines[i]);
        if (m) {
          items.push(m[1].trim());
          i++;
          continue;
        }
        if (!lines[i].trim()) {
          let lookahead = i + 1;
          while (lookahead < lines.length && !lines[lookahead].trim()) lookahead++;
          if (lookahead < lines.length && UL_RE.test(lines[lookahead])) {
            i = lookahead;
            continue;
          }
        }
        break;
      }
      blocks.push({ type: "ul", items });
      continue;
    }

    // Ordered list (preserve start number and coalesce items separated by blank lines)
    const firstOl = OL_RE.exec(line);
    if (firstOl) {
      const start = Math.max(1, Number(firstOl[1]) || 1);
      const items: string[] = [];
      while (i < lines.length) {
        const m = OL_RE.exec(lines[i]);
        if (m) {
          items.push(m[2].trim());
          i++;
          continue;
        }
        if (!lines[i].trim()) {
          let lookahead = i + 1;
          while (lookahead < lines.length && !lines[lookahead].trim()) lookahead++;
          if (lookahead < lines.length && OL_RE.test(lines[lookahead])) {
            i = lookahead;
            continue;
          }
        }
        break;
      }
      blocks.push({ type: "ol", start, items });
      continue;
    }

    // Paragraph (coalesce contiguous plain lines)
    const paraLines: string[] = [];
    while (i < lines.length) {
      const cur = lines[i];
      const curTrim = cur.trim();
      if (
        !curTrim
        || curTrim.startsWith("```")
        || HR_RE.test(curTrim)
        || HEADING_RE.test(curTrim)
        || BLOCKQUOTE_RE.test(cur)
        || UL_RE.test(cur)
        || OL_RE.test(cur)
        || (curTrim.includes("|") && i + 1 < lines.length && TABLE_SEP_RE.test(lines[i + 1]))
      ) {
        break;
      }
      paraLines.push(cur);
      i++;
    }
    if (paraLines.length > 0) {
      blocks.push({ type: "paragraph", text: paraLines.join("\n") });
    }
  }

  return blocks;
}

const INLINE_RE = /(<br\s*\/?>|!\[[^\]]*\]\([^)]*\)|\[[^\]\n]+\]\([^)\n]+\)|\[\d+\]|`[^`\n]+`|\*\*[^*\n]+\*\*|\*[^*\n]+\*)/gi;

export function parseInlineTokens(text: string): InlineToken[] {
  const tokens: InlineToken[] = [];
  for (const part of text.split(INLINE_RE)) {
    if (!part) continue;
    if (BR_RE.test(part)) {
      tokens.push({ type: "br" });
      continue;
    }
    // Never render external <img> elements (prevents tracking pixels & untrusted image fetches); emit alt text only.
    if (part.startsWith("![")) {
      const closeAlt = part.indexOf("]");
      const alt = closeAlt > 2 ? part.slice(2, closeAlt).trim() : "";
      tokens.push({ type: "text", text: alt ? `[Image: ${alt}]` : "[Image]" });
      continue;
    }
    const citMatch = /^\[(\d+)\]$/.exec(part);
    if (citMatch) {
      tokens.push({ type: "citation", index: Number(citMatch[1]), raw: part });
      continue;
    }
    if (part.startsWith("[") && part.includes("](") && part.endsWith(")")) {
      const splitIdx = part.indexOf("](");
      const label = part.slice(1, splitIdx);
      const href = part.slice(splitIdx + 2, -1).trim();
      if (SAFE_HTTP_RE.test(href)) {
        tokens.push({ type: "link", label, href });
      } else {
        // Strip javascript:, data:, vbscript:, or malformed links to inert plain text.
        tokens.push({ type: "text", text: label });
      }
      continue;
    }
    if (part.startsWith("`") && part.endsWith("`") && part.length > 2) {
      tokens.push({ type: "code", text: part.slice(1, -1) });
      continue;
    }
    if (part.startsWith("**") && part.endsWith("**") && part.length > 4) {
      tokens.push({ type: "strong", text: part.slice(2, -2) });
      continue;
    }
    if (part.startsWith("*") && part.endsWith("*") && part.length > 2) {
      tokens.push({ type: "em", text: part.slice(1, -1) });
      continue;
    }
    tokens.push({ type: "text", text: part });
  }
  return tokens;
}
