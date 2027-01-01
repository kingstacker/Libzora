#!/bin/zsh
set -euo pipefail
native_rid="$1"
native_output="$2"
native_configuration="$3"
native_source_dir="${0:A:h}"
case "$native_rid" in
  osx-arm64) native_target=arm64-apple-macos12.0 ;;
  osx-x64) native_target=x86_64-apple-macos12.0 ;;
  *) print -u2 "Unsupported Apple sign-in runtime: $native_rid"; exit 1 ;;
esac
mkdir -p "$native_output"
native_flags=(-O2)
if [[ "$native_configuration" == Debug ]]; then native_flags=(-O0 -g); fi
xcrun --sdk macosx clang -isysroot "$(xcrun --sdk macosx --show-sdk-path)" \
  -target "$native_target" -fobjc-arc -fblocks -fvisibility=hidden -Wall -Wextra -Werror \
  "${native_flags[@]}" -dynamiclib -framework AppKit -framework AuthenticationServices -framework Security \
  -Wl,-install_name,@rpath/libLibzoraAppleSignIn.dylib \
  "$native_source_dir/LibzoraAppleSignIn.m" -o "$native_output/libLibzoraAppleSignIn.dylib"
