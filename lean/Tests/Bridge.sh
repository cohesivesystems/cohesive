#!/usr/bin/env bash
# Run from any directory after lake build and dotnet build Bridge.
set -euo pipefail
bridge="$(cd "$(dirname "$0")/.." && pwd)/Bridge/bin/Debug/net10.0/Bridge.dll"
dotnet="$(command -v dotnet)"
export REAL_Z3="$(command -v z3)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
cd "$scratch"

# Deliberately run outside the repository, without any solver on PATH.
PATH="$scratch" "$dotnet" "$bridge"
expect_failure() {
    if PATH="$scratch" "$dotnet" "$bridge" --smt >log 2>&1; then
        echo "Unexpected solver success" >&2
        exit 1
    fi
    grep -F "$1" log || { cat log >&2; exit 1; }
}
expect_failure 'activation/v1: SMT check failed'

cat >z3 <<'STUB'
#!/bin/sh
echo launch >> launches
if [ "$MODE" = real ]; then exec "$REAL_Z3" "$@"; fi
while IFS= read -r line; do
    [ "$line" = '(check-sat)' ] && break
done
case "$MODE" in
    fail) echo 'solver unavailable' >&2; exit 7 ;;
    unknown) echo unknown ;;
    malformed)
        echo sat
        IFS= read -r query
        case "$query" in
            "(get-value "*) echo '((bad model))' ;;
            *) exit 8 ;;
        esac ;;
esac
STUB
chmod +x z3
MODE=fail expect_failure 'activation/v1: SMT check failed: Z3 failed (7)'
MODE=unknown expect_failure '"status":"unknown"'
MODE=malformed expect_failure 'activation/v1: SMT check failed: expected v0, got bad'
: > launches
MODE=real PATH="$scratch" "$dotnet" "$bridge" --smt
test "$(wc -l < launches)" -eq 3
