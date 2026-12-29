#!/usr/bin/env bash
set -euo pipefail

RID=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --rid)
      if [[ $# -lt 2 ]]; then
        echo "Missing value for --rid" >&2
        exit 1
      fi
      RID="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 1
      ;;
  esac
done

if [[ "$RID" != "linux-x64" && "$RID" != "osx-arm64" ]]; then
  echo "Usage: $0 --rid <linux-x64|osx-arm64>" >&2
  exit 1
fi

if ! command -v pwsh >/dev/null 2>&1; then
  echo "pwsh (PowerShell 7+) is required to run Generate-BootstrapHeader.ps1. Install PowerShell before running this script." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
PACK_VERSION="8.0.6"
DIST_DIR="$SCRIPT_DIR/dist"
GENERATED_HEADER="$SCRIPT_DIR/host.generated.h"
BOOTSTRAP_DIR="$REPO_ROOT/Src/Obfy.PackedBootstrap/bin/Release/net8.0"
BOOTSTRAP_DLL="$BOOTSTRAP_DIR/Obfy.PackedBootstrap.dll"
OUT_BIN="$DIST_DIR/Obfy.NativeHost.$RID"
WORK_DIR="$(mktemp -d)"

# Official NuGet Microsoft.NETCore.App.Host.<rid> 8.0.6 raw SHA-256 hashes.
# Header hashes are LF-normalized matches of build.ps1's CRLF Windows host pack headers.
EXPECTED_NETHOST_H_SHA256="c4305d9172055dbbdf585a40b20812595570c0fac5ee7535d450d32abbce9f99"
EXPECTED_HOSTFXR_H_SHA256="92656828cfe6643742cd95dd478812e0842448e8c455f635cbb3b4d5e200ae25"
EXPECTED_CORECLR_DELEGATES_H_SHA256="1a073694955574b06cd226c5d0281d276fbf8e58414735def5c483b536fb0f3b"
case "$RID" in
  linux-x64)
    EXPECTED_LIBNETHOST_SHA256="790b95f1baccc371efd09f9dbb96ce0434aafa1818ce221b2de99bd2daac16ed"
    ;;
  osx-arm64)
    EXPECTED_LIBNETHOST_SHA256="baa913173a133e31475619ad5e9e3d6525ef4d52664184d6b26a5bdbca58c691"
    ;;
esac

cleanup() {
  rm -f "$GENERATED_HEADER"
  rm -rf "$WORK_DIR"
}
trap cleanup EXIT

sha256_file() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | awk '{print $1}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$1" | awk '{print $1}'
  else
    echo "Missing sha256sum or shasum utility for host-pack integrity verification." >&2
    exit 1
  fi
}

verify_sha256() {
  local file_path="$1"
  local expected="$2"
  local label="$3"
  if [[ ! -f "$file_path" ]]; then
    echo "Missing $label at $file_path" >&2
    exit 1
  fi
  local actual
  actual="$(sha256_file "$file_path" | tr '[:upper:]' '[:lower:]')"
  if [[ "$actual" != "$expected" ]]; then
    echo "SHA-256 mismatch for $label at $file_path (expected $expected, got $actual)" >&2
    exit 1
  fi
}

mkdir -p "$DIST_DIR"

dotnet build "$REPO_ROOT/Src/Obfy.PackedBootstrap/Obfy.PackedBootstrap.csproj" \
  -c Release --nologo -o "$BOOTSTRAP_DIR"

if [[ ! -f "$BOOTSTRAP_DLL" ]]; then
  echo "PackedBootstrap.dll missing: $BOOTSTRAP_DLL" >&2
  exit 1
fi

find_host_pack() {
  local pack_name="Microsoft.NETCore.App.Host.$RID"
  local dotnet_bin
  dotnet_bin="$(command -v dotnet || true)"
  local candidates=()
  if [[ -n "$dotnet_bin" ]]; then
    local resolved
    resolved="$(readlink -f "$dotnet_bin" 2>/dev/null || echo "$dotnet_bin")"
    candidates+=("$(dirname "$resolved")/packs/$pack_name/$PACK_VERSION")
    candidates+=("$(dirname "$dotnet_bin")/packs/$pack_name/$PACK_VERSION")
  fi
  if [[ -n "${DOTNET_ROOT:-}" ]]; then
    candidates+=("$DOTNET_ROOT/packs/$pack_name/$PACK_VERSION")
  fi
  candidates+=(
    "/usr/share/dotnet/packs/$pack_name/$PACK_VERSION"
    "/usr/local/share/dotnet/packs/$pack_name/$PACK_VERSION"
    "$HOME/.dotnet/packs/$pack_name/$PACK_VERSION"
  )

  for candidate in "${candidates[@]}"; do
    if [[ -f "$candidate/runtimes/$RID/native/libnethost.a" ]]; then
      echo "$candidate/runtimes/$RID/native"
      return 0
    fi
  done

  local tmp_root="$WORK_DIR/hostpack"
  local extract_dir="$tmp_root/$PACK_VERSION"
  local native_dir="$extract_dir/runtimes/$RID/native"
  if [[ ! -f "$native_dir/libnethost.a" ]]; then
    mkdir -p "$tmp_root"
    local nupkg="$tmp_root/$pack_name.$PACK_VERSION.nupkg"
    local url="https://www.nuget.org/api/v2/package/$pack_name/$PACK_VERSION"
    echo "$pack_name $PACK_VERSION not installed; downloading $url" >&2
    curl -fsSL "$url" -o "$nupkg"
    rm -rf "$extract_dir"
    mkdir -p "$extract_dir"
    if command -v unzip >/dev/null 2>&1; then
      unzip -q "$nupkg" -d "$extract_dir"
    else
      python3 -m zipfile -e "$nupkg" "$extract_dir"
    fi
  fi

  if [[ ! -f "$native_dir/libnethost.a" ]]; then
    echo "Restored $pack_name $PACK_VERSION is missing libnethost.a at $native_dir" >&2
    exit 1
  fi
  echo "$native_dir"
}

NATIVE_DIR="$(find_host_pack)"

verify_sha256 "$NATIVE_DIR/libnethost.a" "$EXPECTED_LIBNETHOST_SHA256" "libnethost.a"
verify_sha256 "$NATIVE_DIR/nethost.h" "$EXPECTED_NETHOST_H_SHA256" "nethost.h"
verify_sha256 "$NATIVE_DIR/hostfxr.h" "$EXPECTED_HOSTFXR_H_SHA256" "hostfxr.h"
verify_sha256 "$NATIVE_DIR/coreclr_delegates.h" "$EXPECTED_CORECLR_DELEGATES_H_SHA256" "coreclr_delegates.h"

pwsh -NoProfile -File "$SCRIPT_DIR/Generate-BootstrapHeader.ps1" \
  -BootstrapDll "$BOOTSTRAP_DLL" \
  -Mode carray \
  -HeaderOut "$GENERATED_HEADER"

cd "$SCRIPT_DIR"

if [[ "$RID" == "linux-x64" ]]; then
  cc -std=c11 -O2 -Wall -Wextra -Werror -fvisibility=hidden \
    -DNETHOST_USE_AS_STATIC \
    -I"$NATIVE_DIR" \
    host_core.c vm_core.c host_posix.c \
    "$NATIVE_DIR/libnethost.a" \
    -ldl -lpthread -lstdc++ -lm \
    -o "$OUT_BIN"
  strip --strip-all "$OUT_BIN"
else
  # Leave template stub unsigned; NativePacker extends __LINKEDIT and ad-hoc signs after appending overlay.
  cc -std=c11 -O2 -Wall -Wextra -Werror -fvisibility=hidden -arch arm64 \
    -Wl,-no_adhoc_codesign \
    -DNETHOST_USE_AS_STATIC \
    -I"$NATIVE_DIR" \
    host_core.c vm_core.c host_posix.c \
    "$NATIVE_DIR/libnethost.a" \
    -lc++ -framework CoreFoundation \
    -o "$OUT_BIN"
  strip -x "$OUT_BIN"
fi

chmod +x "$OUT_BIN"
echo "Built $OUT_BIN (pack $PACK_VERSION, static libnethost.a)"
