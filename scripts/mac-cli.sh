#!/bin/bash
# Runs huiyi-cli on a Mac inside a minimal app bundle, so macOS asks for System Audio Recording and
# Microphone permission in the CLI's own name and remembers it. Run from a plain terminal, the
# terminal app is asked instead; hosts that cannot show the prompt (IDE terminals, agents) hang
# ~90 s and capture nothing. Same arguments as huiyi-cli:
#   scripts/mac-cli.sh loopback clip.m4a
# HUIYI_SIGN_IDENTITY=<codesign identity> keeps permission across rebuilds; ad-hoc signing (the
# default) is asked again whenever the build changes.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet build "$root/tools/HuiYi.Cli" -v q --nologo >/dev/null
out="$root/tools/HuiYi.Cli/bin/Debug/net8.0"
app="$root/artifacts/mac-cli/HuiYi CLI.app"
mkdir -p "$app/Contents/MacOS"
rsync -a --delete "$out/" "$app/Contents/MacOS/"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>io.github.lingyichen.huiyi.cli</string>
  <key>CFBundleName</key><string>HuiYi CLI</string>
  <key>CFBundleExecutable</key><string>huiyi-cli</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>LSMinimumSystemVersion</key><string>14.2</string>
  <key>LSUIElement</key><true/>
  <key>NSAudioCaptureUsageDescription</key><string>huiyi-cli listens to what this Mac plays, to check the live subtitles.</string>
  <key>NSMicrophoneUsageDescription</key><string>huiyi-cli listens to the microphone, to check the live subtitles.</string>
</dict></plist>
PLIST
codesign --force --deep --sign "${HUIYI_SIGN_IDENTITY:--}" "$app" 2>/dev/null

log="$(mktemp -t huiyi-cli)"
envs=()
while IFS='=' read -r name value; do
  [[ "$name" == HUIYI_* || "$name" == DOTNET_ROOT ]] && envs+=(--env "$name=$value")
done < <(env)
open -W -n --stdout "$log" --stderr "$log" ${envs[@]+"${envs[@]}"} "$app" --args "$@" &
opener=$!
tail -n +1 -f "$log" &
follower=$!
disown "$follower"
wait "$opener" || true
sleep 0.5
kill "$follower" 2>/dev/null || true
rm -f "$log"
