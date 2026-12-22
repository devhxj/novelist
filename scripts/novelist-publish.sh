#!/bin/bash
set -euo pipefail

RID="${1:-}"
CONFIGURATION="${CONFIGURATION:-Release}"
NATIVE_AOT="${NATIVE_AOT:-}"
if [ -z "$NATIVE_AOT" ]; then
    if [ "$RID" = "win-x64" ]; then
        NATIVE_AOT=1
    else
        NATIVE_AOT=0
    fi
fi
if [[ "$NATIVE_AOT" != 0 && "$NATIVE_AOT" != 1 ]] || [[ "$NATIVE_AOT" = 1 && -z "$RID" ]]; then
    echo "Set NATIVE_AOT to 0 or 1 and specify a target RID for NativeAOT." >&2
    exit 1
fi
PUBLISH_DIR="${PUBLISH_DIR:-build/bin/novelist}"
PROJECT="src/Novelist.App/Novelist.App.csproj"

case "$PUBLISH_DIR" in
    ""|"."|".."|"/")
        echo "Refusing to publish to unsafe PUBLISH_DIR: '$PUBLISH_DIR'" >&2
        exit 1
        ;;
esac

if [ ! -f "$PROJECT" ]; then
    echo "Project file is missing: $PROJECT" >&2
    exit 1
fi

PUBLISH_PARENT="$(dirname "$PUBLISH_DIR")"
PUBLISH_BASE="$(basename "$PUBLISH_DIR")"
STAGING_DIR="$PUBLISH_PARENT/.${PUBLISH_BASE}.staging.$$"

rm -rf "$STAGING_DIR"
mkdir -p "$STAGING_DIR"
cleanup() {
    rm -rf "$STAGING_DIR"
}
trap cleanup EXIT

publish_args=(publish "$PROJECT" -c "$CONFIGURATION" -o "$STAGING_DIR")
if [ "$NATIVE_AOT" = 1 ]; then
    publish_args+=(-p:PublishAot=true)
else
    publish_args+=(-p:PublishAot=false -p:PublishSingleFile=false -p:UseAppHost=true)
fi
if [ -n "${VERSION:-}" ]; then
    publish_args+=(-p:MinVerVersionOverride="$VERSION")
fi
if [ "${CI:-}" = "true" ]; then
    publish_args+=(-p:ContinuousIntegrationBuild=true)
fi
if [ "${NO_RESTORE:-}" = "1" ]; then
    publish_args+=(--no-restore)
fi

if [ -n "$RID" ]; then
    publish_args+=(-r "$RID" --self-contained true)
else
    publish_args+=(--self-contained false)
fi

dotnet "${publish_args[@]}"
cp LICENSE NOTICE "$STAGING_DIR/"

if [ -d build/runtime/onnx ]; then
    mkdir -p "$STAGING_DIR/runtime"
    cp -a build/runtime/onnx "$STAGING_DIR/runtime/"
fi

bundle_small="${BUNDLE_BGE_SMALL:-}"
if [[ -z "$bundle_small" ]]; then
    if [[ "$RID" == win-x64 ]]; then bundle_small=1; else bundle_small=0; fi
fi
if [[ "$bundle_small" == 1 ]]; then
    bash scripts/novelist-bge-small.sh "$STAGING_DIR/runtime/models"
elif [[ "$bundle_small" != 0 ]]; then
    echo "BUNDLE_BGE_SMALL must be 0 or 1." >&2
    exit 1
elif [[ "$RID" != win-x64 && -z "${BUNDLE_BGE_SMALL:-}" && -d build/runtime/models ]]; then
    mkdir -p "$STAGING_DIR/runtime"
    cp -a build/runtime/models "$STAGING_DIR/runtime/"
fi

if [ -d build/runtime/sqlite-vec ]; then
    cp -a build/runtime/sqlite-vec "$STAGING_DIR/sqlite-vec"
fi

if [ "$NATIVE_AOT" = 1 ]; then
    suffix=""
    if [[ "$RID" == win-* ]]; then suffix=".exe"; fi
    if [ ! -f "$STAGING_DIR/Novelist.App$suffix" ] || [ -f "$STAGING_DIR/Novelist.App.dll" ]; then
        echo "Expected a native Novelist executable for $RID." >&2
        exit 1
    fi
    mv "$STAGING_DIR/Novelist.App$suffix" "$STAGING_DIR/novelist$suffix"
    # Keep native runtime libraries, omit linker inputs and debugging symbols from installers.
    rm -f "$STAGING_DIR"/*.lib "$STAGING_DIR"/*.pdb "$STAGING_DIR"/*.dbg
elif [ -f "$STAGING_DIR/Novelist.App.exe" ] && [ ! -f "$STAGING_DIR/novelist.exe" ]; then
    cp "$STAGING_DIR/Novelist.App.exe" "$STAGING_DIR/novelist.exe"
elif [ -f "$STAGING_DIR/Novelist.App" ] && [ ! -f "$STAGING_DIR/novelist" ]; then
    cp "$STAGING_DIR/Novelist.App" "$STAGING_DIR/novelist"
    chmod +x "$STAGING_DIR/novelist"
fi

if [ -n "$RID" ] && [ ! -f "$STAGING_DIR/novelist" ] && [ ! -f "$STAGING_DIR/novelist.exe" ]; then
    echo "Publish completed but no novelist executable alias was found in $STAGING_DIR." >&2
    exit 1
fi

find "$STAGING_DIR" -maxdepth 2 -type f \( -name "novelist" -o -name "novelist.exe" -o -name "Novelist.App" \) -exec chmod +x {} \; 2>/dev/null || true

rm -rf "$PUBLISH_DIR"
mv "$STAGING_DIR" "$PUBLISH_DIR"
trap - EXIT

echo "Novelist publish output -> $PUBLISH_DIR"
