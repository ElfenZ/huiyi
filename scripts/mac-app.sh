#!/bin/bash
# Builds 会译 for macOS as an app bundle and starts it: artifacts/mac-app/HuiYi.app.
# Permissions (System Audio Recording, Microphone) need a bundle: macOS asks in the app's name and
# remembers the answer for its signature. Arguments go to the app:
#   scripts/mac-app.sh                       # build and start
#   scripts/mac-app.sh --show setup          # open the first-run setup
#   scripts/mac-app.sh --show settings       # open the settings
#   scripts/mac-app.sh --feed talk.m4a       # listen to a file instead of the Mac
#   HUIYI_NO_RUN=1 scripts/mac-app.sh        # build only
# HUIYI_SIGN_IDENTITY=<codesign identity> keeps permissions across rebuilds; ad-hoc signing (the
# default) is asked again whenever the build changes. HUIYI_CONFIG=Release for a release build.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
config="${HUIYI_CONFIG:-Debug}"
dotnet build "$root/src/HuiYi.Mac" -c "$config" -v q --nologo >/dev/null
out="$root/src/HuiYi.Mac/bin/$config/net8.0"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/HuiYi.Mac/HuiYi.Mac.csproj")"
app="$root/artifacts/mac-app/HuiYi.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
rsync -a --delete "$out/" "$app/Contents/MacOS/"

# The app icon, drawn by the app itself (Icons.Mark), once per build of the mark.
icns="$app/Contents/Resources/HuiYi.icns"
if [[ ! -f "$icns" || "$root/src/HuiYi.Mac/Icons.cs" -nt "$icns" ]]; then
  set="$(mktemp -d)/HuiYi.iconset"
  dotnet "$out/HuiYi.dll" --export-iconset "$set" >/dev/null
  iconutil -c icns -o "$icns" "$set"
fi

cat > "$app/Contents/Info.plist" <<PLIST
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
  <key>LSUIElement</key><true/>
  <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSAudioCaptureUsageDescription</key><string>会译收听会议软件和视频里对方的声音，实时生成字幕和纪要。声音在本机识别，不会上传录音。</string>
  <key>NSMicrophoneUsageDescription</key><string>会译收听你和会议室里的人说话，实时生成字幕和纪要。声音在本机识别，不会上传录音。</string>
</dict></plist>
PLIST
codesign --force --deep --sign "${HUIYI_SIGN_IDENTITY:--}" "$app" 2>/dev/null
echo "built $app"
[[ -n "${HUIYI_NO_RUN:-}" ]] && exit 0

# One copy at a time: quit the running one first.
pkill -f "$app/Contents/MacOS/HuiYi" 2>/dev/null && sleep 1 || true
open -n "$app" --env "DOTNET_ROOT=${DOTNET_ROOT:-$HOME/.dotnet}" --args "$@"
echo "log: $HOME/Library/Application Support/HuiYi/Local/debug.log"
