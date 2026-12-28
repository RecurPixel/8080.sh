#!/usr/bin/env bash
set -euo pipefail

TAILWIND_VERSION="v4.1.18"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
TOOLS_DIR="${REPO_ROOT}/.tools"
CLI_BIN="${TOOLS_DIR}/tailwindcss"

INPUT_CSS="${REPO_ROOT}/src/Eighty80.Web/Styles/app.css"
OUTPUT_CSS="${REPO_ROOT}/src/Eighty80.Web/wwwroot/css/app.css"

ARCH="$(uname -m)"
case "${ARCH}" in
  x86_64|amd64)
    ASSET="tailwindcss-linux-x64"
    ;;
  aarch64|arm64)
    ASSET="tailwindcss-linux-arm64"
    ;;
  *)
    echo "Unsupported architecture: ${ARCH}" >&2
    exit 1
    ;;
esac

mkdir -p "${TOOLS_DIR}" "$(dirname "${OUTPUT_CSS}")"

if [[ ! -x "${CLI_BIN}" ]]; then
  URL="https://github.com/tailwindlabs/tailwindcss/releases/download/${TAILWIND_VERSION}/${ASSET}"
  echo "Downloading Tailwind CSS ${TAILWIND_VERSION} (${ASSET}, glibc)..."
  curl -fsSL -o "${CLI_BIN}" "${URL}"
  chmod +x "${CLI_BIN}"
fi

"${CLI_BIN}" -i "${INPUT_CSS}" -o "${OUTPUT_CSS}" --minify
echo "Compiled ${OUTPUT_CSS} ($(stat -c%s "${OUTPUT_CSS}") bytes)"
