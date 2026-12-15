#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
output_directory="${1:-${repo_root}/artifacts/cultnet-quic-native/linux-x64}"
case "${output_directory}" in
  /*) ;;
  *) output_directory="${repo_root}/${output_directory}" ;;
esac

manifest_path="${repo_root}/packages/cultnet-quic/Cargo.toml"

cargo build --release --locked -j 2 --manifest-path "${manifest_path}"

built_so="${repo_root}/packages/cultnet-quic/target/release/libcultnet_quic.so"
if [[ ! -f "${built_so}" ]]; then
  echo "Expected native shared library not found at ${built_so}" >&2
  exit 1
fi

mkdir -p "${output_directory}"
cp "${built_so}" "${output_directory}/libcultnet_quic.so"

echo "CultNet QUIC native runtime: ${output_directory}/libcultnet_quic.so"
ls -l "${output_directory}/libcultnet_quic.so"
