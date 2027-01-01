#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
work="$(mktemp -d)"
trap 'rm -f "$work/VarAlias" "$work/CloudKitV2ManifestTests"; rmdir "$work"' EXIT
xcrun --sdk macosx clang -fobjc-arc -fblocks -O2 -Wall -Werror -framework Foundation VarAlias.m -o "$work/VarAlias"
"$work/VarAlias"
xcrun --sdk macosx clang -fobjc-arc -fblocks -O2 -Wall -Werror -framework Foundation CloudKitV2ManifestTests.m -o "$work/CloudKitV2ManifestTests"
"$work/CloudKitV2ManifestTests"
