#!/usr/bin/env bash
# Prepare replaceable, architecture-matched MTP libraries for a local Debug build.
# Usage: prepare-macos-mtp-debug.sh OUTPUT_DIR [osx-x64|osx-arm64] [SOURCE_DIR]
set -euo pipefail

if [[ "$(uname -s)" != Darwin || $# -lt 1 ]]; then
  printf '%s\n' 'Usage on macOS: prepare-macos-mtp-debug.sh OUTPUT_DIR [osx-x64|osx-arm64] [SOURCE_DIR]' >&2
  exit 2
fi
case "${2:-$(uname -m)}" in
  osx-x64|x86_64) arch=x86_64 ;;
  osx-arm64|arm64) arch=arm64 ;;
  *) printf 'Unsupported macOS MTP architecture: %s\n' "$2" >&2; exit 2 ;;
esac
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$script_dir/.." && pwd)"
deps_root="$repo_root/artifacts/macos-deps/$arch"
source_dir="${3:-${LIBZORA_MTP_SOURCE_DIR:-}}"
bash "$script_dir/build-macos-mtp-deps.sh" "$deps_root" "$arch" "$source_dir"

mkdir -p "$1"
output_dir="$(cd "$1" && pwd)"
# Replace atomically: a running Debug app may still map the previous dylibs.
# Never modify/sign the unsigned source-cache files (their hashes are recorded).
for library in libusb-1.0.0.dylib libmtp.9.dylib; do
  source="$deps_root/prefix/lib/$library"
  lipo "$source" -verify_arch "$arch"
  temporary="$output_dir/.$library.$$"
  cp "$source" "$temporary"
  codesign --force --sign - "$temporary"
  mv -f "$temporary" "$output_dir/$library"
  codesign --verify --strict "$output_dir/$library"
done
printf 'Prepared macOS MTP libraries (%s) in %s\n' "$arch" "$output_dir"
