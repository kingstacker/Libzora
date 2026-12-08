#!/bin/zsh
set -euo pipefail

# Wrap PDFium's raw iOS dylib as a proper .framework bundle so App Store Connect
# accepts it (ITMS-90171) and lower LC_BUILD_VERSION minos to the app's
# SupportedOSPlatformVersion (ITMS-90208).
native_rid="$1"
source_dylib="$2"
output_dir="$3"
min_os_version="${4:-15.0}"

case "$native_rid" in
  ios-arm64)
    platform_name="iPhoneOS"
    vtool_platform="ios"
    ;;
  iossimulator-arm64|iossimulator-x64)
    platform_name="iPhoneSimulator"
    vtool_platform="iossim"
    ;;
  *)
    print -u2 "Unsupported PDFium iOS runtime: $native_rid"
    exit 1
    ;;
esac

if [[ ! -f "$source_dylib" ]]; then
  print -u2 "Missing PDFium native library: $source_dylib"
  exit 1
fi

framework_dir="$output_dir/libpdfium.framework"
binary="$framework_dir/libpdfium"

rm -rf "$framework_dir"
mkdir -p "$framework_dir"
cp "$source_dylib" "$binary"
chmod 0755 "$binary"

codesign --remove-signature "$binary" 2>/dev/null || true

sdk_version="$(
  vtool -show-build "$binary" 2>/dev/null |
    awk '$1 == "sdk" && $2 != "" && $2 != "n/a" { print $2; exit }'
)"
if [[ -z "$sdk_version" ]]; then
  sdk_version="26.0"
fi

vtool -set-build-version "$vtool_platform" "$min_os_version" "$sdk_version" \
  -replace -output "$binary.tmp" "$binary"
mv "$binary.tmp" "$binary"
chmod 0755 "$binary"

install_name_tool -id "@rpath/libpdfium.framework/libpdfium" "$binary"

cat > "$framework_dir/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key>
  <string>en</string>
  <key>CFBundleExecutable</key>
  <string>libpdfium</string>
  <key>CFBundleIdentifier</key>
  <string>com.kingstacker.libzora.pdfium</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>libpdfium</string>
  <key>CFBundlePackageType</key>
  <string>FMWK</string>
  <key>CFBundleShortVersionString</key>
  <string>1.0</string>
  <key>CFBundleVersion</key>
  <string>1</string>
  <key>CFBundleSupportedPlatforms</key>
  <array>
    <string>$platform_name</string>
  </array>
  <key>MinimumOSVersion</key>
  <string>$min_os_version</string>
  <key>UIDeviceFamily</key>
  <array>
    <integer>1</integer>
    <integer>2</integer>
  </array>
</dict>
</plist>
EOF

plutil -lint "$framework_dir/Info.plist" >/dev/null
