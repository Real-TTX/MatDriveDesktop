#!/bin/bash
# The signed macOS release of MatDrive (docs/DESIGN.md, "macOS: File Provider"). Runs ON the Mac (mac-mini), not in CI: it needs Xcode, the team's
# App Store Connect API key and the Developer ID identity in the build keychain.
#
#   scripts/release-macos.sh [options] <MatDrive build> [<MatDrive build> …]
#
# A build is what scripts/package-macos.sh made of one `dotnet publish` (osx-arm64 or osx-x64): MatDrive.app, MatDrive-macOS-<arch>.zip or
# MatDrive-macOS-<arch>.dmg. The architecture is read from the app's main binary (a universal app gives both names). For each build the script
#   1. builds the File Provider extension and matdrive-fpctl from macos/ (Release, universal) – once,
#   2. puts MatDriveFileProvider.appex into Contents/PlugIns/ and matdrive-fpctl into Contents/MacOS/,
#   3. signs inside out with Developer ID Application, hardened runtime and the entitlements (the .NET binary: JIT; all: the app group),
#   4. notarizes and staples the app, then makes MatDrive-macOS-<arch>.zip (the update package) and MatDrive-macOS-<arch>.dmg (signed,
#      notarized, stapled) in --out,
#   5. with --upload <tag>: `gh release upload <tag> … --clobber` (needs gh on the Mac; else upload the files from --out yourself).
#
# Options:
#   --out <dir>        where the zip/dmg files go (default: release-macos/ in the repo)
#   --adhoc            sign ad hoc and skip notarization (a local test build; the File Provider still needs the person to enable it)
#   --no-notarize      sign with Developer ID but do not notarize
#   --upload <tag>     upload the files to that GitHub release (repo: --repo, default Real-TTX/MatDriveDesktop)
#   --repo <owner/name>
#
# Needs once: ~/.appstoreconnect/matmobile.env (TEAM_ID, ASC_ISSUER_ID, ASC_KEY_ID), the key in ~/.appstoreconnect/private_keys/AuthKey_<id>.p8, the
# build keychain ~/Library/Keychains/matmobile-build.keychain-db with its password in ~/.appstoreconnect/keychain-password (as MatMobile's testflight.sh).
# When the keychain has no "Developer ID Application" identity, the script makes one through the API (a key + CSR made here; the certificate
# from Apple, or – Apple gives Developer ID only to the Account Holder – a CSR the Account Holder uploads once; see ensure_developer_id).
# Exit code 3: Developer ID is missing (what to do is printed). Secrets are never printed.
set -euo pipefail
export PATH="$HOME/bin:/opt/homebrew/bin:/usr/local/bin:$PATH"
root="$(cd "$(dirname "$0")/.." && pwd)"
asc=~/.appstoreconnect
out="$root/release-macos"
adhoc=0
notarize=1
upload_tag=""
repo="Real-TTX/MatDriveDesktop"
inputs=()

while [ $# -gt 0 ]; do
  case "$1" in
    --out) out="$2"; shift 2 ;;
    --adhoc) adhoc=1; notarize=0; shift ;;
    --no-notarize) notarize=0; shift ;;
    --upload) upload_tag="$2"; shift 2 ;;
    --repo) repo="$2"; shift 2 ;;
    -h|--help) sed -n '2,30p' "$0"; exit 0 ;;
    -*) echo "unknown option $1" >&2; exit 2 ;;
    *) inputs+=("$1"); shift ;;
  esac
done
[ ${#inputs[@]} -gt 0 ] || { echo "usage: scripts/release-macos.sh [--adhoc] [--out dir] [--upload tag] <MatDrive.app|.zip|.dmg> …" >&2; exit 2; }
command -v xcodegen >/dev/null || { echo "xcodegen is missing (~/bin/xcodegen)" >&2; exit 1; }

mkdir -p "$out"
out="$(cd "$out" && pwd)"
work="$(mktemp -d)"
log="$work/logs"
mkdir -p "$log"
echo "work folder: $work"

# ---- the team key ----
# shellcheck disable=SC1091
source "$asc/matmobile.env"
: "${TEAM_ID:?TEAM_ID is missing in $asc/matmobile.env}" "${ASC_ISSUER_ID:?ASC_ISSUER_ID is missing}" "${ASC_KEY_ID:?ASC_KEY_ID is missing}"
key="$asc/private_keys/AuthKey_$ASC_KEY_ID.p8"
[ -f "$key" ] || { echo "missing $key" >&2; exit 1; }
group="$TEAM_ID.info.schmoldt.matdrive"

# ---- the build keychain (over SSH the login keychain is locked): first in the search list while this runs, the old list comes back at the end ----
kc=~/Library/Keychains/matmobile-build.keychain-db
old_list=()
restore_keychains() {
  if [ ${#old_list[@]} -gt 0 ]; then security list-keychains -d user -s "${old_list[@]}"; fi
  # Xcode registers what it builds with LaunchServices: copies of the extension in the work folder must not win over the installed MatDrive
  local lsregister=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister bundle
  while IFS= read -r -d '' bundle; do
    pluginkit -r "$bundle/Contents/PlugIns/MatDriveFileProvider.appex" 2>/dev/null || true
    "$lsregister" -u "$bundle" 2>/dev/null || true
  done < <(find "$work" -name MatDrive.app -type d -prune -print0 2>/dev/null)
}
use_keychain() {
  local line
  [ -s "$asc/keychain-password" ] || { echo "missing $asc/keychain-password" >&2; exit 1; }
  kc_pw=$(cat "$asc/keychain-password")
  [ -f "$kc" ] || security create-keychain -p "$kc_pw" "$kc"
  security unlock-keychain -p "$kc_pw" "$kc"
  security set-keychain-settings -lut 7200 "$kc"
  while read -r line; do
    line=$(echo "$line" | sed -E 's/^ *"(.*)"$/\1/')
    [ "$line" = "$kc" ] || old_list+=("$line")
  done < <(security list-keychains -d user)
  trap 'status=$?; restore_keychains; if [ $status = 0 ]; then rm -rf "$work"; else echo "logs: $log" >&2; fi' EXIT
  security list-keychains -d user -s "$kc" "${old_list[@]}"
}

developer_id() {
  security find-identity -v -p codesigning "$kc" | sed -nE 's/^ *[0-9]+\) ([0-9A-F]{40}) "Developer ID Application: .*"$/\1/p' | head -1
}

# The Developer ID Application certificate. Its private key is made here and never leaves this Mac (~/.appstoreconnect/developer-id/key.pem until the
# certificate is in the keychain). Apple gives the certificate only to the team's Account Holder: a team API key gets 403 ("This operation can only be
# performed by the Account Holder") and no cloud-managed Developer ID signing. So: the API is tried; when it refuses, the Account Holder uploads the
# CSR at developer.apple.com and puts the .cer next to it, and the next run imports it.
devid="$asc/developer-id"

import_developer_id() { # import_developer_id <der certificate>
  openssl x509 -inform der -in "$1" -out "$devid/cert.pem"
  security import "$devid/key.pem" -k "$kc" -t priv -f openssl -T /usr/bin/codesign -T /usr/bin/security >/dev/null
  security import "$1" -k "$kc" >/dev/null
  security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$kc_pw" "$kc" >/dev/null 2>&1 || true
  # a backup of key + certificate, protected with the keychain's password
  (umask 077; openssl pkcs12 -export -inkey "$devid/key.pem" -in "$devid/cert.pem" -passout file:"$asc/keychain-password" -out "$asc/developer-id.p12")
  rm -f "$devid/key.pem" "$devid/cert.pem"
  mv "$1" "$1.imported"
}

ensure_developer_id() {
  local cer csr type body response
  identity=$(developer_id)
  [ -n "$identity" ] && return 0
  mkdir -p "$devid"; chmod 700 "$devid"
  if [ ! -f "$devid/key.pem" ]; then
    (umask 077; openssl req -new -newkey rsa:2048 -nodes -keyout "$devid/key.pem" -out "$devid/MatDrive-DeveloperID.certSigningRequest" \
      -subj "/CN=MatDrive Developer ID/C=DE" 2>/dev/null)
  fi
  cer=$(ls "$devid"/*.cer 2>/dev/null | head -1 || true)
  if [ -z "$cer" ]; then
    echo "no Developer ID Application identity in the build keychain: asking App Store Connect for one"
    csr=$(grep -v -- '-----' "$devid/MatDrive-DeveloperID.certSigningRequest" | tr -d '\n')
    for type in DEVELOPER_ID_APPLICATION_G2 DEVELOPER_ID_APPLICATION; do
      body="$work/certificate.json"
      printf '{"data":{"type":"certificates","attributes":{"certificateType":"%s","csrContent":"%s"}}}' "$type" "$csr" > "$body"
      if response=$(swift "$root/macos/tools/asc.swift" POST /v1/certificates "$body" 2>"$log/asc.err"); then
        echo "$response" | plutil -extract data.attributes.certificateContent raw -o - - | base64 -D > "$devid/developer-id.cer"
        cer="$devid/developer-id.cer"
        break
      fi
      echo "App Store Connect refused $type: $(echo "$response" | plutil -extract errors.0.detail raw -o - - 2>/dev/null || cat "$log/asc.err")" >&2
    done
  fi
  if [ -z "$cer" ]; then
    cat >&2 <<TEXT

Developer ID needs the Account Holder once (a team API key may not make the certificate):
  1. developer.apple.com → Certificates → + → "Developer ID Application" (G2 Sub-CA) → upload
     $devid/MatDrive-DeveloperID.certSigningRequest  (made on this Mac; the private key stays here)
  2. download the certificate and copy it to this Mac as $devid/developer-id.cer
  3. run this script again: it imports the certificate into the build keychain and signs.
Until then: --adhoc builds an ad-hoc signed release (no notarization; Gatekeeper asks, the File Provider must be enabled by hand).
TEXT
    exit 3
  fi
  import_developer_id "$cer"
  identity=$(developer_id)
  [ -n "$identity" ] || { echo "the certificate $cer did not become a valid identity (security find-identity -v -p codesigning $kc)" >&2; exit 1; }
}

# ---- 1. the extension and the helper (Release, universal) ----
build_extension() {
  local version=$1 build=$2
  cd "$root/macos"
  xcodegen generate --quiet
  if ! xcodebuild -project MatDriveMac.xcodeproj -scheme MatDriveHost -configuration Release -derivedDataPath "$work/dd" \
       -archivePath "$work/MatDriveHost.xcarchive" archive ARCHS="arm64 x86_64" ONLY_ACTIVE_ARCH=NO DEVELOPMENT_TEAM="$TEAM_ID" \
       MARKETING_VERSION="$version" CURRENT_PROJECT_VERSION="$build" > "$log/xcodebuild.log" 2>&1; then
    grep -E 'error:' "$log/xcodebuild.log" | sort -u | head -20 >&2
    echo "xcodebuild failed: $log/xcodebuild.log" >&2; exit 1
  fi
  cd "$root"
  host="$work/MatDriveHost.xcarchive/Products/Applications/MatDrive.app"
  appex="$host/Contents/PlugIns/MatDriveFileProvider.appex"
  fpctl="$host/Contents/MacOS/matdrive-fpctl"
  # the entitlements Xcode signed them with (the app group expanded), for signing them again
  codesign -d --entitlements - --xml "$appex" > "$work/extension.entitlements" 2>/dev/null
  codesign -d --entitlements - --xml "$fpctl" > "$work/fpctl.entitlements" 2>/dev/null
  grep -q "$group" "$work/extension.entitlements" || { echo "the extension is not signed with the app group $group" >&2; exit 1; }
}

# The .NET app: JIT and memory the runtime writes code into, the app group for account.json.
cat > "$work/app.entitlements" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>com.apple.security.cs.allow-jit</key>
  <true/>
  <key>com.apple.security.cs.allow-unsigned-executable-memory</key>
  <true/>
  <key>com.apple.security.cs.disable-library-validation</key>
  <true/>
  <key>com.apple.security.application-groups</key>
  <array>
    <string>$group</string>
  </array>
</dict>
</plist>
PLIST

sign() { # sign <path> [entitlements] [identifier]
  local args=(--force --options runtime --sign "$identity")
  if [ "$adhoc" = 1 ]; then args+=(--timestamp=none); else args+=(--timestamp); fi
  [ -n "${2:-}" ] && args+=(--entitlements "$2")
  [ -n "${3:-}" ] && args+=(--identifier "$3")
  codesign "${args[@]}" "$1"
}

sign_all() { # sign_all <path> … – no entitlements, no identifier of their own
  local args=(--force --options runtime --sign "$identity")
  if [ "$adhoc" = 1 ]; then args+=(--timestamp=none); else args+=(--timestamp); fi
  codesign "${args[@]}" "$@" 2>&1 | grep -v ': replacing existing signature$' >&2 || true
  codesign --verify "$1"
}

notarize() { # notarize <zip|dmg>
  local file=$1 result id status
  result=$(xcrun notarytool submit "$file" --key "$key" --key-id "$ASC_KEY_ID" --issuer "$ASC_ISSUER_ID" --wait --output-format plist 2>"$log/notary.err") || true
  id=$(echo "$result" | plutil -extract id raw -o - - 2>/dev/null || true)
  status=$(echo "$result" | plutil -extract status raw -o - - 2>/dev/null || true)
  if [ "$status" != "Accepted" ]; then
    echo "notarization of $(basename "$file") failed (${status:-no answer}): $(cat "$log/notary.err")" >&2
    [ -n "$id" ] && xcrun notarytool log "$id" --key "$key" --key-id "$ASC_KEY_ID" --issuer "$ASC_ISSUER_ID" >&2 || true
    exit 1
  fi
  echo "notarized $(basename "$file") ($id)"
}

# ---- 2.–4. one build of the .NET app ----
release_one() {
  local input=$1 n=$2 dir="$work/app$2" app exe archs arch names version build
  mkdir -p "$dir"
  case "$input" in
    *.app) ditto "$input" "$dir/MatDrive.app" ;;
    *.zip) ditto -x -k "$input" "$dir" ;;
    *.dmg)
      local mnt="$work/mnt$n"; mkdir -p "$mnt"
      hdiutil attach -nobrowse -readonly -mountpoint "$mnt" "$input" >/dev/null
      ditto "$mnt/MatDrive.app" "$dir/MatDrive.app"
      hdiutil detach "$mnt" >/dev/null ;;
    *) echo "not an app, zip or dmg: $input" >&2; exit 2 ;;
  esac
  app="$dir/MatDrive.app"
  [ -d "$app" ] || { echo "no MatDrive.app in $input" >&2; exit 1; }
  [ "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$app/Contents/Info.plist")" = "info.schmoldt.matdrive.desktop" ] \
    || { echo "$input: CFBundleIdentifier must be info.schmoldt.matdrive.desktop (the extension's id starts with it)" >&2; exit 1; }
  exe="$app/Contents/MacOS/$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$app/Contents/Info.plist")"
  archs=$(lipo -archs "$exe")
  version=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$app/Contents/Info.plist")
  build=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleVersion' "$app/Contents/Info.plist")
  [ -n "${host:-}" ] || build_extension "$version" "$build"
  echo "MatDrive $version ($build), $archs: $input"

  # embed; the File Provider needs macOS 13 (Ventura)
  rm -rf "$app/Contents/PlugIns/MatDriveFileProvider.appex"
  mkdir -p "$app/Contents/PlugIns"
  ditto "$appex" "$app/Contents/PlugIns/MatDriveFileProvider.appex"
  ditto "$fpctl" "$app/Contents/MacOS/matdrive-fpctl"
  local plist="$app/Contents/Info.plist"
  /usr/libexec/PlistBuddy -c 'Set :LSMinimumSystemVersion 13.0' "$plist" 2>/dev/null \
    || /usr/libexec/PlistBuddy -c 'Add :LSMinimumSystemVersion string 13.0' "$plist"
  # a server in the local network (a NAS) needs the person's consent; macOS asks with the app's text
  /usr/libexec/PlistBuddy -c 'Print :NSLocalNetworkUsageDescription' "$plist" >/dev/null 2>&1 \
    || /usr/libexec/PlistBuddy -c 'Add :NSLocalNetworkUsageDescription string MatDrive verbindet sich mit deinem MatDrive- oder MatCloud-Server, auch wenn er in deinem Netzwerk steht.' "$plist"
  # matdrive://share?id=… – Finder's actions of the extension reach the app this way (FinderActions.swift); a bundle of an older package-macos.sh lacks it
  if ! /usr/libexec/PlistBuddy -c 'Print :CFBundleURLTypes:0:CFBundleURLSchemes:0' "$plist" >/dev/null 2>&1; then
    /usr/libexec/PlistBuddy -c 'Add :CFBundleURLTypes array' \
      -c 'Add :CFBundleURLTypes:0 dict' \
      -c 'Add :CFBundleURLTypes:0:CFBundleURLName string info.schmoldt.matdrive.desktop' \
      -c 'Add :CFBundleURLTypes:0:CFBundleURLSchemes array' \
      -c 'Add :CFBundleURLTypes:0:CFBundleURLSchemes:0 string matdrive' "$plist"
  fi

  # inside out: the extension, the helper, every other file of the .NET publish, then the app with the main binary
  xattr -cr "$app"
  sign "$app/Contents/PlugIns/MatDriveFileProvider.appex" "$work/extension.entitlements"
  sign "$app/Contents/MacOS/matdrive-fpctl" "$work/fpctl.entitlements" info.schmoldt.matdrive.desktop.fpctl
  local plain=()
  while IFS= read -r -d '' file; do
    [ "$file" = "$exe" ] && continue
    case "$file" in "$app/Contents/MacOS/matdrive-fpctl"|"$app/Contents/PlugIns/"*) continue ;; esac
    # Mach-O anywhere; and every file in Contents/MacOS, where the .NET publish puts its DLLs and JSON too: codesign treats that folder as code and
    # signs a file that is not Mach-O in its extended attributes (ditto, zip from ditto and the dmg keep them)
    case "$file" in
      "$app/Contents/MacOS/"*) plain+=("$file") ;;
      *) if file -b "$file" | grep -q "Mach-O"; then plain+=("$file"); fi ;;
    esac
  done < <(find "$app/Contents" -type f -print0)
  # one codesign call for all of them (hundreds of files: one timestamp round trip each otherwise)
  [ ${#plain[@]} -gt 0 ] && sign_all "${plain[@]}"
  sign "$app" "$work/app.entitlements"
  codesign --verify --deep --strict "$app"

  if [ "$notarize" = 1 ]; then
    ditto -c -k --keepParent "$app" "$dir/notarize.zip"
    notarize "$dir/notarize.zip"
    xcrun stapler staple -q "$app"
    spctl --assess --type execute "$app" && echo "Gatekeeper accepts MatDrive.app"
  fi

  names=()
  for arch in $archs; do
    case "$arch" in arm64) names+=(arm64) ;; x86_64) names+=(x64) ;; esac
  done
  for arch in "${names[@]}"; do
    ditto -c -k --keepParent "$app" "$out/MatDrive-macOS-$arch.zip"
    local dmg_root="$dir/dmg" dmg="$out/MatDrive-macOS-$arch.dmg"
    rm -rf "$dmg_root"; mkdir -p "$dmg_root"
    ditto "$app" "$dmg_root/MatDrive.app"
    ln -s /Applications "$dmg_root/Programme"
    rm -f "$dmg"
    for attempt in 1 2 3 4 5; do
      hdiutil create -volname "MatDrive" -srcfolder "$dmg_root" -ov -format UDZO "$dmg" >/dev/null && break
      [ "$attempt" = 5 ] && { echo "hdiutil create failed five times" >&2; exit 1; }
      sleep $((attempt * 5))
    done
    sign "$dmg"
    if [ "$notarize" = 1 ]; then
      notarize "$dmg"
      xcrun stapler staple -q "$dmg"
    fi
    files+=("$out/MatDrive-macOS-$arch.zip" "$dmg")
  done
}

use_keychain
if [ "$adhoc" = 1 ]; then
  identity="-"
else
  ensure_developer_id
  echo "signing with $(security find-identity -v -p codesigning "$kc" | grep "$identity" | sed -E 's/.*"(.*)"/\1/')"
fi

files=()
n=0
for input in "${inputs[@]}"; do
  n=$((n + 1))
  release_one "$input" "$n"
done
ls -l "${files[@]}"

if [ -n "$upload_tag" ]; then
  if command -v gh >/dev/null; then
    gh release upload "$upload_tag" "${files[@]}" --clobber -R "$repo"
    echo "uploaded to $repo, release $upload_tag"
  else
    echo "gh is not installed on this Mac: upload ${files[*]} to $repo release $upload_tag from another computer" >&2
  fi
fi
