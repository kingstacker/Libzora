#!/usr/bin/env bash
# Shared packaging steps for compiled macOS bundles. Source from a Bash release script.

sign_macos_app() {
  local app_root="$1"
  local app_macos="$app_root/Contents/MacOS"
  local binary file_type widget_appex
  local binary_args=()
  # Sign the widget extension as its own bundle with the App Group entitlement.
  # The outer app signature then seals the plugin; signing its executable again
  # in the loop below would break the nested CodeResources.
  widget_appex="$app_root/Contents/PlugIns/LibzoraWidgets.appex"
  codesign "${sign_args[@]}" \
    --entitlements "$widget_entitlements_file" \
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
      binary_args=(--force ${sign_keychain_args[@]+"${sign_keychain_args[@]}"} --sign "$signing_identity")
    fi
    codesign "${binary_args[@]}" "$binary"
  done < <(find "$app_root" -type f -print0)

  codesign "${sign_args[@]}" \
    --entitlements "$entitlements_file" \
    --sign "$signing_identity" "$app_root"
  codesign --verify --deep --strict "$app_root"
  plutil -lint "$app_root/Contents/Info.plist" >/dev/null
}

sign_macos_installer() {
  local installer_root="$1"
  local installer_macos="$installer_root/Contents/MacOS"
  local installer_helpers="$installer_root/Contents/Helpers"
  local installer_entitlements="$repo_root/scripts/macos/LibzoraInstaller.entitlements"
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

macos_notary_enabled() {
  [[ -n "${notary_key_path:-}" || -n "${notary_profile:-}" ]]
}

_macos_set_notary_options() {
  macos_notary_options_list=()
  if [[ -n "${notary_key_path:-}" ]]; then
    macos_notary_options_list=(--key "$notary_key_path" --key-id "$notary_key_id" --issuer "$notary_issuer")
  elif [[ -n "${notary_profile:-}" ]]; then
    macos_notary_options_list=(--keychain-profile "$notary_profile")
  else
    return 1
  fi
}

submit_macos_notarization() {
  local artifact="$1"
  local id_file="$2"
  if ! macos_notary_enabled; then
    : > "$id_file"
    return 0
  fi
  local macos_notary_options_list=()
  _macos_set_notary_options

  local submission="$artifact"
  if [[ -d "$artifact" ]]; then
    submission="$(mktemp -d "$work_root/notary.XXXXXX")/bundle.zip"
    ditto -c -k --keepParent "$artifact" "$submission"
  fi
  local response submission_id
  printf 'Submitting %s to Apple notarization\n' "$artifact"
  if ! response="$(xcrun notarytool submit "$submission" "${macos_notary_options_list[@]}" --output-format json)"; then
    printf '%s\n' "$response" >&2
    return 1
  fi
  submission_id="$(printf '%s' "$response" | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["id"])')"
  printf 'Apple notarization submission: %s\n' "$submission_id"
  if [[ -n "${APPLE_NOTARY_RESULTS_DIR:-}" ]]; then
    mkdir -p "$APPLE_NOTARY_RESULTS_DIR"
    printf '%s\n' "$response" > "$APPLE_NOTARY_RESULTS_DIR/$submission_id.json"
  fi
  printf '%s\n' "$submission_id" > "$id_file"
}

wait_and_staple_macos_notarization() {
  local artifact="$1"
  local submission_id="$2"
  if ! macos_notary_enabled || [[ -z "$submission_id" ]]; then
    return 0
  fi
  local macos_notary_options_list=()
  _macos_set_notary_options

  local response status
  if ! response="$(xcrun notarytool wait "$submission_id" "${macos_notary_options_list[@]}" --output-format json)"; then
    printf '%s\n' "$response" >&2
    return 1
  fi
  if [[ -n "${APPLE_NOTARY_RESULTS_DIR:-}" ]]; then
    mkdir -p "$APPLE_NOTARY_RESULTS_DIR"
    printf '%s\n' "$response" > "$APPLE_NOTARY_RESULTS_DIR/$submission_id.json"
  fi
  status="$(printf '%s' "$response" | python3 -I -c 'import json,sys; print(json.load(sys.stdin)["status"])')"
  printf 'Apple notarization for %s: %s (%s)\n' "$artifact" "$status" "$submission_id"
  if [[ "$status" != "Accepted" ]]; then
    xcrun notarytool log "$submission_id" "${macos_notary_options_list[@]}" >&2 || true
    return 1
  fi
  xcrun stapler staple "$artifact"
  xcrun stapler validate "$artifact"
}

notarize_macos_artifact() {
  local artifact="$1"
  macos_notary_enabled || return 0
  local id_file submission_id
  id_file="$(mktemp "$work_root/notary-id.XXXXXX")"
  submit_macos_notarization "$artifact" "$id_file"
  IFS= read -r submission_id < "$id_file"
  rm -f "$id_file"
  wait_and_staple_macos_notarization "$artifact" "$submission_id"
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

sign_macos_dmg() {
  local dmg_path="$1"
  if [[ "$signing_identity" != "-" ]]; then
    codesign --force --timestamp ${sign_keychain_args[@]+"${sign_keychain_args[@]}"} --sign "$signing_identity" "$dmg_path"
    codesign --verify --strict "$dmg_path"
  fi
}

sign_and_notarize_macos_dmg() {
  local dmg_path="$1"
  sign_macos_dmg "$dmg_path"
  notarize_macos_artifact "$dmg_path"
}
