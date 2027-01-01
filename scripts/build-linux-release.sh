#!/usr/bin/env bash
set -euo pipefail

version="${1:?usage: build-linux-release.sh VERSION [OUTPUT_DIR] [RID] [auto|full-beta|production]}"
output_root="${2:-artifacts/linux}"
rid="${3:-linux-x64}"
account_channel="${4-auto}"

case "$rid" in
  linux-x64) deb_arch="amd64" ;;
  linux-arm64) deb_arch="arm64" ;;
  *) echo "Unsupported Linux RID: $rid" >&2; exit 2 ;;
esac

case "$account_channel" in
  auto|full-beta|production) ;;
  *) echo 'Account channel must be auto, full-beta or production.' >&2; exit 2 ;;
esac
production_accounts=false
if [[ "$account_channel" != full-beta && "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  production_accounts=true
elif [[ "$account_channel" == production ]]; then
  echo 'Production accounts require a stable X.Y.Z version.' >&2
  exit 2
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ "$production_accounts" == "false" ]]; then
  python3 -I "$repo_root/scripts/check-beta-config.py"
fi
source "$repo_root/scripts/dotnet-sdk.sh"
require_repo_dotnet_sdk "$repo_root"
output_root="$(mkdir -p "$output_root" && cd "$output_root" && pwd)"
work_root="$(mktemp -d)"
trap 'rm -rf "$work_root"' EXIT
publish_root="$work_root/publish"
package_root="$work_root/deb"

cd "$repo_root"
dotnet publish "src/Libzora.Desktop.Linux/Libzora.Desktop.Linux.csproj" \
  -c Release -r "$rid" --self-contained true \
  -p:Version="$version" -p:PublishSingleFile=false -p:LibzoraProductionAccounts="$production_accounts" \
  -o "$publish_root"

mcp_publish_root="$work_root/mcp-publish"
dotnet publish "src/Libzora.McpServer/Libzora.McpServer.csproj" \
  -c Release -f net10.0 -r "$rid" --self-contained true \
  -p:Version="$version" -p:PublishSingleFile=false -p:LibzoraProductionAccounts="$production_accounts" \
  -o "$mcp_publish_root"
python3 -I "$repo_root/scripts/merge-mcp-payload.py" "$publish_root" "$mcp_publish_root"
if [[ ! -f "$publish_root/Libzora.McpServer" || ! -L "$publish_root/mcp/Libzora.McpServer" ]]; then
  echo "Merged output does not contain the MCP server executable and compatibility symlink." >&2
  exit 1
fi
chmod 0755 "$publish_root/Libzora.McpServer"

python3 -I "$repo_root/scripts/bundle-calibre-converter.py" \
  --rid "$rid" --output "$publish_root/CalibreConverter"

cp "$repo_root/LICENSE" "$publish_root/LICENSE"
cp "$repo_root/docs/cross-platform.md" "$publish_root/LINUX-README.md"
tar -C "$publish_root" -czf "$output_root/Libzora-$version-$rid.tar.gz" .

install -d "$package_root/DEBIAN" "$package_root/opt/libzora" \
  "$package_root/usr/bin" "$package_root/usr/share/applications" \
  "$package_root/usr/share/icons/hicolor/256x256/apps" "$package_root/usr/share/pixmaps"
cp -a "$publish_root/." "$package_root/opt/libzora/"
install -m 0644 "$repo_root/src/Libzora.App/Assets/Icons/libzora.png" \
  "$package_root/usr/share/icons/hicolor/256x256/apps/libzora.png"
install -m 0644 "$repo_root/src/Libzora.App/Assets/Icons/libzora.png" \
  "$package_root/usr/share/pixmaps/libzora.png"

cat > "$package_root/DEBIAN/control" <<EOF
Package: libzora
Version: $version
Section: utils
Priority: optional
Architecture: $deb_arch
Maintainer: kingstacker
Depends: libfontconfig1, libice6, libsm6, libsecret-tools, libwebkit2gtk-4.1-0 | libwpewebkit-2.0-1
Recommends: udisks2
Suggests: libwpewebkit-2.0-1
Description: Personal ebook library, reader and Kindle manager
 Libzora combines a local ebook library, reading, conversion and
 mounted USB Kindle management in an Avalonia desktop application.
EOF

cat > "$package_root/usr/bin/libzora" <<'EOF'
#!/usr/bin/env sh
export GDK_BACKEND="${GDK_BACKEND:-x11}"
exec /opt/libzora/Libzora "$@"
EOF
chmod 0755 "$package_root/usr/bin/libzora" "$package_root/opt/libzora/Libzora"

cat > "$package_root/usr/share/applications/libzora.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Libzora
Comment=Ebook library, reader and Kindle manager
Exec=libzora
Icon=libzora
Terminal=false
Categories=Office;Viewer;
StartupWMClass=libzora
EOF

# Debian installation expands the compressed runtime once into the shared
# read-only program tree. Portable archives prepare a per-user copy on launch.
cat > "$package_root/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -eu
if [ "$1" = configure ]; then
  archive="$(/usr/bin/find /opt/libzora/CalibreConverter -maxdepth 1 -name 'calibre-converter-*-linux-*.tar.xz' -type f)"
  [ -n "$archive" ]
  stage="$(mktemp -d /opt/libzora/.calibre-install.XXXXXX)"
  trap 'rm -rf "$stage"' EXIT
  (cd /opt/libzora/CalibreConverter && sha256sum -c SHA256SUMS.txt)
  /usr/bin/tar -xJf "$archive" -C "$stage"
  [ ! -L /opt/libzora/Calibre ]
  backup="/opt/libzora/.calibre-previous"
  [ ! -e "$backup" ]
  if [ -d /opt/libzora/Calibre ]; then /bin/mv /opt/libzora/Calibre "$backup"; fi
  if ! /bin/mv "$stage/calibre-converter" /opt/libzora/Calibre; then
    if [ -d "$backup" ]; then /bin/mv "$backup" /opt/libzora/Calibre; fi
    exit 1
  fi
  /bin/rm -rf "$backup"
fi
EOF
chmod 0755 "$package_root/DEBIAN/postinst"

dpkg-deb --build --root-owner-group "$package_root" \
  "$output_root/libzora_${version}_${deb_arch}.deb"
