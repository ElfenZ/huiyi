#!/bin/bash
# Wraps a build folder of src/HuiYi.Mac into HuiYi.app and signs it (scripts/mac-app.sh, development):
#   scripts/mac-bundle.sh <build dir> <HuiYi.app> <version> <icon tool dir> [dotnet root]
# Or only writes the bundle's Info.plist and HuiYi.icns into a folder, for Velopack to build the
# release's app from (scripts/package-mac.sh):
#   scripts/mac-bundle.sh --meta <folder> <version> <icon tool dir>
# <icon tool dir>: a framework-dependent build that draws the icon (`dotnet HuiYi.dll --export-iconset`).
# [dotnet root]: for a development build, which carries no .NET of its own; leave it out for a
# self-contained publish. Signed with HUIYI_SIGN_IDENTITY, else "HuiYi Release" or "HuiYi Dev" when
# the keychain has it, else ad hoc.
set -euo pipefail
meta=""
if [[ "$1" == "--meta" ]]; then
  meta="$2"; version="$3"; icon_tool="$4"; dotnet_root=""
  mkdir -p "$meta"
  plist="$meta/Info.plist"; icns="$meta/HuiYi.icns"
else
  src="$1"; app="$2"; version="$3"; icon_tool="$4"; dotnet_root="${5:-}"
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
  rsync -a --delete "$src/" "$app/Contents/MacOS/"
  plist="$app/Contents/Info.plist"; icns="$app/Contents/Resources/HuiYi.icns"
fi

# The app icon, drawn by the app itself (Icons.Mark).
icons_cs="$(cd "$(dirname "$0")/.." && pwd)/src/HuiYi.Mac/Icons.cs"
if [[ ! -f "$icns" || "$icons_cs" -nt "$icns" ]]; then
  set="$(mktemp -d)/HuiYi.iconset"
  dotnet "$icon_tool/HuiYi.dll" --export-iconset "$set" >/dev/null
  iconutil -c icns -o "$icns" "$set"
fi

# A development build finds .NET through LSEnvironment, however it is started (a script, Finder,
# the login items, the system reopening it after a permission change).
env_entry=""
[[ -n "$dotnet_root" ]] && env_entry="<key>LSEnvironment</key><dict><key>DOTNET_ROOT</key><string>$dotnet_root</string></dict>"

cat > "$plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>io.github.lingyichen.huiyi</string>
  <key>CFBundleName</key><string>会译</string>
  <key>CFBundleDisplayName</key><string>会译</string>
  <key>CFBundleExecutable</key><string>HuiYi</string>
  <key>CFBundleIconFile</key><string>HuiYi</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>14.2</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
  <key>NSHighResolutionCapable</key><true/>
  $env_entry
  <key>NSAudioCaptureUsageDescription</key><string>会译收听会议软件和视频里对方的声音，实时生成字幕和纪要。声音在本机识别，不会上传录音。</string>
  <key>NSMicrophoneUsageDescription</key><string>会译收听你和会议室里的人说话，实时生成字幕和纪要。声音在本机识别，不会上传录音。</string>
</dict></plist>
PLIST
[[ -n "$meta" ]] && exit 0

# A fixed signature: macOS keeps the app's permissions (microphone, system audio, input monitoring,
# screen recording) for as long as the certificate stays the same, from build to build and version
# to version. Ad hoc changes with every build and is asked again.
identity="${HUIYI_SIGN_IDENTITY:-}"
# The release certificate first when this Mac has it: the development copy and an installed release
# then share one set of permissions (macOS keys them to the bundle ID and the signature; with two
# certificates each copy's grant shows as on in System Settings but refuses the other).
if [[ -z "$identity" ]]; then
  for name in "HuiYi Release" "HuiYi Dev"; do
    if security find-certificate -c "$name" >/dev/null 2>&1; then identity="$name"; break; fi
  done
fi
keychain_args=()
[[ -n "${HUIYI_SIGN_KEYCHAIN:-}" ]] && keychain_args=(--keychain "$HUIYI_SIGN_KEYCHAIN")
codesign --force --deep "${keychain_args[@]+"${keychain_args[@]}"}" --sign "${identity:--}" "$app"
codesign --verify --deep "$app"
echo "signed $app (${identity:-ad hoc})"
