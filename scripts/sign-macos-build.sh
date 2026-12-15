#!/usr/bin/env bash
set -euo pipefail

usage() {
  echo "Usage: bash scripts/sign-macos-build.sh [--check] RUN_ID [OUTPUT_DIR]"
  echo "Set APPLE_NOTARY_PROFILE to override the local libzora-notary keychain profile."
  echo "Set APPLE_SIGNING_IDENTITY if more than one Developer ID Application identity is installed."
}

check_only=0
case "${1:-}" in
  -h|--help) usage; exit ;;
  --check) check_only=1; shift ;;
esac
run_id="${1:-}"
if [[ ! "$run_id" =~ ^[1-9][0-9]*$ || "$#" -gt 2 ]]; then
  usage >&2
  exit 2
fi
if [[ "$(uname -s)" != Darwin ]]; then
  echo "This command requires macOS." >&2
  exit 2
fi

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$repo_root/scripts/macos/distribution.sh"
github_repo="${LIBZORA_GITHUB_REPOSITORY:-kingstacker/Libzora}"
work_root="$(mktemp -d)"
artifact_cache="$HOME/Library/Caches/Libzora/macOS Actions/$run_id"
mkdir -p "$artifact_cache"
mounted_image=""
staged_output=""
output_lock=""
notary_pids=()
cleanup() {
  local pid
  for pid in ${notary_pids[@]+"${notary_pids[@]}"}; do
    kill "$pid" 2>/dev/null || true
  done
  if [[ -n "$mounted_image" ]]; then
    hdiutil detach -quiet "$mounted_image" || return
  fi
  if [[ -n "$staged_output" ]]; then
    rm -rf "$staged_output"
  fi
  if [[ -n "$output_lock" ]]; then
    rmdir "$output_lock"
  fi
  rm -rf "$work_root"
}
trap cleanup EXIT

gh api "repos/$github_repo/actions/runs/$run_id" > "$work_root/run.json"
gh api "repos/$github_repo/actions/runs/$run_id/artifacts?per_page=100" > "$work_root/artifacts.json"
python3 -I "$repo_root/scripts/macos/actions-build.py" list "$work_root/run.json" "$work_root/artifacts.json" \
  "$github_repo" "${LIBZORA_EXPECTED_COMMIT:-}" > "$work_root/selected"
{
  read -r commit
  read -r version
  read -r arm_artifact arm_digest
  read -r intel_artifact intel_digest
} < "$work_root/selected"
printf 'GitHub Actions run %s, commit %s, version %s\n' "$run_id" "$commit" "$version"

notary_key_path=""
notary_profile="${APPLE_NOTARY_PROFILE:-libzora-notary}"
signing_assets="$HOME/Library/Application Support/Libzora/macOS Signing"
icloud_profile="${APPLE_ICLOUD_PROVISIONING_PROFILE:-$signing_assets/Libzora_DeveloperID.provisionprofile}"
sign_keychain_args=()
if [[ "$check_only" == 0 ]]; then
  identities=(find-identity -v -p codesigning)
  if [[ -n "${APPLE_SIGNING_KEYCHAIN:-}" ]]; then
    identities+=("$APPLE_SIGNING_KEYCHAIN")
    sign_keychain_args=(--keychain "$APPLE_SIGNING_KEYCHAIN")
  fi
  security "${identities[@]}" | python3 -I "$repo_root/scripts/macos/actions-build.py" identity \
    "${APPLE_SIGNING_IDENTITY:-}" > "$work_root/identity"
  read -r signing_identity signing_name < "$work_root/identity"
  sign_args=(--force --options runtime --timestamp ${sign_keychain_args[@]+"${sign_keychain_args[@]}"})
  xcrun notarytool history --keychain-profile "$notary_profile" --output-format json > /dev/null
  if [[ -n "${APPLE_ICLOUD_PROVISIONING_PROFILE:-}" || "${APPLE_REQUIRE_ICLOUD:-0}" == 1 ]] && [[ ! -f "$icloud_profile" ]]; then
    echo "The requested macOS iCloud provisioning profile is missing." >&2
    exit 2
  fi

  output_path="${2:-$repo_root/artifacts/macos-signed/$version}"
  mkdir -p "$(dirname "$output_path")"
  output_parent="$(cd "$(dirname "$output_path")" && pwd)"
  output_path="$output_parent/$(basename "$output_path")"
  if [[ -e "$output_path" ]]; then
    echo "Output already exists: $output_path. Choose a new output directory." >&2
    exit 2
  fi
  mkdir "$output_path.lock"
  output_lock="$output_path.lock"
  staged_output="$(mktemp -d "$output_parent/.libzora-signing.XXXXXX")"
fi

LIBZORA_DMG_STYLE=1

prepare_signed_dmg() {
  local rid="$1" artifact_id="$2" digest="$3"
  local bundle_dir="$work_root/$rid"
  local filename="Libzora-$version-$rid.dmg"
  local installer_root="$bundle_dir/ .app"
  local app_root="$installer_root/Contents/Helpers/Libzora.app"
  local widget_root="$app_root/Contents/PlugIns/LibzoraWidgets.appex"
  local widget_plist="$widget_root/Info.plist"
  local mountpoint="$bundle_dir/input"
  local cached_archive="$artifact_cache/$artifact_id-${digest#sha256:}.zip"
  local archive="$bundle_dir/artifact.zip"
  local expected_arch="arm64"
  [[ "$rid" != osx-x64 ]] || expected_arch="x86_64"
  mkdir -p "$mountpoint"
  if [[ -f "$cached_archive" ]] && python3 -I "$repo_root/scripts/macos/actions-build.py" extract \
    "$cached_archive" "$digest" "$bundle_dir/$filename"; then
    printf 'Reusing verified Actions archive for %s\n' "$filename"
  else
    rm -f "$bundle_dir/$filename"
    printf 'Downloading %s from Actions\n' "$filename"
    gh api "repos/$github_repo/actions/artifacts/$artifact_id/zip" > "$archive"
    python3 -I "$repo_root/scripts/macos/actions-build.py" extract "$archive" "$digest" "$bundle_dir/$filename"
    mv "$archive" "$cached_archive"
  fi
  hdiutil attach -quiet -readonly -nobrowse -noautoopen -mountpoint "$mountpoint" "$bundle_dir/$filename"
  mounted_image="$mountpoint"
  python3 -I "$repo_root/scripts/macos/actions-build.py" check "$mountpoint/ .app" "$version" "$expected_arch"
  codesign --verify --deep --strict "$mountpoint/ .app"
  if [[ "$check_only" == 0 ]]; then
    ditto "$mountpoint/ .app" "$installer_root"
  fi
  hdiutil detach -quiet "$mountpoint"
  mounted_image=""
  if [[ "$check_only" == 1 ]]; then
    printf 'Verified original %s\n' "$filename"
    return
  fi

  local account_mode
  account_mode="$(plutil -extract LibzoraAccountDeployment raw "$app_root/Contents/Info.plist")"
  if [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    [[ "$account_mode" == production ]] || { echo "Not a production artifact." >&2; exit 2; }
  else
    [[ "$account_mode" == full-beta ]] || { echo "Not a Beta artifact." >&2; exit 2; }
    python3 -I "$repo_root/scripts/prepare-private-beta.py" check
  fi
  local widget_app_group
  if [[ -d "$widget_root/Contents" ]]; then
    widget_plist="$widget_root/Contents/Info.plist"
  fi
  if plutil -extract LibzoraWidgetAppGroup raw "$widget_plist" >/dev/null 2>&1; then
    widget_app_group="$(python3 -I "$repo_root/scripts/prepare-macos-icloud-signing.py" \
      --print-widget-app-group --signing-identity "$signing_name")"
    plutil -replace LibzoraWidgetAppGroup -string "$widget_app_group" "$widget_plist"
    plutil -replace LibzoraWidgetAppGroup -string "$widget_app_group" "$app_root/Contents/Info.plist"
    # The managed host reads this metadata with its XML plist parser.
    plutil -convert xml1 "$app_root/Contents/Info.plist"
  else
    widget_app_group="group.com.kingstacker.libzora"
    printf 'Preserving the legacy widget group compiled into %s.\n' "$filename"
  fi

  local runtime_entitlements_file="$bundle_dir/Libzora.runtime.entitlements"
  local entitlements_file="$bundle_dir/Libzora.app.entitlements"
  local widget_entitlements_file="$bundle_dir/LibzoraWidgets.entitlements"
  local profile_args=()
  if [[ -f "$icloud_profile" ]]; then
    security cms -D -i "$icloud_profile" > "$bundle_dir/icloud.plist"
    profile_args=(--profile "$bundle_dir/icloud.plist")
    cp "$icloud_profile" "$app_root/Contents/embedded.provisionprofile"
  else
    printf 'No local iCloud profile: this package has no iCloud authorization.\n'
  fi
  local widget_profile="${APPLE_WIDGET_PROVISIONING_PROFILE:-}"
  if [[ "$widget_app_group" == group.* && -z "$widget_profile" ]]; then
    widget_profile="$signing_assets/Libzora_Widgets_DeveloperID.provisionprofile"
  fi
  if [[ -n "$widget_profile" ]]; then
    security cms -D -i "$widget_profile" > "$bundle_dir/widget-profile.plist"
    profile_args+=(--widget-profile "$bundle_dir/widget-profile.plist")
    cp "$widget_profile" "$(dirname "$widget_plist")/embedded.provisionprofile"
  fi
  python3 -I "$repo_root/scripts/prepare-macos-icloud-signing.py" \
    --account-mode "$account_mode" --base "$repo_root/scripts/macos/Libzora.entitlements" ${profile_args[@]+"${profile_args[@]}"} \
    --runtime-output "$runtime_entitlements_file" --app-output "$entitlements_file" \
    --widget-base "$repo_root/src/Libzora.Widgets/LibzoraWidgets.macOS.entitlements" \
    --widget-output "$widget_entitlements_file" --widget-app-group "$widget_app_group"
  sign_macos_app "$app_root"
  sign_macos_installer "$installer_root"
  create_dmg "$staged_output/$filename" "$installer_root"
  sign_macos_dmg "$staged_output/$filename"
}

prepare_signed_dmg osx-arm64 "$arm_artifact" "$arm_digest"
prepare_signed_dmg osx-x64 "$intel_artifact" "$intel_digest"
if [[ "$check_only" == 0 ]]; then
  arm_dmg="$staged_output/Libzora-$version-osx-arm64.dmg"
  intel_dmg="$staged_output/Libzora-$version-osx-x64.dmg"
  submit_macos_notarization "$arm_dmg" "$work_root/notary-osx-arm64.id"
  submit_macos_notarization "$intel_dmg" "$work_root/notary-osx-x64.id"
  IFS= read -r arm_submission_id < "$work_root/notary-osx-arm64.id"
  IFS= read -r intel_submission_id < "$work_root/notary-osx-x64.id"

  wait_and_staple_macos_notarization "$arm_dmg" "$arm_submission_id" &
  arm_pid=$!
  notary_pids+=("$arm_pid")
  wait_and_staple_macos_notarization "$intel_dmg" "$intel_submission_id" &
  intel_pid=$!
  notary_pids+=("$intel_pid")

  notary_failed=0
  wait "$arm_pid" || notary_failed=1
  wait "$intel_pid" || notary_failed=1
  notary_pids=()
  if (( notary_failed != 0 )); then
    exit 1
  fi

  spctl --assess --type open --context context:primary-signature --verbose "$arm_dmg"
  spctl --assess --type open --context context:primary-signature --verbose "$intel_dmg"
  (
    cd "$staged_output"
    shasum -a 256 ./Libzora-*.dmg | sed 's/  \.\//  /' > SHA256SUMS.txt
    shasum -a 256 -c SHA256SUMS.txt
  )
  mv "$staged_output" "$output_path"
  staged_output=""
  printf 'Signed and notarized DMGs: %s\n' "$output_path"
fi
