#!/bin/sh
# Builds the probe against the Avalonia packages of an Avalonia pull request.
# The PR feed URL and the package version are in the "NuGet packages" comment of the PR.
# Usage: ./publish-pr.sh <pr-number> <avalonia-version> [linux-x64|linux-arm64]
set -e
PR=$1
VERSION=$2
RID=${3:-linux-x64}
if [ -z "$PR" ] || [ -z "$VERSION" ]; then
    echo "Usage: $0 <pr-number> <avalonia-version> [rid]" >&2
    exit 2
fi
OUT="out/pr-$PR-$RID" exec ./publish.sh "$RID" \
    -p:AvaloniaVersion="$VERSION" \
    -p:RestoreAdditionalProjectSources="https://nuget-feed-prs.avaloniaui.net/sub/pr-$PR/v3/index.json"
