import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { test } from "node:test";
import { promisify } from "node:util";

const run = promisify(execFile);

test("launcher checks local readiness, publishes only a ready tunnel and stops only its child", async (t) => {
  const dir = await mkdtemp(join(tmpdir(), "docmind-launcher-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await mkdir(join(dir, "scripts"));
  await mkdir(join(dir, "cloudflare/node_modules/.bin"), { recursive: true });
  for (const action of ["start", "stop"]) {
    const name = action + "_public_demo.sh";
    await copyFile(new URL("../../scripts/" + name, import.meta.url), join(dir, "scripts", name));
  }
  async function fake(name, command) {
    await writeFile(join(dir, name), "#!/bin/bash\n" + command + "\n", { mode: 0o700 });
  }
  await fake("cloudflare/node_modules/.bin/wrangler", "exit 1");
  await fake("pnpm", `[[ "$*" == "--dir cloudflare exec wrangler secret put TUNNEL_ORIGIN_URL" ]] || exit 1
    cat >>updates
    echo >>updates`);
  await fake("docker", "exit 0");
  await fake("curl", `case "$*" in
    */api/health) echo '{"authMode":"Enforced","publicDemoReady":true}' ;;
    */api/auth/me) echo 401 ;;
    */health/ready) echo "$READY" ;;
    *) exit 1 ;;
  esac`);
  await fake("cloudflared", `trap 'touch stopped; exit 0' TERM
    echo https://local-test.trycloudflare.com
    for ((i=0;i<40;i++)); do sleep 0.5; done`);
  const env = { PATH: dir + ":" + process.env.PATH, CLOUDFLARED_BIN: join(dir, "cloudflared"), READY: "503" };
  const start = (...args) => run("bash", ["scripts/start_public_demo.sh", ...args], { cwd: dir, env });
  await assert.rejects(start("--check"), /Require a ready Production API/);
  env.READY = "200";
  await start("--check");
  await assert.rejects(readFile(join(dir, "updates")), { code: "ENOENT" });
  env.DOCMIND_PUBLIC_TUNNEL_URL = "https://named.example.invalid";
  await start();
  const updates = () => readFile(join(dir, "updates"), "utf8");
  assert.equal(await updates(), env.DOCMIND_PUBLIC_TUNNEL_URL + "\n");
  delete env.DOCMIND_PUBLIC_TUNNEL_URL;
  const quick = start();
  for (let i = 0; i < 50 && !(await updates()).includes("trycloudflare"); i++) await delay(100);
  await run("bash", ["scripts/stop_public_demo.sh"], { cwd: dir, env });
  await quick;
  assert.equal(await updates(), "https://named.example.invalid\nhttps://local-test.trycloudflare.com\noffline\n");
  await readFile(join(dir, "stopped"));
});
