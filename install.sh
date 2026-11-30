#!/bin/sh
# remote-fs installer.
#
#   curl -fsSL https://github.com/gggtttfff/remote-fs/releases/latest/download/remote-fs-install.sh | sh
#
# Environment overrides:
#   REMOTE_FS_VERSION      release tag to install, default: latest
#   REMOTE_FS_INSTALL_DIR  target directory, default: $HOME/.local/bin
#
# NOTE: keep this file ASCII only. Some shells run it with a non UTF-8 locale.

set -eu

REPOSITORY="gggtttfff/remote-fs"
VERSION="${REMOTE_FS_VERSION:-latest}"
INSTALL_DIR="${REMOTE_FS_INSTALL_DIR:-$HOME/.local/bin}"

fail() {
    echo "remote-fs install failed: $1" >&2
    exit 1
}

detect_platform() {
    kernel=$(uname -s)
    case "$kernel" in
        Linux) platform="linux" ;;
        Darwin) platform="macos" ;;
        *) fail "unsupported system: $kernel" ;;
    esac

    machine=$(uname -m)
    case "$machine" in
        x86_64 | amd64) architecture="x64" ;;
        arm64 | aarch64) architecture="arm64" ;;
        *) fail "unsupported architecture: $machine" ;;
    esac
}

resolve_version() {
    [ "$VERSION" = "latest" ] || return 0
    command -v curl >/dev/null 2>&1 || fail "curl is required"
    release_json=$(curl -fsSL "https://api.github.com/repos/$REPOSITORY/releases/latest") \
        || fail "cannot reach the GitHub API"
    resolved=$(printf '%s' "$release_json" \
        | grep -m1 '"tag_name"' \
        | sed -e 's/.*"tag_name":[[:space:]]*"\([^"]*\)".*/\1/')
    [ -n "$resolved" ] || fail "cannot read the latest release tag"
    VERSION="$resolved"
}

download_asset() {
    asset="remote-fs-${platform}-${architecture}.zip"
    url="https://github.com/$REPOSITORY/releases/download/$VERSION/$asset"
    command -v curl >/dev/null 2>&1 || fail "curl is required"
    echo "Downloading $asset ($VERSION)"
    curl -fsSL "$url" -o "$work_dir/$asset" || fail "cannot download $url"
}

extract_asset() {
    mkdir -p "$work_dir/out"
    if command -v unzip >/dev/null 2>&1; then
        unzip -q "$work_dir/$asset" -d "$work_dir/out" || fail "cannot unpack $asset"
    elif command -v python3 >/dev/null 2>&1; then
        python3 -c "import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extractall(sys.argv[2])" \
            "$work_dir/$asset" "$work_dir/out" || fail "cannot unpack $asset"
    else
        fail "unzip or python3 is required"
    fi
}

install_binary() {
    source_binary=""
    for candidate in "$work_dir"/out/remote-fs "$work_dir"/out/RemoteFs "$work_dir"/out/remote-fs.exe; do
        if [ -f "$candidate" ]; then
            source_binary="$candidate"
            break
        fi
    done
    [ -n "$source_binary" ] || fail "the archive does not contain the remote-fs executable"

    mkdir -p "$INSTALL_DIR" || fail "cannot create $INSTALL_DIR"
    cp "$source_binary" "$INSTALL_DIR/remote-fs" || fail "cannot write $INSTALL_DIR/remote-fs"
    chmod 0755 "$INSTALL_DIR/remote-fs" || fail "cannot make $INSTALL_DIR/remote-fs executable"
}

print_result() {
    echo "Installed remote-fs $VERSION to $INSTALL_DIR/remote-fs"
    "$INSTALL_DIR/remote-fs" version || true
    case ":$PATH:" in
        *":$INSTALL_DIR:"*) ;;
        *) echo "Add it to PATH: export PATH=\"$INSTALL_DIR:\$PATH\"" ;;
    esac
}

work_dir=$(mktemp -d 2>/dev/null || mktemp -d -t remote-fs)
trap 'rm -rf "$work_dir"' EXIT INT TERM

detect_platform
resolve_version
download_asset
extract_asset
install_binary
print_result
