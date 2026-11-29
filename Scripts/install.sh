#!/usr/bin/env bash
# install.sh - Install VibeRails (vb) on Linux/macOS
# Usage:
#   curl -fsSL https://github.com/robstokes857/vibe-rails/releases/latest/download/install.sh | bash
#   wget -qO-  https://github.com/robstokes857/vibe-rails/releases/latest/download/install.sh | bash
# The copy on main stays at raw.githubusercontent.com/.../main/Scripts/install.sh, which older
# VibeRails versions print, so keep it working.

set -euo pipefail

GITHUB_REPO="robstokes857/vibe-rails"
INSTALL_DIR="$HOME/.vibe_rails"
# Empty on main: install the latest release. The install.sh published with each release
# has its own tag stamped here by release.yml, so it installs exactly that release.
RELEASE_TAG=""

# Usage: install_model_assets <root> <Name> [optional]
# Extracts Models/<Name>/model.onnx.gz into models/<name>/, where the application loads it.
# "optional" skips a model that an older release does not carry instead of failing the install.
install_model_assets() {
    local root_dir="$1"
    local name="$2"
    local optional="${3:-}"
    local bundled_dir="$root_dir/Models/$name"
    local bundled_model_archive="$bundled_dir/model.onnx.gz"
    local bundled_vocab="$bundled_dir/vocab.txt"

    local runtime_dir
    runtime_dir="$root_dir/models/$(printf '%s' "$name" | tr '[:upper:]' '[:lower:]')"
    local runtime_model="$runtime_dir/model.onnx"
    local runtime_vocab="$runtime_dir/vocab.txt"

    if [ ! -f "$bundled_model_archive" ]; then
        if [ "$optional" = "optional" ]; then
            echo -e "${YELLOW}This release has no $name model; skipping.${NC}"
            return 0
        fi
        echo -e "${RED}Error: Bundled $name model archive not found at $bundled_model_archive. The release package is incomplete.${NC}" >&2
        exit 1
    fi
    if [ ! -f "$bundled_vocab" ]; then
        echo -e "${RED}Error: Bundled $name vocab not found at $bundled_vocab. The release package is incomplete.${NC}" >&2
        exit 1
    fi

    mkdir -p "$runtime_dir"

    if [ ! -f "$runtime_vocab" ] || ! cmp -s "$bundled_vocab" "$runtime_vocab"; then
        echo -e "${CYAN}Installing $name vocab...${NC}"
        cp "$bundled_vocab" "$runtime_vocab"
    fi

    require_cmd gzip
    # Subshell trap owns only this temporary file; failed decompression preserves the model.
    (
        local staged
        staged=$(mktemp "$runtime_dir/.model.XXXXXX")
        trap 'rm -f "$staged"' EXIT
        gzip -dc "$bundled_model_archive" > "$staged" || exit 1
        if [ ! -f "$runtime_model" ] || ! cmp -s "$staged" "$runtime_model"; then
            mv -f "$staged" "$runtime_model"
        fi
    ) || return 1
    rm -f "$bundled_dir/model.onnx.gz" "$bundled_dir/model.onnx.zip" "$bundled_dir/model.onnx.br" \
        "$runtime_dir/model.onnx.gz" "$runtime_dir/model.onnx.zip" "$runtime_dir/model.onnx.br"

    echo -e "${GREEN}$name model assets installed to $runtime_dir${NC}"
}

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
CYAN='\033[0;36m'
MAGENTA='\033[0;35m'
NC='\033[0m' # No Color

echo -e "${MAGENTA}"
cat << 'EOF'

  ╦  ╦╦╔╗ ╔═╗  ╦═╗╔═╗╦╦  ╔═╗  ╦╔╗╔╔═╗╔╦╗╔═╗╦  ╦  ╔═╗╦═╗
  ╚╗╔╝║╠╩╗║╣   ╠╦╝╠═╣║║  ╚═╗  ║║║║╚═╗ ║ ╠═╣║  ║  ║╣ ╠╦╝
   ╚╝ ╩╚═╝╚═╝  ╩╚═╩ ╩╩╩═╝╚═╝  ╩╝╚╝╚═╝ ╩ ╩ ╩╩═╝╩═╝╚═╝╩╚═

EOF
echo -e "${NC}"

require_cmd() {
    local cmd="$1"
    if ! command -v "$cmd" &> /dev/null; then
        echo -e "${RED}Error: Required command '$cmd' not found.${NC}"
        exit 1
    fi
}

download_to_file() {
    local url="$1"
    local output="$2"

    if command -v curl &> /dev/null; then
        curl -fsSL "$url" -o "$output"
        return
    fi

    if command -v wget &> /dev/null; then
        wget -q -O "$output" "$url"
        return
    fi

    echo -e "${RED}Error: Neither 'curl' nor 'wget' is installed.${NC}"
    exit 1
}

fetch_text() {
    local url="$1"

    if command -v curl &> /dev/null; then
        curl -fsSL -H "User-Agent: VibeRails-Installer" "$url"
        return
    fi

    if command -v wget &> /dev/null; then
        wget -qO- --header="User-Agent: VibeRails-Installer" "$url"
        return
    fi

    echo -e "${RED}Error: Neither 'curl' nor 'wget' is installed.${NC}"
    exit 1
}

sha256_file() {
    local file="$1"

    if command -v sha256sum &> /dev/null; then
        sha256sum "$file" | awk '{print tolower($1)}'
        return
    fi

    if command -v shasum &> /dev/null; then
        shasum -a 256 "$file" | awk '{print tolower($1)}'
        return
    fi

    echo -e "${RED}Error: Neither 'sha256sum' nor 'shasum' is installed.${NC}"
    exit 1
}

validate_release_payload() {
    local root_dir="$1"
    local binary_name="$2"
    local model_archive_name="$3"
    local relative_path
    local entry
    local entry_name
    local entry_name_lower

    local required_files=(
        "$binary_name"
        "appsettings.json"
        "wwwroot/index.html"
        "Models/BertV2/$model_archive_name"
        "Models/BertV2/vocab.txt"
        "scripts/pre-commit-hook.sh"
        "scripts/commit-msg-hook.sh"
    )

    case "$OS_TYPE" in
        linux)
            required_files+=("libonnxruntime.so" "libe_sqlite3.so" "vec0.so")
            ;;
        macos)
            required_files+=("libonnxruntime.dylib" "libe_sqlite3.dylib" "vec0.dylib")
            ;;
        *)
            echo -e "${RED}Error: Cannot validate native libraries for unsupported platform '$OS_TYPE'.${NC}" >&2
            return 1
            ;;
    esac

    for relative_path in "${required_files[@]}"; do
        if [ ! -f "$root_dir/$relative_path" ]; then
            echo -e "${RED}Error: Release package is incomplete: required file '$relative_path' is missing. The existing installation was not changed.${NC}" >&2
            return 1
        fi
    done

    # The payload is overlaid into ~/.vibe_rails. Refuse an archive that
    # accidentally contains known user-owned roots before it can overwrite them.
    # Compare the archive's actual entry spelling so bundled `Models/` remains
    # distinct from runtime `models/`, even on case-insensitive macOS volumes.
    for entry in "$root_dir"/*; do
        if [ ! -e "$entry" ] && [ ! -L "$entry" ]; then
            continue
        fi
        entry_name=${entry##*/}
        entry_name_lower=$(printf '%s' "$entry_name" | tr '[:upper:]' '[:lower:]')
        if [ "$entry_name" = "Models" ]; then
            continue
        fi
        case "$entry_name_lower" in
            config.json|envs|history|logs|models|sandboxes|state.db|state.db-*)
                echo -e "${RED}Error: Release package contains protected user-data path '$entry_name'. The existing installation was not changed.${NC}" >&2
                return 1
                ;;
        esac
    done
}

validate_install_target() {
    local owner_uid
    local current_uid

    if [ -L "$INSTALL_DIR" ]; then
        echo -e "${RED}Error: Installation target must not be a symlink: $INSTALL_DIR${NC}" >&2
        return 1
    fi
    if [ -e "$INSTALL_DIR" ] && [ ! -d "$INSTALL_DIR" ]; then
        echo -e "${RED}Error: Installation target exists but is not a directory: $INSTALL_DIR${NC}" >&2
        return 1
    fi
    if [ ! -d "$INSTALL_DIR" ]; then
        return 0
    fi

    current_uid=$(id -u)
    case "$OS_TYPE" in
        linux) owner_uid=$(stat -c '%u' "$INSTALL_DIR") ;;
        macos) owner_uid=$(stat -f '%u' "$INSTALL_DIR") ;;
        *)
            echo -e "${RED}Error: Cannot validate installation ownership for '$OS_TYPE'.${NC}" >&2
            return 1
            ;;
    esac
    if [ "$owner_uid" != "$current_uid" ]; then
        echo -e "${RED}Error: Installation target must be owned by the current user: $INSTALL_DIR${NC}" >&2
        return 1
    fi
}

json_boolean_is_true() {
    local json="$1"
    local property_name="$2"
    grep -Eq "\"${property_name}\"[[:space:]]*:[[:space:]]*true" <<<"$json"
}

json_string_value() {
    local json="$1"
    local property_name="$2"
    printf '%s' "$json" |
        sed -n "s/.*\"${property_name}\"[[:space:]]*:[[:space:]]*\"\([^\"]*\)\".*/\1/p" |
        head -1
}

assert_no_destination_links() {
    local payload_dir="$1"
    local install_dir="$2"
    local entry relative destination

    # cp -R overlays THROUGH an existing symlink at any payload-shadowed path (e.g. a planted
    # 'wwwroot' link would redirect application files into another directory). Refuse to copy
    # while any such link exists.
    while IFS= read -r -d '' entry; do
        relative="${entry#"$payload_dir"/}"
        destination="$install_dir/$relative"
        if [ -L "$destination" ]; then
            echo -e "${RED}Error: Refusing to overlay through a symlink at '$destination'. Remove the link and retry; no application files were replaced.${NC}" >&2
            return 1
        fi
    done < <(find "$payload_dir" -mindepth 1 -print0)
}

# Detect OS
OS="$(uname -s)"
ARCH="$(uname -m)"
case "$OS" in
    Linux*)  OS_TYPE="linux" ;;
    Darwin*) OS_TYPE="macos" ;;
    *)       echo -e "${RED}Error: Unsupported operating system: $OS${NC}"; exit 1 ;;
esac

# Resolve release asset name by OS + arch
case "$OS_TYPE:$ARCH" in
    linux:x86_64|linux:amd64)
        ASSET_NAME="vb-linux-x64.tar.gz"
        ;;
    macos:x86_64|macos:amd64)
        echo -e "${RED}Error: Intel Macs are no longer supported.${NC}"
        echo -e "${YELLOW}VibeRails requires Apple Silicon on macOS. The upstream ONNX Runtime${NC}"
        echo -e "${YELLOW}no longer ships a macOS x86_64 build, so semantic search cannot run.${NC}"
        echo -e "${YELLOW}The last Intel Mac release is v1.10.0.${NC}"
        exit 1
        ;;
    macos:arm64|macos:aarch64)
        ASSET_NAME="vb-osx-arm64.tar.gz"
        ;;
    *)
        echo -e "${RED}Error: Unsupported platform: $OS_TYPE/$ARCH${NC}"
        echo -e "${YELLOW}Supported targets: linux-x64, osx-arm64${NC}"
        exit 1
        ;;
esac

echo -e "${CYAN}Detected platform: $OS_TYPE/$ARCH${NC}"
echo -e "${CYAN}Using asset: $ASSET_NAME${NC}"

# Check required tools
require_cmd tar
if ! command -v curl &> /dev/null && ! command -v wget &> /dev/null; then
    echo -e "${RED}Error: Either 'curl' or 'wget' is required.${NC}"
    exit 1
fi

# Get release info
if [ -n "$RELEASE_TAG" ]; then
    echo -e "${CYAN}Fetching release $RELEASE_TAG...${NC}"
    RELEASE_URL="https://api.github.com/repos/$GITHUB_REPO/releases/tags/$RELEASE_TAG"
else
    echo -e "${CYAN}Fetching latest release...${NC}"
    RELEASE_URL="https://api.github.com/repos/$GITHUB_REPO/releases/latest"
fi

RELEASE_JSON=$(fetch_text "$RELEASE_URL") || {
    echo -e "${RED}Error: Could not fetch release info. Check your internet connection.${NC}"
    exit 1
}

VERSION=$(echo "$RELEASE_JSON" | grep -o '"tag_name": *"[^"]*"' | head -1 | cut -d'"' -f4)
echo -e "${GREEN}Version: $VERSION${NC}"

# Extract download URLs
TAR_URL=$(echo "$RELEASE_JSON" | grep -o "\"browser_download_url\": *\"[^\"]*$ASSET_NAME\"" | cut -d'"' -f4)
CHECKSUM_URL=$(echo "$RELEASE_JSON" | grep -o "\"browser_download_url\": *\"[^\"]*$ASSET_NAME.sha256\"" | cut -d'"' -f4)

if [ -z "$TAR_URL" ]; then
    echo -e "${RED}Error: Could not find $ASSET_NAME in release assets.${NC}"
    exit 1
fi

# Fail closed: without the published checksum the installer would extract and execute an
# unverified download. A release missing its .sha256 asset is a broken release.
if [ -z "$CHECKSUM_URL" ]; then
    echo -e "${RED}Error: Could not find $ASSET_NAME.sha256 in release assets. Refusing to install an unverified download.${NC}"
    exit 1
fi

# Create a private, random staging directory. The archive is fully extracted and
# validated here before the live installation is touched.
TEMP_ROOT="${TMPDIR:-/tmp}"
TEMP_DIR=$(mktemp -d "$TEMP_ROOT/vibe_rails_install.XXXXXXXX")
chmod 700 "$TEMP_DIR"
PAYLOAD_DIR="$TEMP_DIR/payload"
mkdir -m 700 "$PAYLOAD_DIR"


cleanup() {
    local exit_code="$1"
    if [ -n "${TEMP_DIR:-}" ] && [ -d "$TEMP_DIR" ]; then
        rm -rf -- "$TEMP_DIR"
    fi
    trap - EXIT
    exit "$exit_code"
}
trap 'cleanup $?' EXIT

# Download files
TAR_PATH="$TEMP_DIR/$ASSET_NAME"
CHECKSUM_PATH="$TEMP_DIR/$ASSET_NAME.sha256"

echo -e "${CYAN}Downloading $ASSET_NAME...${NC}"
download_to_file "$TAR_URL" "$TAR_PATH"

echo -e "${CYAN}Downloading checksum...${NC}"
download_to_file "$CHECKSUM_URL" "$CHECKSUM_PATH"

# Verify checksum (mandatory: the asset's presence was asserted before downloading)
echo -e "${CYAN}Verifying checksum...${NC}"
EXPECTED_HASH=$(cut -d' ' -f1 "$CHECKSUM_PATH" | tr '[:upper:]' '[:lower:]')
ACTUAL_HASH=$(sha256_file "$TAR_PATH")

if [ "$EXPECTED_HASH" != "$ACTUAL_HASH" ]; then
    echo -e "${RED}Error: Checksum verification failed!${NC}"
    echo -e "${RED}Expected: $EXPECTED_HASH${NC}"
    echo -e "${RED}Actual:   $ACTUAL_HASH${NC}"
    exit 1
fi
echo -e "${GREEN}Checksum verified!${NC}"

echo -e "${CYAN}Extracting release into private staging...${NC}"
tar -xzf "$TAR_PATH" -C "$PAYLOAD_DIR"
validate_release_payload "$PAYLOAD_DIR" "vb" "model.onnx.gz"
validate_install_target
chmod +x "$PAYLOAD_DIR/vb"
echo -e "${GREEN}Release payload validated.${NC}"

# Overlay release files without deleting ~/.vibe_rails, which also contains
# state.db, environments, logs, models, sandboxes, and user scripts.
if [ ! -d "$INSTALL_DIR" ]; then
    mkdir -m 700 "$INSTALL_DIR"
fi
validate_install_target
assert_no_destination_links "$PAYLOAD_DIR" "$INSTALL_DIR"
echo -e "${CYAN}Installing application files to $INSTALL_DIR...${NC}"
cp -R "$PAYLOAD_DIR"/. "$INSTALL_DIR"/

install_model_assets "$INSTALL_DIR" BertV2
# Search re-ranking (VIBE-258). Without it, search keeps its hybrid order.
install_model_assets "$INSTALL_DIR" Reranker optional

# Make binary executable
chmod +x "$INSTALL_DIR/vb"

# Add to PATH in shell rc files. Pass "create" as the second argument to create
# the rc file when it does not exist yet. Append, as install.ps1 does: ~/.vibe_rails is
# user-writable application data, so it must never shadow system commands.
add_to_path() {
    local rc_file="$1"
    local create="${2:-}"
    local export_line='export PATH="$PATH:$HOME/.vibe_rails"'

    if [ ! -f "$rc_file" ] && [ "$create" = "create" ]; then
        touch "$rc_file"
    fi

    if [ -f "$rc_file" ]; then
        if ! grep -q ".vibe_rails" "$rc_file"; then
            echo "" >> "$rc_file"
            echo "# VibeRails" >> "$rc_file"
            echo "$export_line" >> "$rc_file"
            echo -e "${GREEN}Added to $rc_file${NC}"
        else
            echo -e "${GREEN}$rc_file already configured${NC}"
        fi
    fi
}

echo -e "${CYAN}Configuring PATH...${NC}"

# The login shell's rc file must exist: a fresh macOS account runs zsh with no
# ~/.zshrc, and skipping missing files left vb off PATH entirely.
case "$(basename "${SHELL:-}")" in
    zsh)  LOGIN_RC="$HOME/.zshrc" ;;
    bash)
        if [ "$OS_TYPE" = "macos" ]; then
            LOGIN_RC="$HOME/.bash_profile"
        else
            LOGIN_RC="$HOME/.bashrc"
        fi
        ;;
    *)    LOGIN_RC="$HOME/.profile" ;;
esac
add_to_path "$LOGIN_RC" create

# Add to common shell rc files
add_to_path "$HOME/.bashrc"
add_to_path "$HOME/.zshrc"
add_to_path "$HOME/.zprofile"

# Also try profile files for login shells
if [ -f "$HOME/.profile" ] && ! grep -q ".vibe_rails" "$HOME/.profile" 2>/dev/null; then
    add_to_path "$HOME/.profile"
fi

echo ""
echo -e "${GREEN}Installation complete!${NC}"
echo ""
echo -e "${CYAN}Installed to: $INSTALL_DIR${NC}"
echo ""
echo -e "${YELLOW}To get started, either:${NC}"
echo -e "  1. Open a NEW terminal, or"
echo -e "  2. Run: ${NC}source $LOGIN_RC${NC}"
echo ""
echo -e "${YELLOW}Then run:${NC}"
echo -e "  vb --help"
echo ""
