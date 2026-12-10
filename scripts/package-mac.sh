#!/bin/bash
# Packages 会译 for macOS: a self-contained HuiYi.app (no .NET to install) for each architecture,
# signed and put in a disk image with an Applications shortcut:
#   artifacts/HuiYi-mac-arm64.dmg (Apple silicon), artifacts/HuiYi-mac-x64.dmg (Intel)
# Usage: scripts/package-mac.sh [version] [arm64|x64 ...]
# Signed with HUIYI_SIGN_IDENTITY (the release uses the fixed "HuiYi Release" certificate, so an
# update keeps the permissions people granted); without it, as scripts/mac-bundle.sh signs.
# Not notarized (no Apple Developer ID): the first open goes through System Settings › Privacy &
# Security › Open Anyway, as README says.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
version="${1:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/HuiYi.Mac/HuiYi.Mac.csproj")}"
shift || true
arches=("$@")
[[ ${#arches[@]} -eq 0 ]] && arches=(arm64 x64)

# A framework-dependent build draws the icon (it runs on this Mac whatever the target).
dotnet build "$root/src/HuiYi.Mac" -c Release -p:Version="$version" -v q --nologo >/dev/null
tool="$root/src/HuiYi.Mac/bin/Release/net8.0"

mkdir -p "$root/artifacts"
for arch in "${arches[@]}"; do
  # Built under a .noindex folder: Spotlight skips it, so these copies never show up in Launchpad
  # next to the installed app.
  pub="$root/artifacts/mac-build.noindex/publish/$arch"
  rm -rf "$pub"
  dotnet publish "$root/src/HuiYi.Mac" -c Release -r "osx-$arch" --self-contained true \
    -p:Version="$version" -p:DebugType=none -o "$pub" -v q --nologo >/dev/null
  cp "$root/LICENSE" "$root/NOTICE" "$pub/"
  stage="$root/artifacts/mac-build.noindex/dmg/$arch"
  rm -rf "$stage"
  mkdir -p "$stage"
  "$root/scripts/mac-bundle.sh" "$pub" "$stage/HuiYi.app" "$version" "$tool"
  ln -s /Applications "$stage/Applications"
  dmg="$root/artifacts/HuiYi-mac-$arch.dmg"
  rm -f "$dmg"
  hdiutil create -quiet -volname "会译 $version" -srcfolder "$stage" -fs HFS+ -format UDZO "$dmg"
  echo "built $dmg ($(du -h "$dmg" | cut -f1))"
done
