#!/usr/bin/env bash
# Git Bash on Windows. Build from current HEAD plus only the recording candidate; no media assets.
set -euo pipefail
cd -- "$(dirname -- "$0")/../.."
root='artifacts/EchoPressure'
mkdir -p -- "$root"
base=$(git rev-parse HEAD)
isolate=$(mktemp -d "$root/recording-${base:0:7}.XXXXXX")
printf '隔离目录：%s（基线 %s）\n' "$isolate" "$base"
git archive "$base" Directory.Build.props src/HuiYi.Core | tar -xf - -C "$isolate"
for file in src/HuiYi.Core/{HuiYi.Core.csproj,MeetingController.cs,MeetingRedo.cs,Notes.cs,Sessions.cs,SessionMerge.cs,SessionRecording.cs,Speakers.cs,Speech/ListenEngine.cs,Speech/RecognitionHistory.cs,Audio/LiveRecordingQueue.cs}; do
    cp -- "$file" "$isolate/$file"
done
mkdir -p -- "$isolate/tools/EchoPressure" "$isolate/temp" "$isolate/dotnet-home"
cp -- tools/EchoPressure/*.cs tools/EchoPressure/EchoPressure.csproj tools/EchoPressure/NuGet.Config "$isolate/tools/EchoPressure/"

# Keep SDK/temp writes in the artifact tree, using only the existing global package cache.
export NUGET_PACKAGES="${NUGET_PACKAGES:-$(cygpath -am "$USERPROFILE/.nuget/packages")}"
export DOTNET_CLI_HOME="$(cygpath -am "$isolate/dotnet-home")"
export TEMP="$(cygpath -am "$isolate/temp")" TMP="$(cygpath -am "$isolate/temp")"
export DOTNET_NOLOGO=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
cd -- "$isolate"
project='tools/EchoPressure/EchoPressure.csproj'
dotnet restore "$project" --configfile tools/EchoPressure/NuGet.Config -p:NuGetAudit=false -p:SelfContained=false
dotnet build "$project" -c Release --no-restore --disable-build-servers -p:SelfContained=false
dotnet tools/EchoPressure/bin/Release/net8.0-windows/win-x64/EchoPressure.dll --sequence --out results
