#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
csproj="$repo_root/src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj"
source "$repo_root/scripts/dotnet-sdk.sh"
require_repo_dotnet_sdk "$repo_root"

# Default version and build number come from Libzora.Mobile.iOS.csproj so an
# explicit override stays optional.
default_version="$(
  python3 -I - "$csproj" <<'PY'
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
root = ET.fromstring(Path(sys.argv[1]).read_text(encoding="utf-8"))
elem = root.find(".//ApplicationDisplayVersion")
print((elem.text or "1.1.8").strip() if elem is not None else "1.1.8")
PY
)"
default_build="$(
  python3 -I - "$csproj" <<'PY'
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
root = ET.fromstring(Path(sys.argv[1]).read_text(encoding="utf-8"))
elem = root.find(".//ApplicationVersion")
print((elem.text or "16").strip() if elem is not None else "16")
PY
)"

version="${1:-$default_version}"
build_number="${2:-$default_build}"
output_dir="${3:-artifacts/ios-testflight}"

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Version must contain three numeric components (X.Y.Z): $version" >&2
  exit 2
fi
if [[ ! "$build_number" =~ ^[0-9]+$ ]]; then
  echo "Build number must be a positive integer: $build_number" >&2
  exit 2
fi

enable_widgets="${ENABLE_WIDGETS:-true}"
enable_icloud="${ENABLE_ICLOUD:-true}"
enable_apple_signin="${ENABLE_APPLE_SIGNIN:-false}"
enable_account_ui="${ENABLE_ACCOUNT_UI:-false}"
enable_registration="${ENABLE_REGISTRATION:-false}"
use_llvm="${IOS_TESTFLIGHT_USE_LLVM:-true}"
upload_to_testflight="${UPLOAD_TO_TESTFLIGHT:-0}"

signing_identity="${APPLE_IOS_SIGNING_IDENTITY:-}"
if [[ -z "$signing_identity" ]]; then
  signing_identity="$(
    security find-identity -v -p codesigning |
      sed -n 's/.*"\(Apple Distribution:.*\)"/\1/p' |
      head -n 1
  )"
fi
if [[ -z "$signing_identity" ]]; then
  echo "Missing Apple Distribution signing identity. Set APPLE_IOS_SIGNING_IDENTITY or install an Apple Distribution certificate in your keychain." >&2
  exit 2
fi

app_profile_input="${APPLE_IOS_PROVISIONING_PROFILE:-}"
if [[ -z "$app_profile_input" ]]; then
  echo "Set APPLE_IOS_PROVISIONING_PROFILE to the .mobileprovision file path or UUID for com.kingstacker.libzora." >&2
  exit 2
fi

widget_profile_input="${APPLE_IOS_WIDGET_PROVISIONING_PROFILE:-}"
if [[ "$enable_widgets" == "true" && -z "$widget_profile_input" ]]; then
  echo "Set APPLE_IOS_WIDGET_PROVISIONING_PROFILE to the .mobileprovision file path or UUID for com.kingstacker.libzora.widgets (or set ENABLE_WIDGETS=false)." >&2
  exit 2
fi

profile_args=(--app-profile "$app_profile_input")
if [[ -n "$widget_profile_input" ]]; then
  profile_args+=(--widget-profile "$widget_profile_input")
fi
[[ "$enable_widgets" == "true" ]] && profile_args+=(--require-widgets) || profile_args+=(--no-require-widgets)
[[ "$enable_icloud" == "true" ]] && profile_args+=(--require-icloud) || profile_args+=(--no-require-icloud)
[[ "$enable_apple_signin" == "true" ]] && profile_args+=(--require-apple-signin) || profile_args+=(--no-require-apple-signin)

profile_json="$(python3 -I "$repo_root/scripts/prepare-ios-testflight-signing.py" "${profile_args[@]}")"
{
  IFS= read -r app_uuid
  IFS= read -r app_profile_path
  IFS= read -r widget_profile_path
} < <(
  python3 -I - "$profile_json" <<'PY'
import json
import sys
data = json.loads(sys.argv[1])
print(data["app_uuid"])
print(data["app_profile_path"])
print(data["widget_profile_path"])
PY
)

# Ensure MSBuild can look up the main profile by UUID inside Xcode's profile store.
xcode_profiles_dir="$HOME/Library/Developer/Xcode/UserData/Provisioning Profiles"
mkdir -p "$xcode_profiles_dir"
if [[ -n "$app_uuid" && -n "$app_profile_path" && ! -f "$xcode_profiles_dir/$app_uuid.mobileprovision" ]]; then
  cp "$app_profile_path" "$xcode_profiles_dir/$app_uuid.mobileprovision"
fi

work_root="$(mktemp -d)"
trap 'rm -rf "$work_root"' EXIT
output_dir="$(mkdir -p "$output_dir" && cd "$output_dir" && pwd)"

cd "$repo_root"
# Clean prior ios-arm64 Release outputs so codesign/linker artifacts cannot go stale.
rm -rf "src/Libzora.Mobile.iOS/obj/Release/net10.0-ios/ios-arm64" \
       "src/Libzora.Mobile.iOS/bin/Release/net10.0-ios/ios-arm64"

dotnet restore "$csproj" -r ios-arm64 -nodeReuse:false

ipa_name="Libzora-${version}-${build_number}-ios.ipa"
staging_ipa="$work_root/ipa/$ipa_name"

publish_props=(
  -c Release
  -f net10.0-ios
  -r ios-arm64
  -nodeReuse:false
  -p:UseSharedCompilation=false
  -p:_SdkIsSimulator=false
  -p:Registrar=static
  -p:Optimize=true
  -p:MtouchUseLlvm="$use_llvm"
  -p:MtouchDebug=false
  -p:BuildIpa=true
  -p:IpaPackagePath="$staging_ipa"
  -p:ApplicationDisplayVersion="$version"
  -p:ApplicationVersion="$build_number"
  -p:CodesignKey="$signing_identity"
  -p:CodesignProvision="$app_uuid"
  -p:EnableWidgets="$enable_widgets"
  -p:EnableICloud="$enable_icloud"
  -p:EnableAppleSignIn="$enable_apple_signin"
  -p:EnableAccountUi="$enable_account_ui"
  -p:EnableRegistration="$enable_registration"
)
if [[ "$enable_widgets" == "true" ]]; then
  publish_props+=(-p:WidgetProvisioningProfile="$widget_profile_path")
fi
if [[ "$enable_icloud" == "true" ]]; then
  publish_props+=(-p:ICloudContainerEnvironment=Production)
fi

dotnet publish "$csproj" "${publish_props[@]}"

if [[ ! -f "$staging_ipa" ]]; then
  echo "Expected IPA was not produced: $staging_ipa" >&2
  exit 1
fi

verify_args=(
  --ipa "$staging_ipa"
  --expect-version "$version"
  --expect-build "$build_number"
)
if [[ "$enable_widgets" == "true" ]]; then
  verify_args+=(--expect-widgets)
fi
if [[ "$enable_icloud" == "true" ]]; then
  verify_args+=(--expect-icloud)
fi
if [[ "$enable_apple_signin" == "true" ]]; then
  verify_args+=(--expect-apple-signin)
fi
python3 -I "$repo_root/scripts/verify-ios-ipa.py" "${verify_args[@]}"

dotnet run --file "$repo_root/scripts/verify-third-party.cs" -- \
  --repository "$repo_root" \
  --assets "$repo_root/src/Libzora.Mobile.iOS/obj/project.assets.json" \
  --resources "$repo_root/src/Libzora.Mobile.iOS/obj/Release/net10.0-ios/ios-arm64/third-party-resources.map" \
  --archive "$staging_ipa" \
  --archive-prefix "Payload/Libzora.Mobile.iOS.app/" \
  --configuration Release

final_ipa="$output_dir/$ipa_name"
cp -f "$staging_ipa" "$final_ipa"

release_device_out="$repo_root/src/Libzora.Mobile.iOS/bin/Release/net10.0-ios/ios-arm64"
if compgen -G "$release_device_out/*.dSYM" >/dev/null; then
  dsym_zip="$output_dir/Libzora-${version}-${build_number}-ios-dSYMs.zip"
  rm -f "$dsym_zip"
  (
    cd "$release_device_out"
    zip -rq "$dsym_zip" *.dSYM
  )
fi

printf 'Built and verified TestFlight IPA: %s\n' "$final_ipa"

if [[ "$upload_to_testflight" == "1" ]]; then
  if [[ -z "${APPLE_NOTARY_KEY_ID:-}" || -z "${APPLE_NOTARY_ISSUER:-}" || -z "${APPLE_NOTARY_KEY_PATH:-}" ]]; then
    echo "UPLOAD_TO_TESTFLIGHT=1 requires APPLE_NOTARY_KEY_ID, APPLE_NOTARY_ISSUER, and APPLE_NOTARY_KEY_PATH." >&2
    exit 2
  fi
  if [[ ! -f "$APPLE_NOTARY_KEY_PATH" ]]; then
    echo "Missing App Store Connect API key file: $APPLE_NOTARY_KEY_PATH" >&2
    exit 2
  fi
  private_keys_dir="$work_root/private_keys"
  mkdir -p "$private_keys_dir"
  cp "$APPLE_NOTARY_KEY_PATH" "$private_keys_dir/AuthKey_${APPLE_NOTARY_KEY_ID}.p8"
  chmod 600 "$private_keys_dir/AuthKey_${APPLE_NOTARY_KEY_ID}.p8"
  API_PRIVATE_KEYS_DIR="$private_keys_dir" \
    xcrun altool --upload-app \
      -f "$final_ipa" \
      -t ios \
      --apiKey "$APPLE_NOTARY_KEY_ID" \
      --apiIssuer "$APPLE_NOTARY_ISSUER"
else
  printf 'Next: upload with Transporter.app or run:\n'
  printf '  API_PRIVATE_KEYS_DIR=/path/to/keys xcrun altool --upload-app -f "%s" -t ios --apiKey <KEY_ID> --apiIssuer <ISSUER_ID>\n' "$final_ipa"
fi
