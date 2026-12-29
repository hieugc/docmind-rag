import { execFileSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { fileURLToPath } from "node:url";

const [action, value, target] = process.argv.slice(2);
if (target !== "--remote" && target !== "--local") throw Error("Choose --local or --remote");
function run(sql) {
  const output = execFileSync("pnpm", [
    "exec", "wrangler", "d1", "execute", "docmind-demo-library", target, "--json", "--command", sql,
  ], {
    cwd: fileURLToPath(new URL("../", import.meta.url)),
    encoding: "utf8",
    env: { ...process.env, WRANGLER_HIDE_BANNER: "true" },
  });
  const results = JSON.parse(output);
  if (!results.length || results.some(result => !result.success)) throw Error("D1 command failed");
  return results.at(-1).results;
}

if (action === "issue" && /^([1-9]|[12]\d|30)$/.test(value)) {
  const id = randomBytes(10).toString("hex");
  const code = "dl_" + randomBytes(32).toString("hex");
  const hash = createHash("sha256").update(code).digest("hex");
  const [entry] = run(`DELETE FROM sessions WHERE expires<=unixepoch();
    DELETE FROM questions WHERE day<date('now');
    INSERT INTO invites(id,hash,expires) VALUES('${id}','${hash}',unixepoch()+${Number(value)*86400})
    RETURNING id,datetime(expires,'unixepoch') AS expiresUtc`);
  console.log(JSON.stringify({ ...entry, code }));
} else if (action === "revoke" && /^[0-9a-f]{20}$/.test(value)) {
  const [entry] = run(`DELETE FROM invites WHERE id='${value}' RETURNING id`);
  if (!entry) throw Error("Unknown invite ID");
  console.log("Revoked", entry.id);
} else {
  throw Error("Usage: node cloudflare/scripts/library-invite.mjs issue <days 1-30> | revoke <id> --local|--remote");
}
