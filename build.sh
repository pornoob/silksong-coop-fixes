#!/bin/bash
# Compila el plugin y lo instala en el juego. Uso: ./build.sh  (con el juego cerrado o abierto: aplica al reiniciarlo)
set -e
GAME="${GAME:-/run/media/deck/SPCC/Hollow Knight Silksong}"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
cd "$(dirname "$0")/src"
"$DOTNET_ROOT/dotnet" build -c Release -p:Game="$GAME"
D="$GAME/BepInEx/plugins/SilksongCoopFixes"
mkdir -p "$D"
cp bin/Release/netstandard2.1/SilksongCoopCamera.dll "$D/.new.dll"
mv -f "$D/.new.dll" "$D/SilksongCoopCamera.dll"
echo "Instalado en $D"
