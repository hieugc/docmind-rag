import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

if (process.argv[2] !== "--remote") throw Error("Specify --remote to index the reviewed D1 library");

function wrangler(...args) {
  return execFileSync("pnpm", ["exec", "wrangler", ...args], {
    cwd: fileURLToPath(new URL("../", import.meta.url)),
    encoding: "utf8", maxBuffer: 2_000_000,
    env: { ...process.env, WRANGLER_HIDE_BANNER: "true" },
    stdio: ["ignore", "pipe", "inherit"],
  }).trim();
}

const account = process.env.CLOUDFLARE_ACCOUNT_ID ?? (() => {
  const { accounts } = JSON.parse(wrangler("whoami", "--json"));
  if (accounts.length !== 1) throw Error("Select a single CLOUDFLARE_ACCOUNT_ID");
  return accounts[0].id;
})();
const token = process.env.CLOUDFLARE_API_TOKEN || wrangler("auth", "token");
const endpoint = "https://api.cloudflare.com/client/v4/accounts/" + account + "/ai/run/@cf/baai/bge-m3";
const [snapshot] = JSON.parse(wrangler("d1", "execute", "docmind-demo-library", "--remote", "--json",
  "--command", "SELECT rowid AS id,document,location,content FROM passages ORDER BY rowid LIMIT 2001"));
const rows = snapshot.results;
if (!rows?.length || rows.length > 2000) throw Error("Review the snapshot size before indexing");
const dir = mkdtempSync(join(tmpdir(), "docmind-vectors-"));
const file = join(dir, "library.ndjson");
try {
  for (let start = 0; start < rows.length; start += 32) {
    const batch = rows.slice(start, start + 32);
    const response = await fetch(endpoint, {
      method: "POST", redirect: "error", signal: AbortSignal.timeout(60000),
      headers: { Authorization: "Bearer " + token, "Content-Type": "application/json" },
      body: JSON.stringify({ text: batch.map(row => row.content) }),
    });
    if (!response.ok) throw Error("Embedding failed with HTTP " + response.status);
    const vectors = (await response.json()).result?.data;
    if (vectors?.length !== batch.length) throw Error("Incomplete embedding batch");
    batch.forEach(({id, document, location, content}, i) => {
      const values = vectors[i];
      if (values.length !== 1024 || !values.every(Number.isFinite)) throw Error("Invalid BGE-M3 vector");
      const signature = createHash("sha256").update(JSON.stringify([document, location, content])).digest("hex").slice(0,24);
      const vector = { id: id + ":" + signature, values, metadata: { document } };
      writeFileSync(file, JSON.stringify(vector) + "\n", { flag: "a", mode: 0o600 });
    });
    console.log("Embedded", start + batch.length, "/", rows.length);
  }
  console.log(wrangler("vectorize", "upsert", "docmind-library-v1", "--file", file, "--batch-size", "150"));
} finally {
  rmSync(dir, { recursive: true, force: true });
}
