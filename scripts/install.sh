#!/usr/bin/env bash
set -euo pipefail

REPO="${EXAMEN_REPO:-carlosmachel/examen}"
INSTALL_DIR="${EXAMEN_INSTALL_DIR:-$HOME/.local/bin}"
VERSION="${EXAMEN_VERSION:-}"
tmp_dir=""

cleanup() {
  local exit_status=$?
  trap - EXIT
  if ! rm -rf -- "$tmp_dir"; then
    echo "Could not remove installer temporary directory: $tmp_dir" >&2
  fi
  exit "$exit_status"
}

detect_rid() {
  local os arch
  os="$(uname -s)"
  arch="$(uname -m)"

  case "$os" in
    Darwin)
      case "$arch" in
        arm64|aarch64) echo "osx-arm64" ;;
        x86_64|amd64)  echo "osx-x64" ;;
        *)
          echo "Unsupported macOS architecture: $arch" >&2
          exit 1
          ;;
      esac
      ;;
    Linux)
      case "$arch" in
        x86_64|amd64) echo "linux-x64" ;;
        *)
          echo "Unsupported Linux architecture: $arch (supported: x86_64)" >&2
          exit 1
          ;;
      esac
      ;;
    *)
      echo "Unsupported OS: $os (use scripts/install.ps1 on Windows)" >&2
      exit 1
      ;;
  esac
}

require_tool() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "Required tool '$1' was not found on PATH." >&2
    exit 1
  fi
}

compute_sha256() {
  local file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file" | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$file" | awk '{print $1}'
  else
    echo "Neither 'sha256sum' nor 'shasum' is available to verify archive integrity." >&2
    exit 1
  fi
}

resolve_version() {
  if [ -n "$VERSION" ]; then
    case "$VERSION" in
      v*) echo "$VERSION" ;;
      *)  echo "v$VERSION" ;;
    esac
    return
  fi

  local effective_url tag
  effective_url="$(curl -fsSL -o /dev/null -w '%{url_effective}' "https://github.com/${REPO}/releases/latest")"
  tag="${effective_url##*/}"
  if [ -z "$tag" ] || [ "$tag" = "latest" ]; then
    echo "Could not resolve latest release tag for ${REPO}. Set EXAMEN_VERSION explicitly." >&2
    exit 1
  fi
  echo "$tag"
}

main() {
  require_tool curl
  require_tool tar

  local rid tag archive_name base_url archive_path sums_path expected_hash actual_hash
  rid="$(detect_rid)"
  tag="$(resolve_version)"
  archive_name="examen-${tag}-${rid}.tar.gz"
  base_url="https://github.com/${REPO}/releases/download/${tag}"

  tmp_dir="$(mktemp -d)"
  trap cleanup EXIT

  archive_path="${tmp_dir}/${archive_name}"
  sums_path="${tmp_dir}/SHA256SUMS.txt"

  echo "Downloading ${archive_name} (${tag})..."
  curl -fsSL "${base_url}/${archive_name}" -o "$archive_path"
  curl -fsSL "${base_url}/SHA256SUMS.txt" -o "$sums_path"

  expected_hash="$(awk -v name="$archive_name" '$2 == name || $2 == ("*" name) {print $1; exit}' "$sums_path" | tr '[:upper:]' '[:lower:]')"
  if [ -z "$expected_hash" ]; then
    echo "SHA256 verification failed: no checksum entry for '${archive_name}' in SHA256SUMS.txt." >&2
    exit 1
  fi

  actual_hash="$(compute_sha256 "$archive_path" | tr '[:upper:]' '[:lower:]')"
  if [ "$actual_hash" != "$expected_hash" ]; then
    echo "SHA256 verification failed for ${archive_name}: expected ${expected_hash}, got ${actual_hash}." >&2
    exit 1
  fi

  tar -C "$tmp_dir" -xzf "$archive_path" examen
  mkdir -p "$INSTALL_DIR"
  install -m 0755 "${tmp_dir}/examen" "${INSTALL_DIR}/examen"

  echo "Installed examen $("${INSTALL_DIR}/examen" --version) to ${INSTALL_DIR}/examen"
  case ":$PATH:" in
    *":${INSTALL_DIR}:"*) ;;
    *)
      echo "Add ${INSTALL_DIR} to your PATH:"
      echo "  export PATH=\"${INSTALL_DIR}:\$PATH\""
      ;;
  esac
}

main "$@"
