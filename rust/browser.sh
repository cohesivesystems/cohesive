#!/usr/bin/env bash
# Create a static ESM bundle from a verified artifact. Never re-encode the IR in JS.
set -euo pipefail
root="$(cd "$(dirname "$0")" && pwd)"
artifact="${1:-$root/target/fleet.cohesive}"
out="$root/target/browser"
# Only explicit decision endpoints opt in to shipping the model. The Rust
# generator below rejects mixed/private catalogs before we copy any artifact.
preview=()
cargo build --manifest-path "$root/Cargo.toml" --release --locked --bin cohesive
profile=$("$root/target/release/cohesive" inspect "$artifact" | node -e 'console.log(JSON.parse(require("fs").readFileSync(0, "utf8")).decisionEndpoints ? "preview" : "http")')
if [[ "$profile" == "http" ]]; then
  out="$root/target/browser-http"
else
  preview=(index.html preview.json application.cohesive cohesive.wasm)
fi
mkdir -p "$out"
"$root/target/release/cohesive" types "$artifact" > "$out/application.ts"
cp "$root/browser/runtime.ts" "$out/"
if [[ "$profile" == "preview" ]]; then
  "$root/target/release/cohesive" preview-data "$artifact" > "$out/preview.json"
  cargo rustc --manifest-path "$root/Cargo.toml" --release --locked --lib --no-default-features --crate-type cdylib --target wasm32-unknown-unknown
  cp "$artifact" "$out/application.cohesive"
  cp "$root/target/wasm32-unknown-unknown/release/cohesive_host.wasm" "$out/cohesive.wasm"
  cp "$root/browser/index.html" "$out/"
fi
printf '{"type":"module"}\n' > "$out/package.json"
"${TSC:-$root/../node_modules/.bin/tsc}" --strict --declaration --target ES2022 --module ESNext \
  --moduleResolution bundler --lib ES2022,DOM --skipLibCheck "$out/application.ts"
tar -czf "$root/target/cohesive-browser.tar.gz" -C "$out" \
  ${preview[@]+"${preview[@]}"} application.{js,ts,d.ts} runtime.{js,ts,d.ts} package.json
echo "Static browser files in $out"
