#!/usr/bin/env bash
# Compile the Windows desktop project on hosts with the .NET SDK, including Linux.
set -euo pipefail
cd "$(dirname "$0")/.."
project=SkyCharacterStudio.csproj
dotnet restore "$project" -p:EnableWindowsTargeting=true
dotnet build "$project" -c Release -p:EnableWindowsTargeting=true --no-restore
test -s bin/Release/net9.0-windows/SkyCharacterStudio.dll
test -s bin/Release/net9.0-windows/spirv-cross.dll
