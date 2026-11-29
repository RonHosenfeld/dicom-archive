#!/usr/bin/env bash
# Build a Windows release zip of DICOM Archive (server + agent + install scripts).
#
#   deploy/windows/build-release.sh            -> dist/dicom-archive-<version>.zip
#
# Runs on macOS or Linux with the .NET 10 SDK. The server is published
# self-contained for win-x64, so the Windows machine does not need .NET installed.
# Copy the zip to each Windows machine and follow deploy/windows/README.md.
set -euo pipefail

REPO="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$REPO"

WINSW_VERSION="v2.12.0"
WINSW_SHA256="05b82d46ad331cc16bdc00de5c6332c1ef818df8ceefcd49c726553209b3a0da"
WINSW_URL="https://github.com/winsw/winsw/releases/download/${WINSW_VERSION}/WinSW-x64.exe"
CACHE="$REPO/dist/.cache"

VERSION="$(date +%Y.%m.%d)-$(git describe --tags --always --dirty)"
NAME="dicom-archive-${VERSION}"
OUT="$REPO/dist/$NAME"

if [[ "$VERSION" == *-dirty ]]; then
  echo "warning: working tree has uncommitted changes; version is marked -dirty" >&2
fi

rm -rf "$OUT" "$OUT.zip"
mkdir -p "$OUT"/{server,agent/winsw,scripts,templates} "$CACHE"
echo "$VERSION" > "$OUT/VERSION"

echo "==> Publishing server (win-x64, self-contained)"
dotnet publish server-dotnet/DicomArchive.Server/DicomArchive.Server.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:DebugType=None -p:DebugSymbols=false \
  -o "$OUT/server" --nologo -v quiet
echo "$VERSION" > "$OUT/server/VERSION"

echo "==> Copying agent"
cp agent/*.py agent/requirements.txt "$OUT/agent/"
echo "$VERSION" > "$OUT/agent/VERSION"

echo "==> WinSW $WINSW_VERSION (Windows service wrapper for the agent)"
WINSW="$CACHE/WinSW-x64-$WINSW_VERSION.exe"
if [[ ! -f "$WINSW" ]]; then
  curl -fsSL -o "$WINSW.part" "$WINSW_URL"
  mv "$WINSW.part" "$WINSW"
fi
echo "$WINSW_SHA256  $WINSW" | shasum -a 256 -c --quiet - || { rm -f "$WINSW"; echo "WinSW checksum mismatch" >&2; exit 1; }
cp "$WINSW" "$OUT/agent/winsw/WinSW-x64.exe"

echo "==> Copying scripts and templates"
cp deploy/windows/scripts/*.ps1 "$OUT/scripts/"
cp deploy/windows/templates/* "$OUT/templates/"
cp deploy/windows/README.md "$OUT/README.md"

echo "==> Zipping"
(cd "$REPO/dist" && zip -qr "$NAME.zip" "$NAME")
rm -rf "$OUT"

echo
echo "Built dist/$NAME.zip"
echo "Copy it to the Windows machine, extract it, then in an elevated PowerShell:"
echo "  cd $NAME\\scripts"
echo "  powershell -ExecutionPolicy Bypass -File .\\Update-DicomArchive.ps1     # existing install"
echo "  powershell -ExecutionPolicy Bypass -File .\\Install-DicomArchive.ps1 -Role Both   # first install"
