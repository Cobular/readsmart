#!/usr/bin/env bash
# Fetches the embedding model into a directory: model.onnx and vocab.txt.
# Pinned by commit and checked by hash, so a build can't pick up a changed file.
set -euo pipefail

dir="${1:-models/bge-small-en-v1.5}"

# BAAI/bge-small-en-v1.5 (MIT), int8-quantized for ONNX Runtime by Xenova: 34 MB, not 133.
base="https://huggingface.co/Xenova/bge-small-en-v1.5/resolve/ea104dacec62c0de699686887e3f920caeb4f3e3"
model_sha256="6c9c6101a956d62dfb5e7190c538226c0c5bb9cb27b651234b6df063ee7dbfe4"
vocab_sha256="07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3"

fetch() { # url, hash, name
  if [[ -f "$dir/$3" ]] && echo "$2  $dir/$3" | shasum -a 256 -c - >/dev/null 2>&1; then
    echo "$3 is already here"
    return
  fi
  curl --fail --silent --show-error --location --retry 3 --proto '=https' --proto-redir '=https' -o "$dir/$3.part" "$1"
  echo "$2  $dir/$3.part" | shasum -a 256 -c - >/dev/null || { echo "$3 doesn't match its hash" >&2; rm -f "$dir/$3.part"; exit 1; }
  mv "$dir/$3.part" "$dir/$3"
  echo "fetched $3"
}

mkdir -p "$dir"
fetch "$base/onnx/model_quantized.onnx" "$model_sha256" model.onnx
fetch "$base/vocab.txt" "$vocab_sha256" vocab.txt
