#!/usr/bin/env bash
# Check both the real libraries and a fixture with a build-machine dependency.
# Usage: test-portable-dependencies.sh <macos-mtp-deps/architecture/prefix>
set -euo pipefail
if [[ "$(uname -s)" != Darwin || $# != 1 ]]; then
  printf '%s\n' 'Usage on macOS: test-portable-dependencies.sh <MTP dependency prefix>' >&2
  exit 2
fi
prefix="$(cd "$1" && pwd)"
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
builder="$repo_root/scripts/build-macos-mtp-deps.sh"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

bash "$builder" --verify-dependencies "$prefix/lib/libmtp.9.dylib" "$prefix/lib/libusb-1.0.0.dylib"
cp "$prefix/lib/libmtp.9.dylib" "$work/libmtp.9.dylib"
install_name_tool -change '@loader_path/libusb-1.0.0.dylib' \
  '/usr/local/opt/libgcrypt/lib/libgcrypt.20.dylib' "$work/libmtp.9.dylib"
if bash "$builder" --verify-dependencies "$work/libmtp.9.dylib" 2>"$work/error"; then
  printf '%s\n' 'FAIL: a Homebrew dependency was accepted.' >&2
  exit 1
fi
if ! grep -Fq '/usr/local/opt/libgcrypt/lib/libgcrypt.20.dylib' "$work/error"; then
  printf '%s\n' 'FAIL: dependency rejection did not identify the unexpected library.' >&2
  exit 1
fi
printf '%s\n' 'PASS: portable MTP dependencies accepted; build-machine dependency rejected.'
