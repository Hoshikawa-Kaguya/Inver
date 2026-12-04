#!/bin/sh
set -eu

INSTALL_DIR="${HOME}/.local/bin"
SKIP_PATH=0

while [ $# -gt 0 ]; do
    case "$1" in
        --install-dir)
            INSTALL_DIR="$2"
            shift 2
            ;;
        --skip-path)
            SKIP_PATH=1
            shift 1
            ;;
        -h|--help)
            echo "Usage: uninstall.sh [--install-dir <dir>] [--skip-path]"
            exit 0
            ;;
        *)
            echo "[Inver] Unknown option: $1" >&2
            exit 2
            ;;
    esac
done

TARGET_BIN="${INSTALL_DIR}/inver"
if [ -f "$TARGET_BIN" ]; then
    rm -f "$TARGET_BIN"
    echo "[Inver] Removed binary: ${TARGET_BIN}"
else
    echo "[Inver] Binary not found: ${TARGET_BIN}"
fi

strip_marker_block() {
    profile_file="$1"
    [ -f "$profile_file" ] || return 0
    grep -q "# >>> inver initialize >>>" "$profile_file" 2>/dev/null || return 0

    tmp_file="$(mktemp)"
    awk '
        /^# >>> inver initialize >>>$/ { skip = 1; next }
        /^# <<< inver initialize <<<$/ { skip = 0; next }
        !skip { print }
    ' "$profile_file" > "$tmp_file"
    mv "$tmp_file" "$profile_file"
    echo "[Inver] Removed PATH block from ${profile_file}"
}

if [ "$SKIP_PATH" -eq 0 ]; then
    strip_marker_block "${HOME}/.zshrc"
    strip_marker_block "${HOME}/.bashrc"
    strip_marker_block "${HOME}/.profile"
fi

echo "[Inver] Uninstall complete. Your Vault data and config.json were preserved."
