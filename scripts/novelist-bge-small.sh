#!/usr/bin/env bash
# Stage the pinned Chinese INT8 model without adding weights to source control.
set -euo pipefail
dest="${1:?Pass the staging directory for runtime/models}"
cache="${NOVELIST_BGE_SMALL_CACHE:-build/runtime/models/model.onnx}"
origin="${HF_ENDPOINT:-https://huggingface.co}"
revision=75c43b069aac4d136ba6bc1122f995fedcfd2781
model_hash=15b717c382bcb518ba457b93ea6850ede7f4f1cd8937454aa06972366cd19bcc
vocab_hash=45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c

check_sha256() {
    local path="$1" expected="$2" digest
    if command -v sha256sum >/dev/null; then
        digest="$(sha256sum "$path")"
    else
        digest="$(shasum -a 256 "$path")"
    fi
    if [[ "${digest%% *}" != "$expected" ]]; then
        echo "BGE Small SHA-256 mismatch for $path. Check the local file or set NOVELIST_BGE_SMALL_CACHE to a fresh path." >&2
        exit 1
    fi
}

mkdir -p "$dest"
if [[ "$dest" -ef build/runtime/models ]]; then
    echo 'Use a staging directory separate from build/runtime/models.' >&2
    exit 1
fi
tr -d '\r' < build/runtime/models/vocab.txt > "$dest/vocab.txt"
check_sha256 "$dest/vocab.txt" "$vocab_hash"
if [[ ! -f "$cache" ]]; then
    mkdir -p "$(dirname "$cache")"
    download="$(mktemp "$cache.XXXXXXXX")"
    trap 'rm -f "$download"' EXIT
    curl --fail --silent --show-error --location --proto '=https' --retry 2 --connect-timeout 15 --max-time 300 \
        "${origin%/}/Xenova/bge-small-zh-v1.5/resolve/$revision/onnx/model_quantized.onnx" -o "$download"
    check_sha256 "$download" "$model_hash"
    mv -n "$download" "$cache"
fi
cp "$cache" "$dest/model.onnx"
check_sha256 "$dest/model.onnx" "$model_hash"
cp build/package/bge-small-LICENSE.txt "$dest/bge-small-LICENSE.txt"
echo "Verified BGE Small ZH v1.5 INT8 model and vocabulary."
