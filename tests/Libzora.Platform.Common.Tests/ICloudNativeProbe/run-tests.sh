#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
work="$(mktemp -d)"
trap 'rm -f "$work/VarAlias"; rmdir "$work"' EXIT
xcrun --sdk macosx clang -fobjc-arc -fblocks -O2 -Wall -Werror -framework Foundation VarAlias.m -o "$work/VarAlias"
"$work/VarAlias"
