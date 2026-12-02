#!/usr/bin/env bash
set -euo pipefail

version="${1:?usage: stage.sh <version> <dist dir>}"
dist="${2:?usage: stage.sh <version> <dist dir>}"
dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="$dir/out"

rm -rf "$out"
mkdir -p "$out"

for plat in darwin-arm64 darwin-x64 linux-x64 linux-arm64 win32-x64; do
  os="${plat%-*}"
  cpu="${plat#*-}"
  ext=""
  [ "$os" = win32 ] && ext=".exe"
  src="$dist/dwa-$plat$ext"
  [ -f "$src" ] || { echo "missing binary: $src" >&2; exit 1; }
  mkdir -p "$out/agents-$plat/bin"
  cp "$src" "$out/agents-$plat/bin/dwa$ext"
  chmod 755 "$out/agents-$plat/bin/dwa$ext"
  sed -e "s/__PLATFORM__/$plat/g" -e "s/__VERSION__/$version/g" -e "s/__OS__/$os/g" -e "s/__CPU__/$cpu/g" \
    "$dir/platform/package.template.json" > "$out/agents-$plat/package.json"
done

mkdir -p "$out/agents/bin"
cp "$dir/agents/bin/dwa.js" "$out/agents/bin/dwa.js"
chmod 755 "$out/agents/bin/dwa.js"
node -e '
const fs = require("fs");
const [src, dst, v] = process.argv.slice(1);
const p = JSON.parse(fs.readFileSync(src, "utf8"));
p.version = v;
for (const k of Object.keys(p.optionalDependencies)) p.optionalDependencies[k] = v;
fs.writeFileSync(dst, JSON.stringify(p, null, 2) + "\n");
' "$dir/agents/package.json" "$out/agents/package.json" "$version"

echo "staged $version into $out"
