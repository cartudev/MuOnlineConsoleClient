#!/bin/bash
set -e
cd "$(dirname "$0")"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$HOME/.dotnet:$PATH"
dotnet build -c Release -v q
cp appsettings.local.json bin/Release/net9.0/appsettings.json
mkdir -p bin/Release/net9.0/maps
cp maps/*.att bin/Release/net9.0/maps/ 2>/dev/null || true
cd bin/Release/net9.0
exec ./MuOnlineConsole
