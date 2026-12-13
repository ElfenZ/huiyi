#!/bin/bash
# Packages 会译 for macOS with Velopack, as the Windows app is: for each architecture a self-contained
# HuiYi.app (no .NET to install) that updates itself from the GitHub releases.
#   artifacts/HuiYi-mac-arm64.dmg, HuiYi-mac-x64.dmg   what people download: the app and an
#                                                      Applications shortcut
#   artifacts/mac-releases/                            the update feed (releases.osx-<arch>.json)
#                                                      and full packages the installed apps fetch
# Usage: scripts/package-mac.sh [version] [arm64|x64 ...]
# HUIYI_RELEASE_NOTES=<file>: the notes the 发现新版本 box shows. Needs vpk (dotnet tool install -g
# vpk --version 1.2.161, the Velopack package's version). Signed with HUIYI_SIGN_IDENTITY, else
# "HuiYi Release" when the keychain has it (the release's fixed certificate: an update keeps the
# permissions people granted), else "HuiYi Dev". Not notarized (no Apple Developer ID): the first open
# goes through System Settings › Privacy & Security › Open Anyway, as README says; updates the app
# downloads itself aren't quarantined and open without asking.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="${1:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/HuiYi.Mac/HuiYi.Mac.csproj")}"
shift || true
arches=("$@")
[[ ${#arches[@]} -eq 0 ]] && arches=(arm64 x64)
identity="${HUIYI_SIGN_IDENTITY:-}"
if [[ -z "$identity" ]]; then
  for name in "HuiYi Release" "HuiYi Dev"; do
    if security find-certificate -c "$name" >/dev/null 2>&1; then identity="$name"; break; fi
  done
fi
# HUIYI_UNSIGNED=1 (the pull-request CI, which has no certificate): packaging is checked, unsigned.
sign=()
if [[ -n "$identity" ]]; then sign=(--signAppIdentity "$identity" --signEntitlements "$root/scripts/HuiYi.entitlements")
elif [[ -n "${HUIYI_UNSIGNED:-}" ]]; then identity="nobody (unsigned)"
else echo "no signing certificate: run scripts/mac-dev-cert.sh, or set HUIYI_SIGN_IDENTITY" >&2; exit 1
fi
vpk="$(command -v vpk || echo "$HOME/.dotnet/tools/vpk")"

# Under a .noindex folder: Spotlight skips it, so these copies never show up in Launchpad.
work="$root/artifacts/mac-build.noindex"
rm -rf "$work"
mkdir -p "$work" "$root/artifacts/mac-releases"

# A framework-dependent build draws the icon (it runs on this Mac whatever the target); Info.plist
# carries the permission texts and the bundle ID.
dotnet build "$root/src/HuiYi.Mac" -c Release -p:Version="$version" -v q --nologo >/dev/null
"$root/scripts/mac-bundle.sh" --meta "$work/meta" "$version" "$root/src/HuiYi.Mac/bin/Release/net8.0"

notes=()
[[ -n "${HUIYI_RELEASE_NOTES:-}" ]] && notes=(--releaseNotes "$HUIYI_RELEASE_NOTES")

for arch in "${arches[@]}"; do
  pub="$work/publish/$arch"
  # One file: the managed assemblies, deps.json and the translations inside the HuiYi executable, the
  # native libraries beside it. Contents/MacOS then holds only Mach-O code, whose signatures live in
  # the files themselves; anything else there is signed through extended attributes, which an update
  # package (a zip) doesn't carry, and the updated app's signature would no longer verify.
  dotnet publish "$root/src/HuiYi.Mac" -c Release -r "osx-$arch" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:Version="$version" -p:DebugType=none -o "$pub" -v q --nologo >/dev/null
  # The command-line tool, single-file and compressed, beside HuiYi: Contents/MacOS/huiyi-cli (Settings links
  # /usr/local/bin/huiyi to it). Named huiyi-cli because a case-insensitive disk can't hold HuiYi and huiyi.
  dotnet publish "$root/src/HuiYi.CommandLine" -c Release -r "osx-$arch" --self-contained true \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:HuiYiPlatform=mac -p:Version="$version" -p:DebugType=none -o "$work/cli/$arch" -v q --nologo >/dev/null
  cp "$work/cli/$arch/huiyi-cli" "$pub/huiyi-cli"
  for f in "$pub"/*; do
    file -b "$f" | grep -q '^Mach-O' || { echo "not Mach-O, can't go in Contents/MacOS: $f" >&2; exit 1; }
  done
  out="$work/vpk/$arch"
  # The title names the bundle: HuiYi.app, as installed by earlier versions (Finder shows 会译 from Info.plist).
  "$vpk" pack --packId HuiYi.App --packVersion "$version" --packDir "$pub" --mainExe HuiYi \
    --packTitle HuiYi --packAuthors HuiYi --icon "$work/meta/HuiYi.icns" --plist "$work/meta/Info.plist" \
    --channel "osx-$arch" --runtime "osx-$arch" "${sign[@]+"${sign[@]}"}" --delta none \
    "${notes[@]+"${notes[@]}"}" --outputDir "$out" >"$work/vpk-$arch.log" 2>&1 || { cat "$work/vpk-$arch.log"; exit 1; }
  # The update feed and package; the .pkg installer and portable zip aren't published (the dmg is).
  cp "$out/releases.osx-$arch.json" "$out/HuiYi.App-$version-osx-$arch-full.nupkg" "$root/artifacts/mac-releases/"

  stage="$work/dmg/$arch"
  mkdir -p "$stage"
  ditto -x -k "$out/HuiYi.App-osx-$arch-Portable.zip" "$stage"
  [[ -d "$stage/HuiYi.app" ]] || { echo "no HuiYi.app in the portable zip" >&2; ls "$stage" >&2; exit 1; }
  [[ ${#sign[@]} -eq 0 ]] || codesign --verify --deep --strict "$stage/HuiYi.app"
  # The microphone needs its entitlement under the hardened runtime, or macOS never even asks (#44).
  if [[ ${#sign[@]} -gt 0 ]] && ! codesign -d --entitlements - --xml "$stage/HuiYi.app" 2>/dev/null | grep -q device.audio-input; then
    echo "HuiYi.app is signed without com.apple.security.device.audio-input" >&2; exit 1
  fi
  ln -s /Applications "$stage/Applications"
  dmg="$root/artifacts/HuiYi-mac-$arch.dmg"
  rm -f "$dmg"
  hdiutil create -quiet -volname "会译 $version" -srcfolder "$stage" -fs HFS+ -format UDZO "$dmg"
  echo "built $dmg ($(du -h "$dmg" | cut -f1)), signed by $identity"
done
ls "$root/artifacts/mac-releases"
