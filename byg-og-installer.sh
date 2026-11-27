#!/usr/bin/env bash
# Bygger Jellyfin Xtream (buffer-udgave) og installerer det i din Jellyfin på Ultra.cc.
set -euo pipefail
cd "$(dirname "$0")"
VERSION=0.8.1.100
DOTNET_DIR="$HOME/.dotnet9"

echo "== 1/4 Henter .NET 9 SDK (kun første gang) =="
if [ ! -x "$DOTNET_DIR/dotnet" ]; then
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --channel 9.0 --install-dir "$DOTNET_DIR"
fi
export DOTNET_ROOT="$DOTNET_DIR" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

echo "== 2/4 Bygger pluginet =="
"$DOTNET_DIR/dotnet" publish Jellyfin.Xtream/Jellyfin.Xtream.csproj -c Release -o ./out \
  -p:TreatWarningsAsErrors=false -nologo -v quiet
test -f out/Jellyfin.Xtream.dll

echo "== 3/4 Finder Jellyfins plugin-mappe =="
OLD=$(find "$HOME" -maxdepth 8 -type d -name 'Jellyfin.Xtream_*' -path '*/plugins/*' 2>/dev/null | head -1 || true)
if [ -n "$OLD" ]; then
  PLUGINS=$(dirname "$OLD")
else
  PLUGINS=$(find "$HOME" -maxdepth 7 -type d -name plugins -path '*jellyfin*' -not -path '*/.dotnet9/*' 2>/dev/null | head -1 || true)
fi
if [ -z "${PLUGINS:-}" ]; then
  echo "Kunne ikke finde plugin-mappen. Kør:  find ~ -type d -name plugins | grep -i jellyfin"
  echo "og kopiér så out/Jellyfin.Xtream.dll til <plugin-mappe>/Jellyfin.Xtream_$VERSION/"
  exit 1
fi
echo "Plugin-mappe: $PLUGINS"

echo "== 4/4 Installerer =="
BACKUP="$HOME/xtream-backup-$(date +%Y%m%d-%H%M%S)"
mkdir -p "$BACKUP"
for d in "$PLUGINS"/Jellyfin.Xtream_*; do
  [ -d "$d" ] && mv "$d" "$BACKUP/" && echo "Gammel version flyttet til $BACKUP"
done
mkdir -p "$PLUGINS/Jellyfin.Xtream_$VERSION"
cp out/Jellyfin.Xtream.dll "$PLUGINS/Jellyfin.Xtream_$VERSION/"
echo
echo "Færdig! Genstart Jellyfin i Ultra.cc-kontrolpanelet (UCP)."
echo "Dine indstillinger (login + valgte kanaler) bevares."
echo "Fortryd: slet $PLUGINS/Jellyfin.Xtream_$VERSION og flyt mappen fra $BACKUP tilbage."
