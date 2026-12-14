#!/bin/sh
# Builds a self-contained single-file binary that runs without an installed .NET runtime.
# Usage: ./publish.sh [linux-x64|linux-arm64] [extra dotnet publish arguments]
# Set OUT to change the output directory (default: out/<rid>).
set -e
RID=${1:-linux-x64}
[ $# -gt 0 ] && shift
OUT=${OUT:-out/$RID}
dotnet publish -c Release -r "$RID" --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$OUT" "$@"
echo "Binary: $OUT/x11-wm-probe"
