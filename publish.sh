#!/bin/sh
# Builds a self-contained single-file binary that runs without an installed .NET runtime.
# Usage: ./publish.sh [linux-x64|linux-arm64] [extra dotnet publish arguments]
set -e
RID=${1:-linux-x64}
[ $# -gt 0 ] && shift
dotnet publish -c Release -r "$RID" --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "out/$RID" "$@"
echo "Binary: out/$RID/x11-wm-probe"
