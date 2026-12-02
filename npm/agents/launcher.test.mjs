import { test } from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, mkdirSync, writeFileSync, chmodSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";

const launcher = join(dirname(fileURLToPath(import.meta.url)), "bin", "dwa.js");
const plat = `${process.platform}-${process.arch}`;
const exe = process.platform === "win32" ? "dwa.exe" : "dwa";

function run(nodePath, ...args) {
  return spawnSync(process.execPath, [launcher, ...args], {
    encoding: "utf8",
    env: { ...process.env, NODE_PATH: nodePath },
  });
}

test("forwards args to the platform binary and exits with its code", { skip: process.platform === "win32" }, () => {
  const root = mkdtempSync(join(tmpdir(), "dwa-launcher-"));
  const pkg = join(root, "@dotwire", `agents-${plat}`);
  mkdirSync(join(pkg, "bin"), { recursive: true });
  writeFileSync(join(pkg, "package.json"), JSON.stringify({ name: `@dotwire/agents-${plat}`, version: "0.0.0" }));
  const bin = join(pkg, "bin", exe);
  writeFileSync(bin, '#!/bin/sh\necho "args: $*"\nexit 3\n');
  chmodSync(bin, 0o755);
  const r = run(root, "--version");
  assert.equal(r.stdout.trim(), "args: --version");
  assert.equal(r.status, 3);
});

test("exits 1 with a clear message when no platform package is installed", () => {
  const empty = mkdtempSync(join(tmpdir(), "dwa-launcher-empty-"));
  const r = run(empty, "--version");
  assert.equal(r.status, 1);
  assert.match(r.stderr, /no prebuilt binary/);
});
