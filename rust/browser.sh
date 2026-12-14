#!/usr/bin/env bash
# Create a static ESM bundle from a verified artifact. Never re-encode the IR in JS.
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
artifact="${1:-$root/target/fleet.cohesive}"
out="$root/target/browser"
mkdir -p "$out"
cargo build --manifest-path "$root/Cargo.toml" --release --locked --bin cohesive
cargo rustc --manifest-path "$root/Cargo.toml" --release --locked --lib --no-default-features --crate-type cdylib --target wasm32-unknown-unknown
"$root/target/release/cohesive" types "$artifact" > "$out/application.ts"
cp "$artifact" "$out/application.cohesive"
cp "$root/target/wasm32-unknown-unknown/release/cohesive_host.wasm" "$out/cohesive.wasm"
cp "$root/browser/runtime.ts" "$root/browser/index.html" "$out/"
printf '{"type":"module"}\n' > "$out/package.json"
"${TSC:-$root/../node_modules/.bin/tsc}" --strict --declaration --target ES2022 --module ESNext \
  --moduleResolution bundler --lib ES2022,DOM --skipLibCheck "$out/application.ts"
tar -czf "$root/target/cohesive-browser.tar.gz" -C "$out" \
  index.html application.cohesive cohesive.wasm application.{js,ts,d.ts} runtime.{js,ts,d.ts} package.json
echo "Static browser files in $out"
