#!/bin/bash
# Builds 会译 for macOS as an app bundle and starts it: artifacts/mac-app/HuiYi.app.
# Permissions (System Audio Recording, Microphone) need a bundle: macOS asks in the app's name and
# remembers the answer for its signature. Arguments go to the app:
#   scripts/mac-app.sh                       # build and start
#   scripts/mac-app.sh --show setup          # open the first-run setup
#   scripts/mac-app.sh --show settings       # open the settings
#   scripts/mac-app.sh --background --say "Hi"   # 同声传译's voice says it (--into-room: into BlackHole)
#   scripts/mac-app.sh --feed talk.m4a       # listen to a file instead of the Mac
#   HUIYI_NO_RUN=1 scripts/mac-app.sh        # build only
# Signed with "HuiYi Dev" (scripts/mac-dev-cert.sh makes it, once) so macOS keeps the permissions
# across rebuilds; HUIYI_SIGN_IDENTITY=<codesign identity> picks another; without either, ad-hoc
# signing is asked again whenever the build changes. HUIYI_CONFIG=Release for a release build.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
config="${HUIYI_CONFIG:-Debug}"
dotnet build "$root/src/HuiYi.Mac" -c "$config" -v q --nologo >/dev/null
out="$root/src/HuiYi.Mac/bin/$config/net8.0"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/HuiYi.Mac/HuiYi.Mac.csproj")"
app="$root/artifacts/mac-app/HuiYi.app"
# A development build carries no .NET of its own: the app is told where it is.
"$root/scripts/mac-bundle.sh" "$out" "$app" "$version" "$out" "${DOTNET_ROOT:-$HOME/.dotnet}" >/dev/null
# LaunchServices caches Info.plist: tell it about the new one (its LSEnvironment).
/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$app" 2>/dev/null || true
echo "built $app"
[[ -n "${HUIYI_NO_RUN:-}" ]] && exit 0

# One copy at a time: quit the running one first.
pkill -f "$app/Contents/MacOS/HuiYi" 2>/dev/null && sleep 1 || true
open -n "$app" --args "$@"
echo "log: $HOME/Library/Application Support/HuiYi/Local/debug.log"
