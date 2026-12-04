#!/bin/sh
set -eu

FROM_LOCAL=""
RELEASE_BASE_URL=""
INSTALL_DIR="${HOME}/.local/bin"
SKIP_PATH=0

while [ $# -gt 0 ]; do
    case "$1" in
        --from-local)
            FROM_LOCAL="$2"
            shift 2
            ;;
        --release-url)
            RELEASE_BASE_URL="$2"
            shift 2
            ;;
        --install-dir)
            INSTALL_DIR="$2"
            shift 2
            ;;
        --skip-path)
            SKIP_PATH=1
            shift 1
            ;;
        -h|--help)
            echo "Usage: install.sh [--from-local <dir-or-bin> | --release-url <base-url>] [--install-dir <dir>] [--skip-path]"
            exit 0
            ;;
        *)
            echo "[Inver] Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

detect_rid() {
    os_name="$(uname -s)"
    arch_name="$(uname -m)"

    case "$os_name" in
        Linux) rid_os="linux" ;;
        Darwin) rid_os="osx" ;;
        *)
            echo "[Inver] Unsupported OS: $os_name" >&2
            exit 1
            ;;
    esac

    case "$arch_name" in
        x86_64|amd64) rid_arch="x64" ;;
        aarch64|arm64) rid_arch="arm64" ;;
        *)
            echo "[Inver] Unsupported architecture: $arch_name" >&2
            exit 1
            ;;
    esac

    echo "${rid_os}-${rid_arch}"
}

append_path_marker() {
    profile_file="$1"
    [ -f "$profile_file" ] || touch "$profile_file"
    if grep -q "# >>> inver initialize >>>" "$profile_file" 2>/dev/null; then
        return 0
    fi

    {
        echo ""
        echo "# >>> inver initialize >>>"
        echo "export PATH=\"${INSTALL_DIR}:\$PATH\""
        echo "# <<< inver initialize <<<"
    } >> "$profile_file"
    echo "[Inver] Updated PATH in ${profile_file}"
}

mkdir -p "$INSTALL_DIR"
TARGET_BIN="${INSTALL_DIR}/inver"
TMP_BIN=""

cleanup() {
    if [ -n "$TMP_BIN" ] && [ -f "$TMP_BIN" ]; then
        rm -f "$TMP_BIN"
    fi
}
trap cleanup EXIT

if [ -n "$FROM_LOCAL" ]; then
    if [ -f "$FROM_LOCAL" ]; then
        SRC_BIN="$FROM_LOCAL"
    else
        SRC_BIN="${FROM_LOCAL%/}/inver"
    fi

    if [ ! -f "$SRC_BIN" ]; then
        echo "[Inver] Local binary not found: $SRC_BIN" >&2
        exit 1
    fi

    cp "$SRC_BIN" "$TARGET_BIN"
else
    if [ -z "$RELEASE_BASE_URL" ]; then
        echo "[Inver] Specify either --from-local <dir> or --release-url <url>." >&2
        exit 2
    fi

    RID="$(detect_rid)"
    DOWNLOAD_URL="${RELEASE_BASE_URL%/}/inver-${RID}"
    TMP_BIN="$(mktemp)"
    echo "[Inver] Downloading ${DOWNLOAD_URL} ..."
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL "$DOWNLOAD_URL" -o "$TMP_BIN"
    elif command -v wget >/dev/null 2>&1; then
        wget -qO "$TMP_BIN" "$DOWNLOAD_URL"
    else
        echo "[Inver] Neither curl nor wget is installed." >&2
        exit 1
    fi
    cp "$TMP_BIN" "$TARGET_BIN"
fi

chmod +x "$TARGET_BIN"

if [ "$SKIP_PATH" -eq 0 ]; then
    case ":${PATH}:" in
        *":${INSTALL_DIR}:"*) ;;
        *)
            case "${SHELL:-}" in
                */zsh) append_path_marker "${HOME}/.zshrc" ;;
                */bash) append_path_marker "${HOME}/.bashrc" ;;
                *) append_path_marker "${HOME}/.profile" ;;
            esac
            ;;
    esac
fi

VERSION_OUT="$("$TARGET_BIN" --version)"
echo "[Inver] Installed successfully: ${TARGET_BIN} (${VERSION_OUT})"
echo "[Inver] Next steps: run 'inver setup' and 'inver doctor'."
