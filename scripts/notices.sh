#!/bin/sh
# Stops when a NuGet package loom ships has no row in THIRD-PARTY-NOTICES.md: gate.sh runs it on what it built, package.sh
# on what it publishes.
#
#   sh scripts/notices.sh <project's deps.json>...
set -eu

NOTICES=$(dirname "$0")/../THIRD-PARTY-NOTICES.md
missing=0
for deps in "$@"; do
    [ -f "$deps" ] || { echo "notices.sh: no file $deps" >&2; exit 1; }
    for name in $(grep -B1 '"type": "package"' "$deps" | sed -nE 's|.*"([^"/]+)/[^"]+".*|\1|p'); do
        if ! grep -qF "| $name |" "$NOTICES"; then
            echo "notices.sh: $name is shipped but has no row in THIRD-PARTY-NOTICES.md" >&2
            missing=1
        fi
    done
done
exit "$missing"
