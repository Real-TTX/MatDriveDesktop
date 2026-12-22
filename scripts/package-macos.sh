#!/bin/sh
# Packs a published macOS build into MatDrive.app, a zip (for the update of installed versions) and a disk image
# (for the first installation: drag MatDrive into "Programme").
#
#   scripts/package-macos.sh <publish folder> <rid: osx-arm64|osx-x64> <version> <build number> <output folder>
#
# Runs on macOS (iconutil, codesign, ditto, hdiutil). The app has a window and a menu bar icon; whether it shows in the Dock is not
# in Info.plist: "Anwendung ins Tray minimieren" decides at run time (TrayBehavior).
# This is the UNSIGNED FALLBACK of CI: signed ad hoc (needed on Apple Silicon; Gatekeeper asks once – right click > Öffnen), without the File
# Provider extension, so it syncs the plain folder ~/MatDrive with the engine of Windows' full-sync mode. The signed and notarized release with the
# File Provider (macos/, MatDriveFileProvider.appex, matdrive-fpctl) is built on mac-mini by scripts/release-macos.sh (docs/DESIGN.md "macOS: File Provider").
set -eu

publish="$1"
rid="$2"
version="$3"
build="$4"
out="$5"

root="$(cd "$(dirname "$0")/.." && pwd)"
arch="${rid#osx-}"
major=$(sed -n 's:.*<MatDriveMajor>\(.*\)</MatDriveMajor>.*:\1:p' "$root/Directory.Build.props")
minor=$(sed -n 's:.*<MatDriveMinor>\(.*\)</MatDriveMinor>.*:\1:p' "$root/Directory.Build.props")
work="$(mktemp -d)"
app="$work/MatDrive.app"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$out"
cp -R "$publish/." "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/MatDrive"

# App icon from the rendered branding (tools/render-icons.js): the macOS variant keeps Apple's margin around the tile.
iconset="$work/MatDrive.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  cp "$root/branding/png/matdrive-mac-${size}.png" "$iconset/icon_${size}x${size}.png"
  double=$((size * 2))
  cp "$root/branding/png/matdrive-mac-${double}.png" "$iconset/icon_${size}x${size}@2x.png"
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/MatDrive.icns"

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key>
  <string>info.schmoldt.matdrive.desktop</string>
  <key>CFBundleName</key>
  <string>MatDrive</string>
  <key>CFBundleDisplayName</key>
  <string>MatDrive</string>
  <key>CFBundleExecutable</key>
  <string>MatDrive</string>
  <key>CFBundleIconFile</key>
  <string>MatDrive</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${major}.${minor}.${build}</string>
  <key>CFBundleVersion</key>
  <string>${build}</string>
  <key>CFBundleGetInfoString</key>
  <string>MatDrive ${version}</string>
  <key>NSHumanReadableCopyright</key>
  <string>© Matthias Schmoldt</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>LSApplicationCategoryType</key>
  <string>public.app-category.utilities</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>CFBundleDevelopmentRegion</key>
  <string>de</string>
  <key>NSLocalNetworkUsageDescription</key>
  <string>MatDrive gleicht deinen Ordner mit deinem MatDrive oder deiner MatCloud ab – auch mit einem Server in deinem Netzwerk.</string>
  <key>NSAppTransportSecurity</key>
  <dict>
    <key>NSAllowsLocalNetworking</key>
    <true/>
  </dict>
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key>
      <string>info.schmoldt.matdrive.desktop</string>
      <key>CFBundleURLSchemes</key>
      <array>
        <string>matdrive</string>
      </array>
    </dict>
  </array>
</dict>
</plist>
PLIST

# A UUID of its own, before signing: with the one of every .NET program macOS takes the app for another one and never asks for "Lokales Netzwerk" (Apple TN3179).
perl "$root/scripts/macho-uuid.pl" "$app/Contents/MacOS/MatDrive" "info.schmoldt.matdrive.desktop/$rid"

# Ad-hoc signature: Apple Silicon runs only signed code. A Developer ID signature + notarization can replace it later.
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"

# Update package (MacAppBundle unpacks it with ditto) and disk image for the first installation.
ditto -c -k --keepParent "$app" "$out/MatDrive-macOS-${arch}.zip"

dmg_root="$work/dmg"
mkdir -p "$dmg_root"
cp -R "$app" "$dmg_root/"
ln -s /Applications "$dmg_root/Programme"
# hdiutil fails now and then with "Resource busy" on the CI runners (Spotlight, a disk image of the run before): try again a few times
for attempt in 1 2 3 4 5; do
  if hdiutil create -volname "MatDrive" -srcfolder "$dmg_root" -ov -format UDZO "$out/MatDrive-macOS-${arch}.dmg" >/dev/null; then
    break
  fi
  if [ "$attempt" = 5 ]; then
    echo "hdiutil create failed five times" >&2
    exit 1
  fi
  echo "hdiutil create failed (attempt $attempt), trying again" >&2
  sleep $((attempt * 5))
done

rm -rf "$work"
ls -l "$out"
