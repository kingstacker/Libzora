#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Packaging cannot send anything to App Store Connect. In particular the former
# environment switch was not a review for the exact binary/destination.
if [[ "${UPLOAD_TO_TESTFLIGHT:-0}" != "0" ]]; then
  echo "Automatic TestFlight upload is disabled. Review the actual verified IPA and destination separately." >&2
  exit 2
fi
# This historical filename is retained for maintenance only. Never select
# production by accidentally using an old TestFlight recipe.
if [[ "${1:-}" != "--app-store" ]]; then
  echo "App Store production builds require --app-store. Use scripts/build-ios-full-beta.py for Beta." >&2
  exit 2
fi
shift
if [[ -f "$repo_root/.libzora-private-beta.json" ]]; then
  echo "Production cannot be built from private Beta staging." >&2
  exit 2
fi
for name in LIBZORA_ACCOUNT_SERVER_INTERNATIONAL LIBZORA_ACCOUNT_SERVER_CHINA \
            LIBZORA_ENABLE_OFFICIAL_CLOUD_QA LIBZORA_ENABLE_OFFICIAL_CLOUD_PRODUCT_SANDBOX \
            LIBZORA_OFFICIAL_CLOUD_QA_PROFILE LibzoraOfficialCloudSandbox LibzoraOfficialCloud \
            LIBZORA_OFFICIAL_CLOUD_SANDBOX LIBZORA_APPLE_STOREKIT_SANDBOX LibzoraAppleStoreKitSandbox LibzoraFullBeta; do
  if printenv "$name" >/dev/null; then
    echo "Unset QA/server overrides before building a distributable client." >&2
    exit 2
  fi
done
csproj="$repo_root/src/Libzora.Mobile.iOS/Libzora.Mobile.iOS.csproj"
source "$repo_root/scripts/dotnet-sdk.sh"
require_repo_dotnet_sdk "$repo_root"
if [[ ! "${LIBZORA_IOS_EXPORT_COMPLIANCE_CODE:-}" =~ ^[A-Za-z0-9][A-Za-z0-9_-]{5,127}$ ]]; then
  echo "Configure a valid LIBZORA_IOS_EXPORT_COMPLIANCE_CODE on the signing host." >&2
  exit 2
fi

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
output_dir="${3:-artifacts/ios-app-store}"
official_cloud=false
case "${4:-}" in
  "") ;;
  --official-cloud) official_cloud=true ;;
  *) echo "Unknown packaging option." >&2; exit 2 ;;
esac
if [[ "$#" -gt 4 ]]; then echo "Unexpected packaging arguments." >&2; exit 2; fi

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Version must contain three numeric components (X.Y.Z): $version" >&2
  exit 2
fi
if [[ ! "$build_number" =~ ^[1-9][0-9]{0,8}$ ]]; then
  echo "Build number must be a positive integer: $build_number" >&2
  exit 2
fi

python3 -I "$repo_root/scripts/check-beta-config.py"
if [[ -e "$output_dir/Libzora-${version}-${build_number}-ios.ipa" || -L "$output_dir/Libzora-${version}-${build_number}-ios.ipa" ]]; then
  echo "Choose a new output directory or build number. Refusing to replace an IPA." >&2
  exit 2
fi

enable_widgets="${ENABLE_WIDGETS:-true}"
enable_icloud="${ENABLE_ICLOUD:-true}"
enable_apple_signin="${ENABLE_APPLE_SIGNIN:-false}"
enable_account_ui="${ENABLE_ACCOUNT_UI:-true}"
use_llvm="${IOS_TESTFLIGHT_USE_LLVM:-true}"

signing_identity="${APPLE_IOS_SIGNING_IDENTITY:-}"
if [[ -z "$signing_identity" ]]; then
  signing_identity="$(
    security find-identity -v -p codesigning |
      sed -n 's/.*"\(Apple Distribution:.*\)"/\1/p' |
      head -n 1
  )"
fi
if [[ "$signing_identity" != "Apple Distribution: "* ]]; then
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
  -p:ApplicationId=com.kingstacker.libzora
  -p:LibzoraFullBeta=false
  -p:LibzoraProductionAccounts=true
  -p:LibzoraAppleStoreKitSandbox=false
  -p:LibzoraOfficialCloudSandbox=false
  -p:LibzoraOfficialCloud="$official_cloud"
  -p:CodesignKey="$signing_identity"
  -p:CodesignProvision="$app_uuid"
  -p:EnableWidgets="$enable_widgets"
  -p:EnableICloud="$enable_icloud"
  -p:EnableAppleSignIn="$enable_apple_signin"
  -p:EnableAccountUi="$enable_account_ui"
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
python3 -I "$repo_root/scripts/check-ios-bundle-size.py" --ipa "$staging_ipa"
python3 -I "$repo_root/scripts/client-release.py" scan-production "$staging_ipa" \
  --platform ios --version "$version" --build "$build_number"

dotnet run --file "$repo_root/scripts/verify-third-party.cs" -- \
  --repository "$repo_root" \
  --assets "$repo_root/src/Libzora.Mobile.iOS/obj/project.assets.json" \
  --resources "$repo_root/src/Libzora.Mobile.iOS/obj/Release/net10.0-ios/ios-arm64/third-party-resources.map" \
  --archive "$staging_ipa" \
  --archive-prefix "Payload/Libzora.Mobile.iOS.app/" \
  --configuration Release

final_ipa="$output_dir/$ipa_name"
python3 -I - "$staging_ipa" "$final_ipa" <<'PY'
import shutil, sys
with open(sys.argv[1], 'rb') as source, open(sys.argv[2], 'xb') as target:
    shutil.copyfileobj(source, target)
PY

release_device_out="$repo_root/src/Libzora.Mobile.iOS/bin/Release/net10.0-ios/ios-arm64"
if compgen -G "$release_device_out/*.dSYM" >/dev/null; then
  dsym_zip="$output_dir/Libzora-${version}-${build_number}-ios-dSYMs.zip"
  rm -f "$dsym_zip"
  (
    cd "$release_device_out"
    zip -rq "$dsym_zip" *.dSYM
  )
fi

printf 'Built and verified App Store production IPA: %s\n' "$final_ipa"

printf 'No upload performed. Review this exact IPA, SHA-256, and intended App Store Connect action separately.\n'
shasum -a 256 "$final_ipa"
