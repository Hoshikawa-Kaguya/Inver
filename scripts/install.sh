#!/bin/sh
set -eu

DEFAULT_REPO_BASE_URL="https://github.com/Hoshikawa-Kaguya/Inver"

VERSION="${INVER_VERSION:-}"
FROM_LOCAL=""
RELEASE_BASE_URL="${INVER_RELEASE_BASE_URL:-}"
INSTALL_DIR="${INVER_INSTALL_DIR:-${HOME}/.local/bin}"
SKIP_PATH=0
RUN_SETUP=0
SKIP_SETUP=0

is_env_truthy() {
    case "${1:-}" in
        1|true|TRUE|yes|YES|on|ON) return 0 ;;
        *) return 1 ;;
    esac
}

if is_env_truthy "${INVER_SKIP_PATH:-}"; then
    SKIP_PATH=1
fi
if is_env_truthy "${INVER_SETUP:-}"; then
    RUN_SETUP=1
fi
if is_env_truthy "${INVER_SKIP_SETUP:-}"; then
    SKIP_SETUP=1
fi

while [ $# -gt 0 ]; do
    case "$1" in
        --version)
            VERSION="$2"
            shift 2
            ;;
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
        --setup)
            RUN_SETUP=1
            shift 1
            ;;
        --skip-setup)
            SKIP_SETUP=1
            shift 1
            ;;
        -h|--help)
            echo "Usage: install.sh [--version <vX.Y.Z>] [--from-local <dir-or-bin> | --release-url <base-url>] [--install-dir <dir>] [--skip-path] [--setup | --skip-setup]"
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

download_to_file() {
    url="$1"
    dest="$2"
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL "$url" -o "$dest"
    elif command -v wget >/dev/null 2>&1; then
        wget -qO "$dest" "$url"
    else
        echo "[Inver] Neither curl nor wget is installed." >&2
        exit 1
    fi
}

compute_sha256() {
    file_path="$1"
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$file_path" | awk '{print tolower($1)}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$file_path" | awk '{print tolower($1)}'
    else
        echo "[Inver] Neither sha256sum nor shasum is installed; cannot verify download integrity." >&2
        exit 1
    fi
}

extract_expected_sha256() {
    manifest_file="$1"
    asset_name="$2"
    awk -v target="$asset_name" '
        /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
        {
            hash = tolower($1)
            name = $2
            sub(/^\*/, "", name)
            sub(/^.*\//, "", name)
            if (tolower(name) == tolower(target) && length(hash) == 64) {
                print hash
                exit
            }
        }
    ' "$manifest_file"
}

resolve_release_base_url() {
    if [ -n "$RELEASE_BASE_URL" ]; then
        printf '%s\n' "${RELEASE_BASE_URL%/}"
        return 0
    fi

    if [ -z "$VERSION" ] || [ "$VERSION" = "latest" ] || [ "$VERSION" = "LATEST" ]; then
        printf '%s/releases/latest/download\n' "$DEFAULT_REPO_BASE_URL"
        return 0
    fi

    case "$VERSION" in
        v*) tag="$VERSION" ;;
        V*) tag="v${VERSION#V}" ;;
        *) tag="v${VERSION}" ;;
    esac
    printf '%s/releases/download/%s\n' "$DEFAULT_REPO_BASE_URL" "$tag"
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

resolve_config_path() {
    if [ -n "${INVER_CONFIG_PATH:-}" ]; then
        printf '%s\n' "$INVER_CONFIG_PATH"
        return 0
    fi

    if [ -n "${XDG_CONFIG_HOME:-}" ]; then
        printf '%s/inver/config.json\n' "${XDG_CONFIG_HOME%/}"
        return 0
    fi

    printf '%s/.config/inver/config.json\n' "$HOME"
}

mkdir -p "$INSTALL_DIR"
TARGET_BIN="${INSTALL_DIR}/inver"
STAGED_BIN="${INSTALL_DIR}/.inver.new.$$"
TMP_CHECKSUMS=""

cleanup() {
    if [ -n "$STAGED_BIN" ] && [ -f "$STAGED_BIN" ]; then
        rm -f "$STAGED_BIN"
    fi
    if [ -n "$TMP_CHECKSUMS" ] && [ -f "$TMP_CHECKSUMS" ]; then
        rm -f "$TMP_CHECKSUMS"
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

    cp "$SRC_BIN" "$STAGED_BIN"
else
    RID="$(detect_rid)"
    ASSET_NAME="inver-${RID}"
    EFFECTIVE_BASE="$(resolve_release_base_url)"
    CHECKSUM_URL="${EFFECTIVE_BASE}/SHA256SUMS.txt"
    DOWNLOAD_URL="${EFFECTIVE_BASE}/${ASSET_NAME}"

    TMP_CHECKSUMS="$(mktemp)"
    echo "[Inver] Fetching checksum manifest: ${CHECKSUM_URL}"
    download_to_file "$CHECKSUM_URL" "$TMP_CHECKSUMS"

    EXPECTED_HASH="$(extract_expected_sha256 "$TMP_CHECKSUMS" "$ASSET_NAME")"
    if [ -z "$EXPECTED_HASH" ]; then
        echo "[Inver] SHA256SUMS.txt does not contain an entry for '${ASSET_NAME}'. Installation aborted." >&2
        exit 1
    fi

    echo "[Inver] Downloading ${DOWNLOAD_URL} ..."
    download_to_file "$DOWNLOAD_URL" "$STAGED_BIN"

    ACTUAL_HASH="$(compute_sha256 "$STAGED_BIN")"
    if [ "$ACTUAL_HASH" != "$EXPECTED_HASH" ]; then
        echo "[Inver] SHA-256 verification failed for ${ASSET_NAME} (expected: ${EXPECTED_HASH}, actual: ${ACTUAL_HASH}). Installation aborted." >&2
        exit 1
    fi
    echo "[Inver] SHA-256 verified: ${ACTUAL_HASH}"
fi

chmod +x "$STAGED_BIN"
mv -f "$STAGED_BIN" "$TARGET_BIN"
STAGED_BIN=""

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

CONFIG_PATH="$(resolve_config_path)"
if [ -f "$CONFIG_PATH" ]; then
    echo "[Inver] Existing configuration preserved: ${CONFIG_PATH}"
    echo "[Inver] Run 'inver' to launch TUI or 'inver doctor' to verify environment."
    exit 0
fi

if [ "$SKIP_SETUP" -eq 1 ] || is_env_truthy "${CI:-}" || ! [ -r /dev/tty ] || ! [ -w /dev/tty ]; then
    echo "[Inver] Next steps: run 'inver setup', 'inver rules inject --agent all', and 'inver doctor'."
    exit 0
fi

SHOULD_RUN_SETUP="$RUN_SETUP"
if [ "$SHOULD_RUN_SETUP" -eq 0 ]; then
    printf '[Inver] No config.json found. Run interactive initialization now (inver setup)? [Y/n]: ' > /dev/tty
    IFS= read -r answer < /dev/tty || answer="n"
    case "$answer" in
        ""|y|Y|yes|YES) SHOULD_RUN_SETUP=1 ;;
        *) SHOULD_RUN_SETUP=0 ;;
    esac
fi

if [ "$SHOULD_RUN_SETUP" -eq 1 ]; then
    "$TARGET_BIN" setup < /dev/tty
    printf '[Inver] Bind global AI Agent rules & MCP now (inver rules inject --agent all)? [Y/n]: ' > /dev/tty
    IFS= read -r inject_answer < /dev/tty || inject_answer="n"
    case "$inject_answer" in
        ""|y|Y|yes|YES) "$TARGET_BIN" rules inject --agent all < /dev/tty ;;
    esac
    "$TARGET_BIN" doctor < /dev/tty
else
    echo "[Inver] Skipped initialization. Run 'inver setup' whenever you are ready."
fi
