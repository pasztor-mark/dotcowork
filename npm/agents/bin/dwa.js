#!/usr/bin/env node
const { spawnSync } = require("node:child_process");

const plat = `${process.platform}-${process.arch}`;
const exe = process.platform === "win32" ? "dwa.exe" : "dwa";
const pkg = `@dotwire/agents-${plat}`;

let bin;
try {
  bin = require.resolve(`${pkg}/bin/${exe}`);
} catch {
  console.error(
    `dw-agents: no prebuilt binary for ${plat} (${pkg} is not installed).\n` +
      "Reinstall without --no-optional / --omit=optional, or use a supported platform: " +
      "darwin-arm64, darwin-x64, linux-x64, linux-arm64, win32-x64."
  );
  process.exit(1);
}

const r = spawnSync(bin, process.argv.slice(2), { stdio: "inherit" });
if (r.error) {
  console.error(`dw-agents: failed to run ${bin}: ${r.error.message}`);
  process.exit(1);
}
process.exit(r.status ?? (r.signal ? 1 : 0));
