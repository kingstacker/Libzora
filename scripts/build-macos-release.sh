#!/usr/bin/env bash
set -euo pipefail

version="${1:?usage: build-macos-release.sh VERSION [OUTPUT_DIR] [RID]}"
output_root="${2:-artifacts/macos}"
rid="${3:-osx-arm64}"

case "$rid" in
  osx-x64|osx-arm64|osx-universal) ;;
  *) echo "Unsupported macOS RID: $rid" >&2; exit 2 ;;
esac

# A self-contained .NET publish embeds architecture-specific native code and
# ReadyToRun framework assemblies, so the two RIDs cannot be lipo-merged into
# one set of files. osx-universal therefore keeps both complete payloads in
# the bundle behind a universal launcher that execs the matching one.
if [[ "$rid" == "osx-universal" ]]; then
  payload_rids=(osx-x64 osx-arm64)
  universal=1
else
  payload_rids=("$rid")
  universal=0
fi

payload_arch() {
  if [[ "$1" == "osx-x64" ]]; then echo x86_64; else echo arm64; fi
}

# libmtp is built from source per target architecture. An Intel host can
# cross-compile the arm64 libraries (and vice versa), so the package never
# depends on the build host matching the target.

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$repo_root/scripts/dotnet-sdk.sh"
require_repo_dotnet_sdk "$repo_root"
output_root="$(mkdir -p "$output_root" && cd "$output_root" && pwd)"
work_root="$(mktemp -d)"
trap 'rm -rf "$work_root"' EXIT
app_root="$work_root/Libzora.app"

# Keep prerelease suffixes in the archive name, but use Apple-compatible
# numeric values inside Info.plist.
short_version="${version%%-*}"
build_version="$short_version"
if [[ ! "$short_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Version must contain three numeric components: $version" >&2
  exit 2
fi

cd "$repo_root"
app_macos="$app_root/Contents/MacOS"
mtp_source_bundle="$app_root/Contents/Resources/CorrespondingSource/MTP"
mkdir -p "$app_macos" "$app_root/Contents/Resources" "$mtp_source_bundle"

# WidgetKit extensions are architecture-independent here: the same universal
# .appex serves both payloads. The bridge dylib is copied next to each payload
# executable so the managed app can request an immediate timeline reload.
widget_build="$work_root/widgets"
zsh "$repo_root/src/Libzora.Widgets/build-macos-widgets.sh" "x86_64 arm64" \
  "$widget_build" "$short_version" "$build_version"
mkdir -p "$app_root/Contents/PlugIns"
cp -a "$widget_build/LibzoraWidgets.appex" "$app_root/Contents/PlugIns/"

for payload_rid in "${payload_rids[@]}"; do
  arch="$(payload_arch "$payload_rid")"
  if (( universal )); then
    payload_dir="$app_macos/$arch"
  else
    payload_dir="$app_macos"
  fi
  mkdir -p "$payload_dir"

  publish_root="$work_root/publish/$payload_rid"
  dotnet publish "src/Libzora.Desktop.MacOS/Libzora.Desktop.MacOS.csproj" \
    -c Release -r "$payload_rid" --self-contained true \
    -p:Version="$version" -p:PublishSingleFile=false \
    -o "$publish_root"
  cp -a "$publish_root/." "$payload_dir/"
  cp "$widget_build/libLibzoraWidgetBridge.dylib" "$payload_dir/"

  # The MCP server is a separate executable. Ship a self-contained build in
  # the payload's mcp directory, the location Settings > MCP probes.
  mcp_publish_root="$work_root/mcp-publish/$payload_rid"
  dotnet publish "src/Libzora.McpServer/Libzora.McpServer.csproj" \
    -c Release -f net10.0 -r "$payload_rid" --self-contained true \
    -p:Version="$version" -p:PublishSingleFile=false \
    -o "$mcp_publish_root"
  mkdir -p "$payload_dir/mcp"
  cp -a "$mcp_publish_root/." "$payload_dir/mcp/"
  if [[ ! -f "$payload_dir/mcp/Libzora.McpServer" ]]; then
    echo "Published output does not contain the MCP server executable." >&2
    exit 2
  fi
  chmod 0755 "$payload_dir/mcp/Libzora.McpServer"
  chmod 0755 "$payload_dir/Libzora"

  # Newer Kindles only speak MTP, which macOS cannot mount. Bundle libmtp
  # (the same stack calibre uses on macOS) next to the payload executable so
  # the managed resolver finds it with @loader_path.
  mtp_deps="$repo_root/artifacts/macos-deps/$arch"
  bash "$repo_root/scripts/build-macos-mtp-deps.sh" "$mtp_deps" "$arch"
  cp "$mtp_deps/prefix/lib/libmtp.9.dylib" "$mtp_deps/prefix/lib/libusb-1.0.0.dylib" \
    "$payload_dir/"
  mtp_source="$mtp_deps/prefix/share/libzora/corresponding-source/MTP"
  dotnet run --file "$repo_root/scripts/verify-third-party.cs" -- \
    --mtp-source "$mtp_source" --mtp-architecture "$arch" --mtp-binaries "$payload_dir"
  # Universal payloads share exact source archives and script, but each keeps
  # its own build metadata. Reject a mismatched common source before merging.
  for material in "$mtp_source"/*; do
    name="$(basename "$material")"
    [[ "$name" == SHA256SUMS.txt ]] && continue
    if [[ -f "$mtp_source_bundle/$name" ]] && ! cmp -s "$material" "$mtp_source_bundle/$name"; then
      echo "Mismatched MTP corresponding-source material: $name" >&2
      exit 2
    fi
    cp "$material" "$mtp_source_bundle/$name"
  done
done

(
  cd "$mtp_source_bundle"
  shasum -a 256 libusb-*.tar.bz2 libmtp-*.tar.gz libusb-COPYING libmtp-COPYING \
    build-macos-mtp-deps.sh README.md libmtp-session-cleanup.patch BUILD-METADATA-*.txt > SHA256SUMS.txt
)
dotnet run --file "$repo_root/scripts/verify-third-party.cs" -- --mtp-source "$mtp_source_bundle"

if (( universal )); then
  # One fat executable picks the payload matching the architecture it was
  # started as. exec keeps the bundle identity, so the nested app still
  # resolves Contents/... paths and the update helper can replace Libzora.app.
  launcher_source="$work_root/launcher.c"
  cat > "$launcher_source" <<'LAUNCHER'
#include <limits.h>
#include <mach-o/dyld.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

int main(int argc, char **argv)
{
    char executable[PATH_MAX];
    uint32_t size = sizeof(executable);
    if (_NSGetExecutablePath(executable, &size) != 0) return 127;

    char resolved[PATH_MAX];
    if (realpath(executable, resolved) == NULL) return 127;
    char *slash = strrchr(resolved, '/');
    if (slash == NULL) return 127;
    *slash = '\0';

#if defined(__arm64__) || defined(__aarch64__)
    const char *arch = "arm64";
#else
    const char *arch = "x86_64";
#endif
    char target[PATH_MAX];
    int written = snprintf(target, sizeof(target), "%s/%s/Libzora", resolved, arch);
    if (written < 0 || (size_t)written >= sizeof(target)) return 127;

    execv(target, argv);
    perror("Libzora launcher");
    return 127;
}
LAUNCHER
  for arch in x86_64 arm64; do
    clang -arch "$arch" -mmacosx-version-min=12.0 -O2 \
      -o "$work_root/launcher-$arch" "$launcher_source"
  done
  lipo -create -output "$app_macos/Libzora" \
    "$work_root/launcher-x86_64" "$work_root/launcher-arm64"
  chmod 0755 "$app_macos/Libzora"
fi

cp "$repo_root/LICENSE" "$app_root/Contents/Resources/LICENSE"
cp "$repo_root/THIRD-PARTY-NOTICES.md" "$app_root/Contents/Resources/THIRD-PARTY-NOTICES.md"
# Keep the notice index's relative links readable from Resources. A per-payload
# copy would also work at runtime, but `codesign --deep` treats everything under
# Contents/MacOS as nested code and mistakes dotted package folders such as
# `packages/Microsoft.Extensions.DependencyInjection.Abstractions` for bundles.
# Ship one pristine copy in Resources and remove the payload duplicates before
# signing.
notice_payload="$app_macos"
if (( universal )); then
  notice_payload="$app_macos/$(payload_arch "${payload_rids[0]}")"
fi
mkdir -p "$app_root/Contents/Resources/ThirdParty" \
  "$app_root/Contents/Resources/Assets/Fonts" "$app_root/Contents/Resources/Assets/Icons"
cp -a "$notice_payload/ThirdParty/." "$app_root/Contents/Resources/ThirdParty/"
cp "$notice_payload/Assets/Fonts/"*-LICENSE.txt "$app_root/Contents/Resources/Assets/Fonts/"
cp "$notice_payload/Assets/Icons/Lucide-LICENSE.txt" "$app_root/Contents/Resources/Assets/Icons/"
for payload_rid in "${payload_rids[@]}"; do
  arch="$(payload_arch "$payload_rid")"
  if (( universal )); then
    payload_dir="$app_macos/$arch"
  else
    payload_dir="$app_macos"
  fi
  find "$payload_dir" -type d -name ThirdParty -prune -exec rm -rf {} +
  find "$payload_dir" -type f \( -name LICENSE -o -name THIRD-PARTY-NOTICES.md \) -exec rm -f {} +
done
cp "$repo_root/src/Libzora.App/Assets/Icons/Libzora.ico" "$app_root/Contents/Resources/Libzora.ico"

# Compile the layered Icon Composer artwork for Liquid Glass appearances and
# a complete .icns fallback for older macOS releases. Both must be generated
# together so their name and geometry match. This requires Xcode 26 or newer.
icon_source="$repo_root/scripts/macos/Libzora.icon"
icon_output="$work_root/compiled-icon"
if [[ ! -f "$icon_source/icon.json" ]]; then
  echo "Missing Icon Composer source: $icon_source" >&2
  exit 2
fi
mkdir -p "$icon_output"
xcrun actool --compile "$icon_output" \
  --platform macosx --target-device mac --minimum-deployment-target 12.0 \
  --app-icon Libzora --standalone-icon-behavior all \
  --output-partial-info-plist "$icon_output/partial.plist" \
  --warnings --notices --errors "$icon_source"
if [[ ! -s "$icon_output/Assets.car" || ! -s "$icon_output/Libzora.icns" ]]; then
  echo "Icon compilation did not produce both Assets.car and Libzora.icns; use Xcode 26 or newer." >&2
  exit 2
fi
cp "$icon_output/Assets.car" "$app_root/Contents/Resources/Assets.car"
cp "$icon_output/Libzora.icns" "$app_root/Contents/Resources/Libzora.icns"

# The bundled MTP libraries and their licences are copied with each payload.
mtp_deps="$repo_root/artifacts/macos-deps/$(payload_arch "${payload_rids[0]}")"
mkdir -p "$app_root/Contents/Resources/ThirdParty"
cp "$mtp_deps/prefix/share/licenses/libmtp-COPYING" \
  "$app_root/Contents/Resources/ThirdParty/libmtp-COPYING"
cp "$mtp_deps/prefix/share/licenses/libusb-COPYING" \
  "$app_root/Contents/Resources/ThirdParty/libusb-COPYING"

cat > "$app_root/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDisplayName</key><string>Libzora</string>
  <key>CFBundleExecutable</key><string>Libzora</string>
  <key>CFBundleIdentifier</key><string>io.github.kingstacker.libzora</string>
  <key>NSUbiquitousContainers</key>
  <dict>
    <key>iCloud.com.kingstacker.libzora</key>
    <dict>
      <key>NSUbiquitousContainerIsDocumentScopePublic</key><false/>
      <key>NSUbiquitousContainerName</key><string>Libzora</string>
      <key>NSUbiquitousContainerSupportedFolderLevels</key><string>Any</string>
    </dict>
  </dict>
  <key>CFBundleIconFile</key><string>Libzora</string>
  <key>CFBundleIconName</key><string>Libzora</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleLocalizations</key><array><string>en</string><string>zh-Hans</string></array>
  <key>CFBundleName</key><string>Libzora</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$short_version</string>
  <key>CFBundleVersion</key><string>$build_version</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>CFBundleDocumentTypes</key>
  <array>
    <dict>
      <key>CFBundleTypeName</key><string>EPUB</string>
      <key>CFBundleTypeRole</key><string>Viewer</string>
      <key>LSHandlerRank</key><string>Alternate</string>
      <key>LSItemContentTypes</key><array><string>org.idpf.epub-container</string></array>
      <key>CFBundleTypeExtensions</key><array><string>epub</string></array>
    </dict>
    <dict>
      <key>CFBundleTypeName</key><string>PDF</string>
      <key>CFBundleTypeRole</key><string>Viewer</string>
      <key>LSHandlerRank</key><string>Alternate</string>
      <key>LSItemContentTypes</key><array><string>com.adobe.pdf</string></array>
      <key>CFBundleTypeExtensions</key><array><string>pdf</string></array>
    </dict>
    <dict>
      <key>CFBundleTypeName</key><string>Kindle eBook</string>
      <key>CFBundleTypeRole</key><string>Viewer</string>
      <key>LSHandlerRank</key><string>Alternate</string>
      <key>LSItemContentTypes</key><array>
        <string>io.github.kingstacker.libzora.mobi</string>
        <string>io.github.kingstacker.libzora.azw3</string>
      </array>
      <key>CFBundleTypeExtensions</key><array><string>mobi</string><string>azw3</string></array>
    </dict>
    <dict>
      <key>CFBundleTypeName</key><string>Plain Text</string>
      <key>CFBundleTypeRole</key><string>Viewer</string>
      <key>LSHandlerRank</key><string>Alternate</string>
      <key>LSItemContentTypes</key><array><string>public.plain-text</string></array>
      <key>CFBundleTypeExtensions</key><array><string>txt</string></array>
    </dict>
  </array>
  <key>UTExportedTypeDeclarations</key>
  <array>
    <dict>
      <key>UTTypeIdentifier</key><string>io.github.kingstacker.libzora.mobi</string>
      <key>UTTypeDescription</key><string>Mobipocket eBook</string>
      <key>UTTypeConformsTo</key><array><string>public.data</string></array>
      <key>UTTypeTagSpecification</key><dict>
        <key>public.filename-extension</key><array><string>mobi</string></array>
        <key>public.mime-type</key><string>application/x-mobipocket-ebook</string>
      </dict>
    </dict>
    <dict>
      <key>UTTypeIdentifier</key><string>io.github.kingstacker.libzora.azw3</string>
      <key>UTTypeDescription</key><string>Kindle eBook (AZW3)</string>
      <key>UTTypeConformsTo</key><array><string>public.data</string></array>
      <key>UTTypeTagSpecification</key><dict>
        <key>public.filename-extension</key><array><string>azw3</string></array>
      </dict>
    </dict>
  </array>
</dict>
</plist>
EOF

# Ad-hoc signing keeps locally built bundles internally consistent. Set
# APPLE_SIGNING_IDENTITY to a Developer ID Application identity for a
# distributable hardened-runtime signature. If APPLE_NOTARY_PROFILE names a
# notarytool keychain profile, the finished bundle is also notarized/stapled.
signing_identity="${APPLE_SIGNING_IDENTITY:--}"
require_notarization="${APPLE_REQUIRE_NOTARIZATION:-0}"
notary_key_path="${APPLE_NOTARY_KEY_PATH:-}"
notary_key_id="${APPLE_NOTARY_KEY_ID:-}"
notary_issuer="${APPLE_NOTARY_ISSUER:-}"
notary_profile="${APPLE_NOTARY_PROFILE:-}"
if [[ "$require_notarization" == "1" ]]; then
  if [[ "$signing_identity" == "-" ]]; then
    echo "APPLE_SIGNING_IDENTITY is required for a distributable macOS build." >&2
    exit 2
  fi
  if [[ -z "$notary_profile" && ( -z "$notary_key_path" || -z "$notary_key_id" || -z "$notary_issuer" ) ]]; then
    echo "Notarization credentials are required; set APPLE_NOTARY_* or APPLE_NOTARY_PROFILE." >&2
    exit 2
  fi
fi
base_entitlements="$repo_root/scripts/macos/Libzora.entitlements"
if [[ ! -f "$base_entitlements" ]]; then
  echo "Missing entitlements file: $base_entitlements" >&2
  exit 2
fi
runtime_entitlements_file="$work_root/Libzora.runtime.entitlements"
entitlements_file="$work_root/Libzora.app.entitlements"
icloud_profile="${APPLE_ICLOUD_PROVISIONING_PROFILE:-}"
profile_args=()
if [[ -n "$icloud_profile" ]]; then
  if [[ "$signing_identity" == "-" || ! -f "$icloud_profile" ]]; then
    echo "iCloud requires a valid APPLE_ICLOUD_PROVISIONING_PROFILE and an Apple signing identity." >&2
    exit 2
  fi
  decoded_profile="$work_root/icloud-profile.plist"
  security cms -D -i "$icloud_profile" > "$decoded_profile"
  profile_args=(--profile "$decoded_profile")
  cp "$icloud_profile" "$app_root/Contents/embedded.provisionprofile"
elif [[ "${APPLE_REQUIRE_ICLOUD:-0}" == "1" ]]; then
  echo "APPLE_ICLOUD_PROVISIONING_PROFILE is required for an iCloud-enabled macOS release." >&2
  exit 2
else
  printf 'No iCloud provisioning profile: signing a runnable diagnostic build without iCloud authorization.\n'
fi
python3 -I "$repo_root/scripts/prepare-macos-icloud-signing.py" \
  --base "$base_entitlements" ${profile_args[@]+"${profile_args[@]}"} \
  --runtime-output "$runtime_entitlements_file" --app-output "$entitlements_file"

# Sign nested Mach-O images from the inside out, then the bundle. `--deep` is
# deprecated for distribution and only signs nested code with the top-level
# options; the hardened runtime needs entitlements on the real executables
# (the universal launcher, both payload apphosts, and the MCP server).
sign_args=(--force)
if [[ "$signing_identity" != "-" ]]; then
  sign_args+=(--options runtime --timestamp)
fi
# Sign the widget extension as its own bundle with the App Group entitlement.
# The outer app signature then seals the plugin; signing its executable again
# in the loop below would break the nested CodeResources.
widget_appex="$app_root/Contents/PlugIns/LibzoraWidgets.appex"
codesign "${sign_args[@]}" \
  --entitlements "$repo_root/src/Libzora.Widgets/LibzoraWidgets.macOS.entitlements" \
  --sign "$signing_identity" "$widget_appex"
while IFS= read -r -d '' binary; do
  [[ "$binary" == "$app_macos/Libzora" ]] && continue
  case "$binary" in
    "$widget_appex"/*|"$app_root/Contents/embedded.provisionprofile") continue ;;
  esac
  # Files under Contents/Resources are sealed by the outer bundle signature;
  # `codesign --deep` does not require individual signatures for them.
  # Everything under Contents/MacOS is treated as nested code and must be
  # signed.
  case "$binary" in
    "$app_root/Contents/Resources/"*) continue ;;
  esac
  file_type="$(file -b "$binary")"
  if [[ "$file_type" == *Mach-O* ]]; then
    # Native code needs the hardened runtime (for Developer ID builds), a
    # secure timestamp, and entitlements when it is an executable.
    binary_args=("${sign_args[@]}" --sign "$signing_identity")
    if [[ "$file_type" == *executable* ]]; then
      case "$binary" in
        "$app_macos/x86_64/Libzora"|"$app_macos/arm64/Libzora")
          binary_args+=(--entitlements "$entitlements_file") ;;
        *) binary_args+=(--entitlements "$runtime_entitlements_file") ;;
      esac
    fi
  else
    # Managed assemblies, PDBs and other payload files are generic code
    # objects for `codesign --deep`. Signing them keeps deep verification and
    # notarization checks consistent with the previous --deep behavior, but
    # they do not need the hardened runtime or a timestamp round-trip.
    binary_args=(--force --sign "$signing_identity")
  fi
  codesign "${binary_args[@]}" "$binary"
done < <(find "$app_root" -type f -print0)

codesign "${sign_args[@]}" \
  --entitlements "$entitlements_file" \
  --sign "$signing_identity" "$app_root"
codesign --verify --deep --strict "$app_root"
plutil -lint "$app_root/Contents/Info.plist" >/dev/null
dotnet run --file "$repo_root/scripts/verify-third-party.cs" -- --mtp-source "$mtp_source_bundle"

# Build a single-icon installer DMG. The root volume contains only
# `Install Libzora.app` centered in the window; double-clicking it installs
# the embedded signed `Libzora.app` to `/Applications/Libzora.app` and launches
# it. Styling writes `.DS_Store` directly via `make-dmg-dsstore.py` without
# requiring Finder GUI automation (unless `LIBZORA_DMG_STYLE=finder` is set).
build_installer_app() {
  local installer_root="$1"
  local embedded_app="$2"
  local installer_source="$repo_root/scripts/macos/LibzoraInstaller.swift"
  local installer_entitlements="$repo_root/scripts/macos/LibzoraInstaller.entitlements"
  if [[ ! -f "$installer_source" || ! -f "$installer_entitlements" ]]; then
    echo "Missing macOS installer source or entitlements." >&2
    exit 2
  fi

  local installer_macos="$installer_root/Contents/MacOS"
  local installer_resources="$installer_root/Contents/Resources"
  local installer_helpers="$installer_root/Contents/Helpers"
  mkdir -p "$installer_macos" "$installer_resources/en.lproj" "$installer_resources/zh-Hans.lproj" "$installer_helpers"

  local sdk_path module_cache
  sdk_path="$(xcrun --sdk macosx --show-sdk-path)"
  module_cache="$work_root/installer-swift-module-cache"
  mkdir -p "$module_cache"

  local installer_binaries=()
  for payload_rid in "${payload_rids[@]}"; do
    local arch target out_bin
    arch="$(payload_arch "$payload_rid")"
    target="${arch}-apple-macos12.0"
    out_bin="$work_root/LibzoraInstaller-$arch"
    xcrun --sdk macosx swiftc \
      -sdk "$sdk_path" -target "$target" -swift-version 5 \
      -module-cache-path "$module_cache" -O \
      -framework AppKit -framework Foundation \
      "$installer_source" -o "$out_bin"
    installer_binaries+=("$out_bin")
  done

  if (( ${#installer_binaries[@]} == 1 )); then
    cp "${installer_binaries[0]}" "$installer_macos/LibzoraInstaller"
  else
    lipo -create -output "$installer_macos/LibzoraInstaller" "${installer_binaries[@]}"
  fi
  chmod 0755 "$installer_macos/LibzoraInstaller"

  cp "$icon_output/Assets.car" "$installer_resources/Assets.car"
  cp "$icon_output/Libzora.icns" "$installer_resources/Libzora.icns"

  cat > "$installer_resources/en.lproj/InfoPlist.strings" <<'EOF'
"CFBundleDisplayName" = "Install Libzora";
"CFBundleName" = "Install Libzora";
"NSAppleEventsUsageDescription" = "Install Libzora requests administrator permission only when /Applications is not writable by the current user.";
EOF
  cat > "$installer_resources/zh-Hans.lproj/InfoPlist.strings" <<'EOF'
"CFBundleDisplayName" = "安装 Libzora";
"CFBundleName" = "安装 Libzora";
"NSAppleEventsUsageDescription" = "仅当当前用户对“应用程序”目录没有写入权限时，安装 Libzora 才会请求管理员授权。";
EOF

  cat > "$installer_root/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDisplayName</key><string>Install Libzora</string>
  <key>CFBundleExecutable</key><string>LibzoraInstaller</string>
  <key>CFBundleIdentifier</key><string>io.github.kingstacker.libzora.installer</string>
  <key>CFBundleIconFile</key><string>Libzora</string>
  <key>CFBundleIconName</key><string>Libzora</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleLocalizations</key><array><string>en</string><string>zh-Hans</string></array>
  <key>CFBundleName</key><string>Install Libzora</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$short_version</string>
  <key>CFBundleVersion</key><string>$build_version</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSAppleEventsUsageDescription</key><string>Install Libzora requests administrator permission only when /Applications is not writable by the current user.</string>
</dict>
</plist>
EOF

  # Preserve the sealed signature and stapled ticket on Libzora.app.
  ditto "$embedded_app" "$installer_helpers/Libzora.app"

  codesign "${sign_args[@]}" \
    --entitlements "$installer_entitlements" \
    --sign "$signing_identity" "$installer_macos/LibzoraInstaller"
  codesign "${sign_args[@]}" \
    --entitlements "$installer_entitlements" \
    --sign "$signing_identity" "$installer_root"
  codesign --verify --deep --strict "$installer_root"
  codesign --verify --deep --strict "$installer_helpers/Libzora.app"
  plutil -lint "$installer_root/Contents/Info.plist" >/dev/null
}

notarize_and_staple_bundle() {
  local bundle_path="$1"
  local zip_name="$2"
  local notarization_zip="$work_root/$zip_name"
  if [[ -n "$notary_key_path" ]]; then
    ditto -c -k --keepParent "$bundle_path" "$notarization_zip"
    xcrun notarytool submit "$notarization_zip" \
      --key "$notary_key_path" --key-id "$notary_key_id" --issuer "$notary_issuer" --wait
    xcrun stapler staple "$bundle_path"
    xcrun stapler validate "$bundle_path"
  elif [[ -n "$notary_profile" ]]; then
    ditto -c -k --keepParent "$bundle_path" "$notarization_zip"
    xcrun notarytool submit "$notarization_zip" \
      --keychain-profile "$notary_profile" --wait
    xcrun stapler staple "$bundle_path"
    xcrun stapler validate "$bundle_path"
  fi
}

create_dmg() {
  local dmg_path="$1"
  local installer_bundle="$2"
  local staging="$work_root/dmg-staging"
  local rw_image="$work_root/Libzora-rw.dmg"
  local mountpoint background
  background="$repo_root/scripts/macos/dmg-background.png"
  rm -rf "$staging" "$rw_image" "$dmg_path"
  mkdir -p "$staging"
  ditto "$installer_bundle" "$staging/ .app"
  if [[ -f "$background" ]]; then
    mkdir -p "$staging/.background"
    cp "$background" "$staging/.background/background.png"
  fi

  # Allow opting out of writable DMG mounting when running in restricted environments.
  if [[ "${LIBZORA_DMG_STYLE:-1}" == "0" ]]; then
    printf 'Creating unstyled disk image: %s\n' "$dmg_path"
    hdiutil create -volname "Libzora" -srcfolder "$staging" \
      -fs HFS+ -format UDZO -imagekey zlib-level=9 -ov "$dmg_path"
    return
  fi

  printf 'Creating writable disk image for single-icon layout: %s\n' "$rw_image"
  hdiutil create -volname "Libzora" -srcfolder "$staging" \
    -fs HFS+ -format UDRW -ov "$rw_image"

  local attach_output volume_name
  if ! attach_output="$(hdiutil attach -nobrowse -noautoopen "$rw_image" 2>&1)"; then
    printf '%s\n' "$attach_output" >&2
    return 1
  fi
  mountpoint="$(printf '%s\n' "$attach_output" |
    awk -F '\t' '/\/Volumes\// { print $NF; exit }')"
  if [[ -z "$mountpoint" ]]; then
    echo "Unable to mount the staged DMG at /Volumes." >&2
    return 1
  fi
  volume_name="$(basename "$mountpoint")"

  python3 -I "$repo_root/scripts/macos/make-dmg-dsstore.py" "$mountpoint" \
    --item " .app" \
    --background ".background/background.png" \
    --bounds "{{100, 100}, {520, 388}}" \
    --icon-x 260 --icon-y 154 --icon-size 128

  if [[ "${LIBZORA_DMG_STYLE:-1}" == "finder" && -f "$background" ]]; then
    sleep 1
    osascript - "$volume_name" <<'APPLESCRIPT' &
on run argv
tell application "Finder"
  tell disk (item 1 of argv)
    open
    delay 1
    set current view of container window to icon view
    set toolbar visible of container window to false
    set statusbar visible of container window to false
    set the bounds of container window to {100, 100, 620, 488}
    set viewOptions to the icon view options of container window
    set arrangement of viewOptions to not arranged
    set icon size of viewOptions to 128
    try
      set background picture of viewOptions to file ".background:background.png"
    end try
    set position of item " .app" of container window to {260, 154}
    update without registering applications
    delay 1
    close
  end tell
end tell
end run
APPLESCRIPT
    local style_pid=$!
    local waited=0
    while kill -0 "$style_pid" 2>/dev/null && (( waited < 60 )); do
      sleep 0.5
      waited=$((waited + 1))
    done
    if kill -0 "$style_pid" 2>/dev/null; then
      kill "$style_pid" 2>/dev/null || true
      echo "Finder DMG layout timed out; keeping the generated .DS_Store layout." >&2
    else
      wait "$style_pid" || echo "Finder DMG layout failed; keeping the generated .DS_Store layout." >&2
    fi
  fi

  # Finder/Spotlight may create metadata directories while the read-write image is mounted.
  rm -rf "$mountpoint/.fseventsd" "$mountpoint/.Trashes" 2>/dev/null || true
  sync
  if ! hdiutil detach -quiet "$mountpoint"; then
    hdiutil detach -force -quiet "$mountpoint" || true
  fi
  hdiutil convert -quiet "$rw_image" -format UDZO \
    -imagekey zlib-level=9 -o "$dmg_path"
  rm -f "$rw_image"
}

notarize_and_staple_bundle "$app_root" "Libzora-notarization.zip"

installer_root="$work_root/ .app"
build_installer_app "$installer_root" "$app_root"
notarize_and_staple_bundle "$installer_root" "LibzoraInstaller-notarization.zip"

dmg_path="$output_root/Libzora-$version-$rid.dmg"
create_dmg "$dmg_path" "$installer_root"

if [[ "$signing_identity" != "-" ]]; then
  codesign --force --timestamp --sign "$signing_identity" "$dmg_path"
  codesign --verify --strict "$dmg_path"
fi

# A DMG is a separate notarization artifact. Submitting it after both the inner
# Libzora.app and outer Install Libzora.app have been stapled keeps both the
# installed copy and the installer disk image valid offline.
if [[ -n "$notary_key_path" ]]; then
  xcrun notarytool submit "$dmg_path" \
    --key "$notary_key_path" --key-id "$notary_key_id" --issuer "$notary_issuer" --wait
  xcrun stapler staple "$dmg_path"
  xcrun stapler validate "$dmg_path"
elif [[ -n "$notary_profile" ]]; then
  xcrun notarytool submit "$dmg_path" \
    --keychain-profile "$notary_profile" --wait
  xcrun stapler staple "$dmg_path"
  xcrun stapler validate "$dmg_path"
fi

# Only the single-icon installer DMG is published; the app payload is not
# shipped as a separate archive.
