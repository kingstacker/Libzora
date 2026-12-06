#!/usr/bin/env bash
# Opt-in: connect/unlock exactly one Kindle and close other MTP apps first.
# Usage: run-tests.sh <macos-mtp-deps/architecture/prefix>
set -euo pipefail
if [[ "$(uname -s)" != Darwin || $# != 1 ]]; then
  printf '%s\n' 'Usage on macOS: run-tests.sh <MTP dependency prefix>' >&2
  exit 2
fi
prefix="$(cd "$1" && pwd)"
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cp "$prefix/lib/libmtp.9.dylib" "$prefix/lib/libusb-1.0.0.dylib" "$work/"
for library in libmtp.9.dylib libusb-1.0.0.dylib; do
  codesign --force --sign - "$work/$library"
done
clang -dynamiclib -I"$prefix/include/libusb-1.0" "$script_dir/FaultOnce.c" \
  "$work/libusb-1.0.0.dylib" -o "$work/FaultOnce.dylib"
clang -I"$prefix/include" "$script_dir/Recovery.c" \
  "$work/libmtp.9.dylib" -o "$work/Recovery"
codesign --force --sign - "$work/FaultOnce.dylib"
DYLD_INSERT_LIBRARIES="$work/FaultOnce.dylib" "$work/Recovery"
printf '%s\n' 'PASS: first open failed, then two opens and storage reads recovered without unplug or process restart.'
