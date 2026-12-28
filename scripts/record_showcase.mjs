#!/usr/bin/env node
/**
 * Reproducible headless Chrome CDP + FFmpeg showcase recorder for DocMind RAG.
 *
 * Captures a silent 1920x1080 MP4 (< 10 MB, ~75-90s) and condensed 960x540
 * README highlight GIF (< 5 MB) across the 3 interactive HTML diagrams and
 * 6 live UI scenes, compositing translucent PIL chapter pills via FFmpeg.
 */

import { execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import http from "node:http";
import net from "node:net";
import os from "node:os";
import path from "node:path";

const ROOT = path.resolve(import.meta.dirname, "..");

const CHAPTERS = [
  { id: "01", label: "01 · 4-Layer Architecture & Stack" },
  { id: "02", label: "02 · Cross-Route Upload Queue & Badge" },
  { id: "03", label: "03 · LayoutDecoupledVision & OCR Inspector" },
  { id: "04", label: "04 · Adaptive 3-Tier RAG & Citations" },
  { id: "05", label: "05 · Studio Mindmap, Audio & Notes" },
  { id: "06", label: "06 · Calibrated Eval, Settings & Quotas" },
];

const QUERIES = {
  q1: "What is the standard deduction for Single and Married filing jointly on Form 1040?",
  q2: "What is the total Sales by Country?",
  q3: "In invoice TOSL108, who are the supplier and customer, and what is the payable amount?",
  q4: "What is the penalty for driving over the highway speed limit in Canada in 2026?",
};

function parseArgs(argv) {
  const opts = {
    api: process.env.DOCMIND_API_URL || "http://localhost:5080",
    web: process.env.DOCMIND_WEB_URL || "http://localhost:3000",
    adminKey: process.env.DOCMIND_ADMIN_KEY || "docmind-admin-dev-key",
    outMp4: path.join(ROOT, "docs/images/docmind-showcase.mp4"),
    outGif: path.join(ROOT, "docs/images/docmind-showcase.gif"),
    outPoster: path.join(ROOT, "docs/images/docmind-showcase-poster.png"),
    chrome:
      process.env.CHROME_BIN ||
      "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
    keepArtifacts: false,
  };
  for (let i = 0; i < argv.length; i++) {
    const k = argv[i];
    if (k === "--keep-artifacts") {
      opts.keepArtifacts = true;
      continue;
    }
    const v = argv[++i];
    if (v == null) throw new Error(`Missing value for ${k}`);
    if (k === "--api") opts.api = v.replace(/\/$/, "");
    else if (k === "--web") opts.web = v.replace(/\/$/, "");
    else if (k === "--admin-key") opts.adminKey = v;
    else if (k === "--out-mp4") opts.outMp4 = path.resolve(v);
    else if (k === "--out-gif") opts.outGif = path.resolve(v);
    else if (k === "--out-poster") opts.outPoster = path.resolve(v);
    else if (k === "--chrome") opts.chrome = v;
    else throw new Error(`Unknown option: ${k}`);
  }
  return opts;
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function resolveUploadFiles() {
  const candidates = [
    [
      "test-corpus/raw/07_kaggle_scanned_ocr/samples/03_upside_down_180_compliance_scan.pdf",
      "03_upside_down_180_compliance_scan.pdf",
    ],
    [
      "test-corpus/raw/07_kaggle_scanned_ocr/samples/05_noisy_warehouse_manifest.png",
      "05_noisy_warehouse_manifest.png",
    ],
    [
      "test-corpus/trimmed/04_esp32-s3-datasheet.trimmed.pdf",
      "04_esp32-s3-datasheet.trimmed.pdf",
    ],
    [
      "test-corpus/raw/10_ubl-invoice-2.1.xml",
      "10_ubl-invoice-2.1.xml",
    ],
  ];
  return candidates.map(([rel, deskName]) => {
    const repoPath = path.join(ROOT, rel);
    if (fs.existsSync(repoPath)) return repoPath;
    const desktopPath = path.join(os.homedir(), "Desktop/docmind-demo-files", deskName);
    if (fs.existsSync(desktopPath)) return desktopPath;
    throw new Error(`Missing demo upload fixture: ${repoPath}`);
  });
}

async function getFreePort() {
  return await new Promise((resolve, reject) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", reject);
    srv.listen(0, "127.0.0.1", () => {
      const { port } = srv.address();
      srv.close(() => resolve(port));
    });
  });
}

function startDiagramServer() {
  const diagramDir = path.join(ROOT, "docs/diagrams");
  const server = http.createServer((req, res) => {
    const name = decodeURIComponent((req.url || "/").split("?")[0]).replace(/^\/+/, "");
    const safePath = path.resolve(diagramDir, name || "docmind-architecture.html");
    if (!safePath.startsWith(diagramDir + path.sep) || !fs.existsSync(safePath)) {
      res.writeHead(404);
      res.end("Not found");
      return;
    }
    res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
    fs.createReadStream(safePath).pipe(res);
  });
  return new Promise((resolve, reject) => {
    server.on("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const { port } = server.address();
      resolve({ server, baseUrl: `http://127.0.0.1:${port}` });
    });
  });
}

async function checkPrerequisites(opts) {
  const [health, webRes, teiOk] = await Promise.all([
    fetch(`${opts.api}/health/ready`).then(async (r) => ({ ok: r.ok, status: r.status, text: await r.text() })),
    fetch(`${opts.web}/`).then((r) => ({ ok: r.ok, status: r.status })),
    fetch("http://127.0.0.1:8081/health").then((r) => r.ok).catch(() => false),
  ]);
  if (!health.ok) throw new Error(`API not ready (${health.status}): ${health.text}`);
  if (!webRes.ok) throw new Error(`Web UI not ready (${webRes.status})`);
  if (!teiOk) console.warn("WARN: TEI health endpoint on :8081 did not return 200; continuing anyway.");
  if (!fs.existsSync(opts.chrome)) throw new Error(`Chrome not found: ${opts.chrome}`);
  execFileSync("ffmpeg", ["-version"], { stdio: "ignore" });
  execFileSync("python3", ["-c", "import PIL"], { stdio: "ignore" });
}

class AdminApi {
  constructor(apiUrl, adminKey) {
    this.apiUrl = apiUrl;
    this.adminKey = adminKey;
    this.cookie = "";
  }

  async auth() {
    const res = await fetch(`${this.apiUrl}/api/auth/admin/login`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ adminKey: this.adminKey }),
    });
    if (!res.ok) throw new Error(`Admin login failed (${res.status}): ${await res.text()}`);
    const setCookie = res.headers.get("set-cookie");
    if (setCookie) this.cookie = setCookie.split(";")[0];
  }

  async req(method, relPath, body) {
    const headers = { "X-Admin-Key": this.adminKey };
    if (this.cookie) headers.Cookie = this.cookie;
    if (body !== undefined) headers["Content-Type"] = "application/json";
    const res = await fetch(`${this.apiUrl}${relPath}`, {
      method,
      headers,
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });
    const text = await res.text();
    if (!res.ok) throw new Error(`${method} ${relPath} failed (${res.status}): ${text}`);
    return text ? JSON.parse(text) : null;
  }

  async waitPendingJobs(notebookId, timeoutMs = 45000) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
      const docs = await this.req("GET", `/api/documents?notebookId=${notebookId}`);
      const busy = docs.filter((d) => d.status === "Processing" || d.status === 0);
      if (busy.length === 0) return docs;
      await sleep(750);
    }
    return this.req("GET", `/api/documents?notebookId=${notebookId}`);
  }

  async resetShowcaseState({ waitForProcessing = true } = {}) {
    await this.auth();
    const notebooks = await this.req("GET", "/api/notebooks");
    const demoReady = notebooks.find((n) => n.title === "Demo Ready (Multi-Format RAG)");
    const uploadQueue = notebooks.find((n) => n.title === "Live Upload Queue");
    if (!demoReady || !uploadQueue) {
      throw new Error("Expected notebooks 'Demo Ready (Multi-Format RAG)' and 'Live Upload Queue'.");
    }

    if (waitForProcessing) await this.waitPendingJobs(uploadQueue.id, 45000);
    const queueDocs = await this.req("GET", `/api/documents?notebookId=${uploadQueue.id}`);
    for (const d of queueDocs) {
      await this.req("DELETE", `/api/documents/${d.id}?preserveLogs=false`);
    }

    const sessions = await this.req("GET", `/api/notebooks/${demoReady.id}/sessions`);
    for (const s of sessions) {
      await this.req("DELETE", `/api/sessions/${s.id}`);
    }

    const notes = await this.req("GET", `/api/notebooks/${demoReady.id}/notes`);
    for (const n of notes) {
      await this.req("DELETE", `/api/notes/${n.id}`);
    }

    const readyDocs = await this.req("GET", `/api/documents?notebookId=${demoReady.id}`);
    console.log(
      `[reset] Demo Ready: ${readyDocs.length} docs, 0 sessions, 0 notes | Live Upload Queue: 0 docs`,
    );
    return { demoReadyId: demoReady.id, uploadQueueId: uploadQueue.id };
  }
}

class CdpSession {
  constructor(wsUrl) {
    this.wsUrl = wsUrl;
    this.nextId = 1;
    this.pending = new Map();
    this.handlers = new Map();
    this.ws = null;
  }

  async connect() {
    this.ws = new WebSocket(this.wsUrl);
    await new Promise((resolve, reject) => {
      this.ws.addEventListener("open", resolve, { once: true });
      this.ws.addEventListener("error", (e) => reject(e.error || new Error("WebSocket error")), {
        once: true,
      });
    });
    this.ws.addEventListener("message", (event) => {
      const msg = JSON.parse(event.data);
      if (msg.id) {
        const entry = this.pending.get(msg.id);
        if (!entry) return;
        this.pending.delete(msg.id);
        if (msg.error) entry.reject(new Error(`${entry.method}: ${msg.error.message}`));
        else entry.resolve(msg.result);
      } else if (msg.method) {
        const list = this.handlers.get(msg.method);
        if (list) for (const fn of list) fn(msg.params || {});
      }
    });
  }

  send(method, params = {}) {
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { method, resolve, reject });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }

  on(method, fn) {
    if (!this.handlers.has(method)) this.handlers.set(method, []);
    this.handlers.get(method).push(fn);
  }

  async evalJs(expr) {
    const res = await this.send("Runtime.evaluate", {
      expression: expr,
      awaitPromise: true,
      returnByValue: true,
    });
    if (res.exceptionDetails) {
      throw new Error(
        `evalJs failed: ${res.exceptionDetails.text} ${JSON.stringify(res.exceptionDetails.exception?.description || "")}`,
      );
    }
    return res.result?.value;
  }

  async waitFor(expr, timeoutMs = 30000, pollMs = 150) {
    const start = Date.now();
    while (Date.now() - start < timeoutMs) {
      const val = await this.evalJs(`Boolean(${expr})`);
      if (val) return true;
      await sleep(pollMs);
    }
    const diag = await this.evalJs(
      `({ href: location.href, heading: document.querySelector('h2')?.textContent || '' })`,
    ).catch(() => ({}));
    throw new Error(`Timed out (${timeoutMs}ms) waiting for: ${expr} at ${JSON.stringify(diag)}`);
  }

  async close() {
    if (this.ws && this.ws.readyState === WebSocket.OPEN) {
      this.ws.close();
    }
  }
}

async function launchChrome(chromeBin, userDataDir, port) {
  const proc = spawn(
    chromeBin,
    [
      "--headless=new",
      "--no-sandbox",
      "--disable-gpu",
      "--hide-scrollbars",
      "--mute-audio",
      "--window-size=1920,1080",
      "--force-device-scale-factor=1",
      `--remote-debugging-port=${port}`,
      `--user-data-dir=${userDataDir}`,
      "about:blank",
    ],
    { stdio: "ignore" },
  );

  for (let i = 0; i < 60; i++) {
    try {
      const res = await fetch(`http://127.0.0.1:${port}/json/list`);
      if (res.ok) {
        const list = await res.json();
        const pageTarget = list.find((t) => t.type === "page");
        if (pageTarget) return { proc, pageTarget };
      }
    } catch {
      // Chrome still initializing.
    }
    await sleep(150);
  }
  proc.kill("SIGKILL");
  throw new Error("Chrome DevTools did not start in time");
}

async function configurePageTab(cdp) {
  await cdp.send("Page.enable");
  await cdp.send("DOM.enable");
  await cdp.send("Runtime.enable");
  await cdp.send("Emulation.setDeviceMetricsOverride", {
    width: 1920,
    height: 1080,
    deviceScaleFactor: 1,
    mobile: false,
  });
  await cdp.send("Emulation.setEmulatedMedia", {
    features: [{ name: "color-scheme", value: "dark" }],
  });
}

async function snapFrame(cdp, destPath) {
  const { data } = await cdp.send("Page.captureScreenshot", { format: "png" });
  fs.writeFileSync(destPath, Buffer.from(data, "base64"));
}

async function clickSelector(cdp, selector) {
  const rect = await cdp.evalJs(`(() => {
    const candidates = Array.from(document.querySelectorAll(${JSON.stringify(selector)}));
    const el = candidates.find((node) => {
      const r = node.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    });
    if (!el) return null;
    el.scrollIntoView({ behavior: 'instant', block: 'center', inline: 'center' });
    const r = el.getBoundingClientRect();
    el.click();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2, w: r.width, h: r.height };
  })()`);
  if (!rect || rect.w === 0 || rect.h === 0) {
    throw new Error(`Visible element not found for selector: ${selector}`);
  }
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mouseMoved",
    x: rect.x,
    y: rect.y,
  });
}

async function clickByText(cdp, selector, textFragment, { exact = false, last = false } = {}) {
  const rect = await cdp.evalJs(`(() => {
    const nodes = Array.from(document.querySelectorAll(${JSON.stringify(selector)}));
    const matches = nodes.filter((el) => {
      const r = el.getBoundingClientRect();
      if (r.width === 0 || r.height === 0) return false;
      const t = (el.textContent || '').trim();
      return ${exact} ? t === ${JSON.stringify(textFragment)} : t.includes(${JSON.stringify(textFragment)});
    });
    const el = ${last} ? matches.at(-1) : matches[0];
    if (!el) return null;
    el.scrollIntoView({ behavior: 'instant', block: 'center', inline: 'center' });
    const r = el.getBoundingClientRect();
    el.click();
    return { x: r.left + r.width / 2, y: r.top + r.height / 2, w: r.width, h: r.height };
  })()`);
  if (!rect || rect.w === 0 || rect.h === 0) {
    throw new Error(`Visible button matching "${textFragment}" not found in ${selector}`);
  }
  await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x: rect.x, y: rect.y });
}

async function setSelectByText(cdp, selector, labelSubstring) {
  const ok = await cdp.evalJs(`(() => {
    const sel = document.querySelector(${JSON.stringify(selector)});
    if (!sel) return false;
    const opt = Array.from(sel.options).find((o) => (o.textContent || '').includes(${JSON.stringify(labelSubstring)}));
    if (!opt) return false;
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(sel, opt.value);
    sel.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  })()`);
  if (!ok) throw new Error(`Option matching "${labelSubstring}" not found in ${selector}`);
}

async function setReactInput(cdp, selector, value) {
  const ok = await cdp.evalJs(`(() => {
    const el = document.querySelector(${JSON.stringify(selector)});
    if (!el) return false;
    el.focus();
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(el, ${JSON.stringify(value)});
    el.dispatchEvent(new Event('input', { bubbles: true }));
    return true;
  })()`);
  if (!ok) throw new Error(`Input not found: ${selector}`);
}

async function sendChatQuery(cdp, queryText, expectedAssistantCount) {
  await setReactInput(cdp, 'input[aria-label="Ask across selected sources"]', queryText);
  await sleep(250);
  await clickSelector(cdp, 'form button[type="submit"]');
  await cdp.waitFor(
    `document.querySelectorAll('article.ws-card').length >= ${expectedAssistantCount}`,
    15000,
  );
  await cdp.waitFor(
    `(() => {
      const inp = document.querySelector('input[aria-label="Ask across selected sources"]');
      const cards = document.querySelectorAll('article.ws-card');
      const last = cards[cards.length - 1];
      return inp && !inp.disabled && last && !last.textContent.includes('Preparing an answer') && last.innerText.trim().length > 25;
    })()`,
    45000,
  );
  await sleep(450);
}

class TimelineRecorder {
  constructor(workDir) {
    this.workDir = workDir;
    this.framesDir = path.join(workDir, "frames");
    fs.mkdirSync(this.framesDir, { recursive: true });
    this.frameCounter = 0;
    this.segments = [];
    this.chapterRanges = new Map();
    this.highlights = [];
    this.activeCapture = null;
  }

  attach(cdp) {
    cdp.on("Page.screencastFrame", async (params) => {
      try {
        await cdp.send("Page.screencastFrameAck", { sessionId: params.sessionId });
      } catch {
        // Ignore late ack on stop.
      }
      const cap = this.activeCapture;
      if (!cap || cap.target !== cdp) return;
      const idx = ++this.frameCounter;
      const file = path.join(this.framesDir, `f_${String(idx).padStart(5, "0")}.png`);
      fs.writeFileSync(file, Buffer.from(params.data, "base64"));
      const tsMs = (params.metadata?.timestamp || Date.now() / 1000) * 1000;
      cap.rawFrames.push({ file, tsMs, wallMs: Date.now() });
    });
  }

  async runSegment(cdp, targetId, chapterId, fn, { maxWaitGapMs = 700, holdEndMs = 1500, gifSlice = false } = {}) {
    await cdp.send("Target.activateTarget", { targetId }).catch(() => {});
    const rawFrames = [];
    const cap = { target: cdp, rawFrames, startWall: Date.now() };
    this.activeCapture = cap;
    await cdp.send("Page.startScreencast", {
      format: "png",
      maxWidth: 1920,
      maxHeight: 1080,
      everyNthFrame: 1,
    });

    let err = null;
    try {
      await fn();
    } catch (e) {
      err = e;
    }

    // Ensure at least one crisp settled frame at the end of the action.
    const settleFile = path.join(
      this.framesDir,
      `f_${String(++this.frameCounter).padStart(5, "0")}.png`,
    );
    await snapFrame(cdp, settleFile);
    rawFrames.push({
      file: settleFile,
      tsMs: (rawFrames.at(-1)?.tsMs ?? 0) + 120,
      wallMs: Date.now(),
      isHoldTail: true,
    });

    await cdp.send("Page.stopScreencast").catch(() => {});
    this.activeCapture = null;
    if (err) throw err;

    const settledEntry = { file: rawFrames.at(-1)?.file, isHold: true };
    const entries = [];
    for (let i = 0; i < rawFrames.length; i++) {
      let durMs;
      if (i < rawFrames.length - 1) {
        const rawGap = Math.max(40, rawFrames[i + 1].tsMs - rawFrames[i].tsMs);
        durMs = Math.min(rawGap, maxWaitGapMs);
      } else {
        durMs = holdEndMs;
      }
      entries.push({
        file: rawFrames[i].file,
        durSec: durMs / 1000,
        chapterId,
        isHold: rawFrames[i].file === settledEntry.file,
      });
    }
    this.segments.push({ chapterId, entries, gifSlice });
  }

  buildConcatTimeline() {
    const CHAPTER_BUDGET_SEC = {
      "01": 4.5,
      "02": 10.5,
      "03": 14.0,
      "04": 34.0,
      "05": 11.0,
      "06": 10.0,
    };

    // Scale over-long streaming/spinner waits per chapter while preserving readable holds.
    for (const ch of CHAPTERS) {
      const chSegs = this.segments.filter((s) => s.chapterId === ch.id);
      const budget = CHAPTER_BUDGET_SEC[ch.id];
      if (!budget || !chSegs.length) continue;
      let holdSec = 0;
      let actionSec = 0;
      for (const seg of chSegs) {
        for (const e of seg.entries) {
          if (e.isHold) holdSec += e.durSec;
          else actionSec += e.durSec;
        }
      }
      if (holdSec + actionSec > budget && actionSec > 0.1) {
        const targetAction = Math.max(1.0, budget - holdSec);
        const factor = targetAction / actionSec;
        for (const seg of chSegs) {
          const kept = [];
          let carry = 0;
          for (const e of seg.entries) {
            if (e.isHold) {
              kept.push(e);
              continue;
            }
            carry += e.durSec * factor;
            if (carry >= 0.042) {
              kept.push({ ...e, durSec: carry });
              carry = 0;
            }
          }
          if (carry > 0 && kept.length) kept[kept.length - 1].durSec += carry;
          seg.entries = kept;
        }
      }
    }

    const timeline = [];
    let cursor = 0;
    for (const seg of this.segments) {
      const segStart = cursor;
      for (const entry of seg.entries) {
        timeline.push(entry);
        cursor += entry.durSec;
      }
      const segEnd = cursor;
      const existing = this.chapterRanges.get(seg.chapterId);
      if (!existing) {
        this.chapterRanges.set(seg.chapterId, { start: segStart, end: segEnd });
      } else {
        existing.end = segEnd;
      }
      if (seg.gifSlice) {
        this.highlights.push({ start: segStart, end: segEnd, chapterId: seg.chapterId });
      }
    }
    return { timeline, totalSec: cursor };
  }
}

function generateChapterPills(workDir) {
  const pillDir = path.join(workDir, "pills");
  fs.mkdirSync(pillDir, { recursive: true });
  const pyScript = `
import json, os, sys
from PIL import Image, ImageDraw, ImageFont

out_dir = sys.argv[1]
chapters = json.loads(sys.argv[2])
font_candidates = [
    "/System/Library/Fonts/SFNS.ttf",
    "/System/Library/Fonts/HelveticaNeue.ttc",
    "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
]
font_path = next((p for p in font_candidates if os.path.exists(p)), None)
font = ImageFont.truetype(font_path, 16) if font_path else ImageFont.load_default()

results = {}
for ch in chapters:
    label = ch["label"]
    scale = 2
    tmp = Image.new("RGBA", (1, 1))
    d = ImageDraw.Draw(tmp)
    bbox = d.textbbox((0, 0), label, font=ImageFont.truetype(font_path, 16 * scale) if font_path else font)
    tw = bbox[2] - bbox[0]
    th = bbox[3] - bbox[1]
    pad_x = 18 * scale
    dot_gap = 12 * scale
    dot_r = 4 * scale
    w = tw + pad_x * 2 + dot_r * 2 + dot_gap
    h = 34 * scale
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    draw.rounded_rectangle(
        [(1, 1), (w - 2, h - 2)],
        radius=17 * scale,
        fill=(15, 23, 42, 224),
        outline=(99, 102, 241, 175),
        width=1 * scale,
    )
    cy = h // 2
    cx = pad_x + dot_r
    draw.ellipse([(cx - dot_r, cy - dot_r), (cx + dot_r, cy + dot_r)], fill=(129, 140, 248, 255))
    draw.text(
        (cx + dot_r + dot_gap, cy - th // 2 - bbox[1]),
        label,
        font=ImageFont.truetype(font_path, 16 * scale) if font_path else font,
        fill=(241, 245, 249, 255),
    )
    final_img = img.resize((w // scale, h // scale), Image.Resampling.LANCZOS)
    p = os.path.join(out_dir, f"pill_{ch['id']}.png")
    final_img.save(p)
    results[ch["id"]] = p
print(json.dumps(results))
`;
  const raw = execFileSync("python3", ["-c", pyScript, pillDir, JSON.stringify(CHAPTERS)], {
    encoding: "utf8",
  });
  return JSON.parse(raw);
}

function normalizeFrameSizes(frames) {
  const uniqueFiles = Array.from(new Set(frames.map((f) => f.file)));
  const pyFix = `
import sys
from PIL import Image
for path in sys.stdin.read().splitlines():
    if not path:
        continue
    with Image.open(path) as im:
        if im.size != (1920, 1080) or im.mode != "RGB":
            fixed = im.convert("RGB").resize((1920, 1080), Image.Resampling.LANCZOS)
            fixed.save(path)
`;
  execFileSync("python3", ["-c", pyFix], {
    input: uniqueFiles.join("\n"),
    encoding: "utf8",
  });
}

function runFfmpeg(args, cwd) {
  try {
    execFileSync("ffmpeg", args, { stdio: "pipe", cwd });
  } catch (err) {
    const stderr = err.stderr ? err.stderr.toString("utf8").slice(-1600) : "";
    throw new Error(`ffmpeg failed (${err.status}):\n${stderr}`);
  }
}

function encodeShowcaseOutputs({ workDir, timeline, totalSec, chapterRanges, highlights, pills, opts, rawPosterPath }) {
  fs.mkdirSync(path.dirname(opts.outMp4), { recursive: true });
  fs.mkdirSync(path.dirname(opts.outGif), { recursive: true });
  fs.mkdirSync(path.dirname(opts.outPoster), { recursive: true });

  normalizeFrameSizes(timeline);

  const concatPath = path.join(workDir, "concat.txt");
  const lines = [];
  for (const item of timeline) {
    lines.push(`file '${item.file.replace(/'/g, "'\\''")}'`);
    lines.push(`duration ${item.durSec.toFixed(3)}`);
  }
  lines.push(`file '${timeline.at(-1).file.replace(/'/g, "'\\''")}'`);
  fs.writeFileSync(concatPath, lines.join("\n"));

  const ffInputs = ["-f", "concat", "-safe", "0", "-i", concatPath];
  const filterParts = ["[0:v]fps=24,scale=1920:1080,format=yuv420p[v0]"];
  let prev = "v0";
  let idx = 1;
  for (const ch of CHAPTERS) {
    const range = chapterRanges.get(ch.id);
    if (!range) continue;
    ffInputs.push("-i", pills[ch.id]);
    const next = `v${idx}`;
    const start = Math.max(0, range.start).toFixed(3);
    const end = Math.min(totalSec, range.end).toFixed(3);
    filterParts.push(
      `[${prev}][${idx}:v]overlay=x=(W-w)/2:y=9:enable='between(t,${start},${end})':eof_action=repeat[${next}]`,
    );
    prev = next;
    idx++;
  }
  const filterComplex = filterParts.join(";");

  const runEncodeMp4 = (videoBitrateK) => {
    const passLog = path.join(workDir, "ffmpeg2pass");
    const baseArgs = [
      "-y",
      ...ffInputs,
      "-filter_complex",
      filterComplex,
      "-map",
      `[${prev}]`,
      "-an",
      "-c:v",
      "libx264",
      "-pix_fmt",
      "yuv420p",
      "-preset",
      "medium",
      "-b:v",
      `${videoBitrateK}k`,
      "-maxrate",
      `${Math.round(videoBitrateK * 1.4)}k`,
      "-bufsize",
      `${Math.round(videoBitrateK * 2)}k`,
      "-passlogfile",
      passLog,
    ];
    runFfmpeg([...baseArgs, "-pass", "1", "-f", "null", "/dev/null"], workDir);
    runFfmpeg([...baseArgs, "-pass", "2", "-movflags", "+faststart", opts.outMp4], workDir);
  };

  // Target <= 9.2 MB so file stays strictly under GitHub / Workers thresholds.
  const targetKbps = Math.min(1050, Math.max(420, Math.floor((8.8 * 8192) / totalSec)));
  runEncodeMp4(targetKbps);
  let mp4Size = fs.statSync(opts.outMp4).size;
  if (mp4Size > 9.5 * 1024 * 1024) {
    const retryKbps = Math.floor(targetKbps * ((9.0 * 1024 * 1024) / mp4Size));
    runEncodeMp4(retryKbps);
    mp4Size = fs.statSync(opts.outMp4).size;
  }

  // Composite chapter 04 pill directly onto poster frame if rawPosterPath captured.
  if (rawPosterPath && fs.existsSync(rawPosterPath)) {
    runFfmpeg([
      "-y",
      "-i",
      rawPosterPath,
      "-i",
      pills["04"],
      "-filter_complex",
      "[0:v][1:v]overlay=x=(W-w)/2:y=9",
      "-frames:v",
      "1",
      opts.outPoster,
    ], workDir);
  }

  // Build condensed ~20-25s highlight GIF from representative moments across all 6 chapters.
  const gifTrimParts = [];
  const trimLabels = [];
  highlights.forEach((h, i) => {
    const len = h.end - h.start;
    const isCh4 = h.chapterId === "04";
    const take = Math.min(len, isCh4 ? 5.2 : h.chapterId === "03" ? 3.2 : 2.6);
    const s = isCh4
      ? Math.max(h.start, Math.min(h.end - take, h.start + len * 0.28))
      : Math.max(h.start, h.end - take - 0.2);
    const e = Math.min(h.end, s + take);
    const lbl = `g${i}`;
    gifTrimParts.push(
      `[0:v]trim=start=${s.toFixed(3)}:end=${e.toFixed(3)},setpts=PTS-STARTPTS[${lbl}]`,
    );
    trimLabels.push(`[${lbl}]`);
  });

  const encodeGif = (width, fps, maxColors) => {
    const palettePath = path.join(workDir, "palette.png");
    const gifGraph = `${gifTrimParts.join(";")};${trimLabels.join("")}concat=n=${trimLabels.length}:v=1:a=0,fps=${fps},scale=${width}:-1:flags=lanczos[gcat]`;
    runFfmpeg([
      "-y",
      "-i",
      opts.outMp4,
      "-filter_complex",
      `${gifGraph};[gcat]palettegen=max_colors=${maxColors}:stats_mode=diff[p]`,
      "-map",
      "[p]",
      palettePath,
    ], workDir);
    runFfmpeg([
      "-y",
      "-i",
      opts.outMp4,
      "-i",
      palettePath,
      "-filter_complex",
      `${gifGraph};[gcat][1:v]paletteuse=dither=bayer:bayer_scale=3`,
      opts.outGif,
    ], workDir);
  };

  encodeGif(960, 10, 128);
  let gifSize = fs.statSync(opts.outGif).size;
  if (gifSize > 4.6 * 1024 * 1024) {
    encodeGif(854, 8, 96);
    gifSize = fs.statSync(opts.outGif).size;
  }

  return { mp4Size, gifSize, totalSec };
}

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  await checkPrerequisites(opts);
  const uploadFiles = resolveUploadFiles();

  const api = new AdminApi(opts.api, opts.adminKey);
  await api.resetShowcaseState();

  const workDir = fs.mkdtempSync(path.join(os.tmpdir(), "docmind-showcase-"));
  const chromeProfile = path.join(workDir, "chrome-profile");
  fs.mkdirSync(chromeProfile, { recursive: true });

  const { server: diagramSrv, baseUrl: diagramBase } = await startDiagramServer();
  const cdpPort = await getFreePort();
  const { proc: chromeProc, pageTarget: diagramTarget } = await launchChrome(
    opts.chrome,
    chromeProfile,
    cdpPort,
  );

  const recorder = new TimelineRecorder(workDir);
  let diagramCdp;
  let appCdp;
  let rawPosterPath = null;

  try {
    diagramCdp = new CdpSession(diagramTarget.webSocketDebuggerUrl);
    await diagramCdp.connect();
    await configurePageTab(diagramCdp);
    recorder.attach(diagramCdp);

    const { targetId: appTargetId } = await diagramCdp.send("Target.createTarget", {
      url: "about:blank",
    });
    const list = await fetch(`http://127.0.0.1:${cdpPort}/json/list`).then((r) => r.json());
    const appTarget = list.find((t) => t.id === appTargetId);
    if (!appTarget) throw new Error("Failed to locate second CDP page target");

    appCdp = new CdpSession(appTarget.webSocketDebuggerUrl);
    await appCdp.connect();
    await configurePageTab(appCdp);
    recorder.attach(appCdp);

    // Pre-authenticate appTab and suppress auto-start onboarding tours before recording.
    await appCdp.send("Page.navigate", { url: `${opts.web}/login?tab=admin&next=/` });
    await appCdp.waitFor("document.querySelector('input[placeholder=\"Enter Admin Key\"]')");
    await appCdp.evalJs(`(() => {
      window.localStorage.setItem('docmind.tour.workspace.v1', 'seen');
      window.localStorage.setItem('docmind.tour.manage.v1', 'seen');
    })()`);
    await setReactInput(appCdp, 'input[placeholder="Enter Admin Key"]', opts.adminKey);
    await clickSelector(appCdp, 'button[type="submit"]');
    await appCdp.waitFor(
      `Array.from(document.querySelectorAll('select[aria-label="Current notebook"] option')).some((o) => o.textContent.includes('Demo Ready (Multi-Format RAG)'))`,
      20000,
    );
    await sleep(700);

    // Chapter 01 — 4-Layer Architecture Diagram
    await diagramCdp.send("Page.navigate", {
      url: `${diagramBase}/docmind-architecture.html`,
    });
    await diagramCdp.waitFor("document.querySelector('svg')");
    await sleep(500);
    await recorder.runSegment(
      diagramCdp,
      diagramTarget.id,
      "01",
      async () => {
        await sleep(1600);
        await clickSelector(diagramCdp, "#btn-present");
        await sleep(900);
      },
      { holdEndMs: 2200, gifSlice: true },
    );

    // Chapter 02 — Live Upload Queue & Background Header Badge
    await recorder.runSegment(
      appCdp,
      appTargetId,
      "02",
      async () => {
        await setSelectByText(appCdp, 'select[aria-label="Current notebook"]', "Live Upload Queue");
        await sleep(700);
        const { root } = await appCdp.send("DOM.getDocument");
        const { nodeId } = await appCdp.send("DOM.querySelector", {
          nodeId: root.nodeId,
          selector: 'input[aria-label="Upload sources"]',
        });
        await appCdp.send("DOM.setFileInputFiles", { nodeId, files: uploadFiles });
        await appCdp.waitFor(
          `document.body.innerText.includes('Upload Queue') || document.body.innerText.includes('Uploading')`,
          10000,
        );
        await sleep(800);
        await clickSelector(appCdp, 'a[href^="/manage"]');
        await appCdp.waitFor(`location.pathname === '/manage'`, 15000);
        await sleep(500);
        await clickByText(appCdp, 'nav[aria-label="Management sections"] button', "OCR Inspector");
        await appCdp.waitFor(`location.search.includes('tab=ocr')`, 10000);
        await sleep(600);
        const badgeVisible = await appCdp.evalJs(
          `Array.from(document.querySelectorAll('button')).some((b) => (b.textContent || '').includes('Uploading'))`,
        );
        if (badgeVisible) {
          await clickByText(appCdp, "button", "Uploading");
          await sleep(1800);
          await clickByText(appCdp, "button", "Uploading");
          await sleep(300);
        }
      },
      { holdEndMs: 1200, gifSlice: true },
    );

    // Chapter 03a — OCR Ingestion Diagram Glance
    await diagramCdp.send("Page.navigate", {
      url: `${diagramBase}/docmind-pdf-ingestion.html`,
    });
    await diagramCdp.waitFor("document.querySelector('svg')");
    await sleep(450);
    await recorder.runSegment(
      diagramCdp,
      diagramTarget.id,
      "03",
      async () => {
        await sleep(1300);
        await clickSelector(diagramCdp, "#btn-present");
        await sleep(700);
      },
      { holdEndMs: 1800, gifSlice: false },
    );

    // Chapter 03b — OCR Inspector (180° Recovery + Form 1040 XY-Cut)
    await recorder.runSegment(
      appCdp,
      appTargetId,
      "03",
      async () => {
        await setSelectByText(
          appCdp,
          'select[aria-label="Filter by notebook"]',
          "Demo Ready (Multi-Format RAG)",
        );
        await appCdp.waitFor(
          `Array.from(document.querySelectorAll('select[aria-label="Select document"] option')).some((o) => (o.textContent || '').includes('03_upside_down_180_compliance_scan.pdf'))`,
          15000,
        );
        await setSelectByText(
          appCdp,
          'select[aria-label="Select document"]',
          "03_upside_down_180_compliance_scan.pdf",
        );
        await appCdp.waitFor(
          `document.body.innerText.includes('6-Stage Pipeline Trace') && Array.from(document.querySelectorAll('canvas')).some((c) => c.width > 100)`,
          15000,
        );
        await sleep(1800);

        await setSelectByText(
          appCdp,
          'select[aria-label="Select document"]',
          "05_irs-form-1040-2026.pdf",
        );
        await appCdp.waitFor(
          `Boolean(document.querySelector('button[aria-label*="table"]')) && Array.from(document.querySelectorAll('canvas')).some((c) => c.width > 100)`,
          15000,
        );
        await sleep(900);
        await clickByText(appCdp, "label", "XyCut vs ONNX");
        await sleep(800);
        await clickByText(appCdp, "label", "XyCut vs ONNX");
        await sleep(600);
        await clickSelector(appCdp, 'button[aria-label*="table"]');
        await sleep(1200);
      },
      { holdEndMs: 1800, gifSlice: true },
    );

    // Chapter 04a — 3-Tier RAG Workflow Diagram Glance
    await diagramCdp.send("Page.navigate", {
      url: `${diagramBase}/docmind-rag-workflow.html`,
    });
    await diagramCdp.waitFor("document.querySelector('svg')");
    await sleep(450);
    await recorder.runSegment(
      diagramCdp,
      diagramTarget.id,
      "04",
      async () => {
        await sleep(1300);
        await clickSelector(diagramCdp, "#btn-present");
        await sleep(700);
      },
      { holdEndMs: 1800, gifSlice: false },
    );

    // Chapter 04b — Adaptive 3-Tier RAG Live Queries
    // Pre-navigate back to Chat and switch cleanly to Demo Ready before recording 04b.
    await appCdp.send("Target.activateTarget", { targetId: appTargetId }).catch(() => {});
    await clickByText(appCdp, "a", "Back to Chat");
    await appCdp.waitFor(
      `location.pathname === '/' && Array.from(document.querySelectorAll('select[aria-label="Current notebook"] option')).some((o) => o.textContent.includes('Demo Ready (Multi-Format RAG)')) && document.body.innerText.includes('Knowledge Tree ·')`,
      15000,
    );
    await sleep(500);
    await setSelectByText(
      appCdp,
      'select[aria-label="Current notebook"]',
      "Demo Ready (Multi-Format RAG)",
    );
    await appCdp.waitFor(
      `document.body.innerText.includes('Knowledge Tree · 6 sources') && document.querySelectorAll('aside[aria-label="Knowledge tree"] input[type="checkbox"][aria-label^="Select "]').length === 6`,
      15000,
    );
    await sleep(450);

    await recorder.runSegment(
      appCdp,
      appTargetId,
      "04",
      async () => {
        await sleep(500);

        // Q1: Form 1040 + citation bbox + All retrieved
        await sendChatQuery(appCdp, QUERIES.q1, 1);
        await clickByText(appCdp, "article.ws-card button", "[1]");
        await appCdp.waitFor(
          `document.body.innerText.includes('PDF View') && Array.from(document.querySelectorAll('canvas')).some((c) => c.width > 100)`,
          15000,
        );
        await sleep(1100);
        rawPosterPath = path.join(workDir, "poster_raw.png");
        await snapFrame(appCdp, rawPosterPath);

        const hasAllRetrieved = await appCdp.evalJs(
          `Array.from(document.querySelectorAll('article.ws-card button')).some((b) => (b.textContent || '').includes('All retrieved'))`,
        );
        if (hasAllRetrieved) {
          await clickByText(appCdp, "article.ws-card button", "All retrieved", { last: true });
          await sleep(1000);
        }

        // Q2: Natural-language Tier-1 SQL
        await sendChatQuery(appCdp, QUERIES.q2, 2);
        await sleep(1500);

        // Q3: Scoped to UBL XML (Tier-2 Full-Context fast path)
        const docCount = await appCdp.evalJs(
          `document.querySelectorAll('aside[aria-label="Knowledge tree"] input[type="checkbox"][aria-label^="Select "]').length`,
        );
        for (let i = 0; i < docCount; i++) {
          await appCdp.evalJs(`(() => {
            const cb = document.querySelectorAll('aside[aria-label="Knowledge tree"] input[type="checkbox"][aria-label^="Select "]')[${i}];
            if (!cb) return;
            const want = (cb.getAttribute('aria-label') || '').includes('10_ubl-invoice-2.1.xml');
            if (cb.checked !== want) cb.click();
          })()`);
          await sleep(80);
        }
        await sleep(350);
        await sendChatQuery(appCdp, QUERIES.q3, 3);
        await sleep(1200);

        // Re-select all 6 sources
        for (let i = 0; i < docCount; i++) {
          await appCdp.evalJs(`(() => {
            const cb = document.querySelectorAll('aside[aria-label="Knowledge tree"] input[type="checkbox"][aria-label^="Select "]')[${i}];
            if (cb && !cb.checked) cb.click();
          })()`);
          await sleep(80);
        }
        await sleep(350);

        // Q4: Hard Abstention Trap
        await sendChatQuery(appCdp, QUERIES.q4, 4);
        await sleep(1200);
      },
      { maxWaitGapMs: 550, holdEndMs: 1800, gifSlice: true },
    );

    // Chapter 05 — Studio Mindmap, Audio Overview & Pin to Note
    await recorder.runSegment(
      appCdp,
      appTargetId,
      "05",
      async () => {
        await clickByText(appCdp, "article.ws-card button", "Pin to Note");
        await appCdp.waitFor(`document.body.innerText.includes('Saved Notes (1)')`, 10000);
        await sleep(1200);
        await clickByText(appCdp, 'nav[aria-label="Chat and Studio"] button', "Mindmap");
        await appCdp.waitFor(`Boolean(document.querySelector('img[alt*="Mindmap"]'))`, 10000);
        await sleep(1800);
        await clickByText(appCdp, 'nav[aria-label="Chat and Studio"] button', "Audio Overview");
        await appCdp.waitFor(
          `Boolean(document.querySelector('section[aria-label="Audio overview"]'))`,
          30000,
        );
        await sleep(1500);
      },
      { maxWaitGapMs: 650, holdEndMs: 1900, gifSlice: true },
    );

    // Chapter 06 — Calibrated Eval, Settings & Quotas
    await recorder.runSegment(
      appCdp,
      appTargetId,
      "06",
      async () => {
        await clickByText(appCdp, "a", "Eval");
        await appCdp.waitFor(
          `location.search.includes('tab=eval') && document.body.innerText.includes('76.0%')`,
          15000,
        );
        await sleep(2200);
        await clickByText(appCdp, 'nav[aria-label="Management sections"] button', "Settings");
        await appCdp.waitFor(
          `location.search.includes('tab=settings') && Array.from(document.querySelectorAll('input, select')).some((el) => String(el.value || '').includes('gpt-4.1-mini'))`,
          10000,
        );
        await sleep(1700);
        await clickByText(
          appCdp,
          'nav[aria-label="Management sections"] button',
          "Recruiter Accounts",
        );
        await appCdp.waitFor(
          `location.search.includes('tab=accounts') && document.body.innerText.includes('demo.showcase@docmind.local')`,
          15000,
        );
      },
      { holdEndMs: 2200, gifSlice: true },
    );

    const { timeline, totalSec } = recorder.buildConcatTimeline();
    const pills = generateChapterPills(workDir);
    const { mp4Size, gifSize } = encodeShowcaseOutputs({
      workDir,
      timeline,
      totalSec,
      chapterRanges: recorder.chapterRanges,
      highlights: recorder.highlights,
      pills,
      opts,
      rawPosterPath,
    });

    console.log(
      `RECORDED SHOWCASE -> duration=${totalSec.toFixed(1)}s mp4=${(mp4Size / 1048576).toFixed(2)}MB (${opts.outMp4}) gif=${(gifSize / 1048576).toFixed(2)}MB (${opts.outGif})`,
    );
  } finally {
    await diagramCdp?.close().catch(() => {});
    await appCdp?.close().catch(() => {});
    chromeProc.kill("SIGTERM");
    diagramSrv.close();
    await api.resetShowcaseState({ waitForProcessing: true }).catch((e) => {
      console.warn("WARN during post-record cleanup:", e.message);
    });
    if (!opts.keepArtifacts) {
      fs.rmSync(workDir, { recursive: true, force: true });
    } else {
      console.log(`Kept temp artifacts in ${workDir}`);
    }
  }
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
