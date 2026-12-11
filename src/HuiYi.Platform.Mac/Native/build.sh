#!/bin/bash
# Builds libhuiyi_macaudio.dylib (arm64 + x86_64) from the Swift sources next to this script.
# Usage: build.sh <output dir>. Needs the Xcode command line tools; run by HuiYi.Platform.Mac.csproj.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/build}"
# Process taps need macOS 14.2.
min=14.2
mkdir -p "$out"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
for arch in arm64 x86_64; do
  swiftc -O -emit-library -module-name HuiYiMacAudio \
    -target "$arch-apple-macos$min" \
    -Xlinker -install_name -Xlinker @rpath/libhuiyi_macaudio.dylib \
    -o "$tmp/libhuiyi_macaudio-$arch.dylib" \
    "$here"/*.swift
done
lipo -create -output "$out/libhuiyi_macaudio.dylib" "$tmp"/libhuiyi_macaudio-*.dylib
echo "built $out/libhuiyi_macaudio.dylib ($(lipo -archs "$out/libhuiyi_macaudio.dylib"))"
