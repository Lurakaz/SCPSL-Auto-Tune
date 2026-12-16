#!/usr/bin/env bash
# Builds SCPSL Auto-Tune on Linux with the .NET 10 SDK.
# Cross-publishing the Windows exe needs the win-x64 host and runtime packs
# (Microsoft.NETCore.App.Host.win-x64 and Microsoft.NETCore.App.Runtime.win-x64, same version as the SDK's runtime).
# The net48 plugin uses Mono's reference assemblies (/usr/lib/mono/4.8-api, package mono-devel).
# Optional: SL_REFERENCES=<dedicated server>/SCPSL_Data/Managed compiles the plugin against a real server install.
set -euo pipefail
cd "$(dirname "$0")"
dotnet build SLAutoTune.slnx -c Release
dotnet run --project tests/SLAutoTune.Tests -c Release --no-build
dotnet publish src/SLAutoTune/SLAutoTune.csproj -c Release -o artifacts/publish
cp artifacts/plugin/SLAutoTuneBench.dll artifacts/publish/
echo "Built artifacts/publish/scpsl-auto-tune.exe"
