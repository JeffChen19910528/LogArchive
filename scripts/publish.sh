#!/usr/bin/env bash
# Publishes logbackup as self-contained, single-file executables for multiple platforms.
# Mac/Linux equivalent of publish.ps1. Requires .NET 8 SDK or later.
#
# Usage:
#   ./scripts/publish.sh                          # win-x64 + linux-x64 (default)
#   ./scripts/publish.sh win-x64,linux-x64,osx-arm64
#   ./scripts/publish.sh linux-x64 ./my-publish   # custom output root

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
CLI_PROJECT="$REPO_ROOT/src/LogBackup.CLI/LogBackup.CLI.csproj"
GUI_PROJECT="$REPO_ROOT/src/LogBackup.Gui/LogBackup.Gui.csproj"

# First positional arg = comma-separated RID list; second = output root.
RID_ARG="${1:-}"
OUTPUT_ROOT="${2:-$REPO_ROOT/publish}"

if [ -n "$RID_ARG" ]; then
    IFS=',' read -ra RIDS <<< "$RID_ARG"
else
    RIDS=("win-x64" "linux-x64")
fi

for RID in "${RIDS[@]}"; do
    OUT_DIR="$OUTPUT_ROOT/$RID"
    echo "==> Publishing CLI $RID to $OUT_DIR"

    dotnet publish "$CLI_PROJECT" \
        -c Release \
        -r "$RID" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true \
        -o "$OUT_DIR"

    if [[ "$RID" == win-* ]]; then
        EXE_NAME="logbackup.exe"
    else
        EXE_NAME="logbackup"
    fi
    EXE_PATH="$OUT_DIR/$EXE_NAME"
    if [ -f "$EXE_PATH" ]; then
        SIZE_BYTES=$(wc -c < "$EXE_PATH")
        SIZE_MB=$(awk "BEGIN { printf \"%.1f\", $SIZE_BYTES / 1048576 }")
        echo "    -> $EXE_PATH ($SIZE_MB MB)"
    else
        echo "ERROR: Expected executable not found: $EXE_PATH" >&2
        exit 1
    fi

    # WinForms GUI targets net8.0-windows; publish only for win-* RIDs.
    # Cross-compiling from macOS/Linux to win-* is supported by the .NET 8 SDK.
    if [[ "$RID" == win-* ]]; then
        echo "==> Publishing GUI $RID to $OUT_DIR"
        dotnet publish "$GUI_PROJECT" \
            -c Release \
            -r "$RID" \
            --self-contained true \
            -p:PublishSingleFile=true \
            -p:IncludeNativeLibrariesForSelfExtract=true \
            -o "$OUT_DIR"

        GUI_EXE_PATH="$OUT_DIR/logbackup-gui.exe"
        if [ -f "$GUI_EXE_PATH" ]; then
            SIZE_BYTES=$(wc -c < "$GUI_EXE_PATH")
            SIZE_MB=$(awk "BEGIN { printf \"%.1f\", $SIZE_BYTES / 1048576 }")
            echo "    -> $GUI_EXE_PATH ($SIZE_MB MB)"
        else
            echo "ERROR: Expected GUI executable not found: $GUI_EXE_PATH" >&2
            exit 1
        fi
    fi
done

echo ""
echo "Done. Published executables are under $OUTPUT_ROOT"
