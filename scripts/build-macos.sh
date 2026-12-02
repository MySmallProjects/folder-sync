#!/usr/bin/env bash
set -euo pipefail

# Build and package FolderSyncEr Client App for macOS (.app bundle)
# Works on macOS natively and via cross-compilation from Linux.
#
# Usage:
#   ./scripts/build-macos.sh                    # Builds osx-arm64 (Apple Silicon), self-contained
#   ./scripts/build-macos.sh --rid=osx-x64      # Builds osx-x64 (Intel Mac), self-contained
#   ./scripts/build-macos.sh --all              # Builds both osx-arm64 and osx-x64
#   ./scripts/build-macos.sh --framework-dependent --no-restore

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CSPROJ="$ROOT_DIR/src/FolderSyncEr.Client.App/FolderSyncEr.Client.App.csproj"
SELF_CONTAINED="true"
NO_RESTORE_ARG=""
RIDS=()

for arg in "$@"; do
    case "$arg" in
        --self-contained)
            SELF_CONTAINED="true"
            ;;
        --framework-dependent)
            SELF_CONTAINED="false"
            ;;
        --rid=*)
            RIDS+=("${arg#*=}")
            ;;
        --all)
            RIDS=("osx-arm64" "osx-x64")
            ;;
        --no-restore)
            NO_RESTORE_ARG="--no-restore"
            ;;
        -h|--help)
            sed -n '3,12p' "$0"
            exit 0
            ;;
        *)
            echo "Unknown argument: $arg" >&2
            exit 1
            ;;
    esac
done

if [ ${#RIDS[@]} -eq 0 ]; then
    RIDS=("osx-arm64")
fi

get_client_version() {
    local major minor build
    major=$(grep '<VersionMajor>' "$CSPROJ" | sed -E 's/.*<VersionMajor>([0-9]+)<\/VersionMajor>.*/\1/')
    minor=$(grep '<VersionMinor>' "$CSPROJ" | sed -E 's/.*<VersionMinor>([0-9]+)<\/VersionMinor>.*/\1/')
    build=$(tr -d '[:space:]' < "$ROOT_DIR/build.client.version")
    echo "${major:-1}.${minor:-0}.${build:-0}"
}

build_for_rid() {
    local rid="$1"
    local skip_increment="$2"
    local dist_dir="$ROOT_DIR/dist/$rid"
    local publish_dir="$dist_dir/client-publish"
    local app_bundle="$dist_dir/FolderSyncEr.app"
    local contents_dir="$app_bundle/Contents"
    local macos_dir="$contents_dir/MacOS"
    local resources_dir="$contents_dir/Resources"

    echo ""
    echo "==> Building FolderSyncEr Client for macOS ($rid) [Self-Contained: $SELF_CONTAINED]..."
    rm -rf "$dist_dir"
    mkdir -p "$publish_dir" "$macos_dir" "$resources_dir"

    local extra_props=()
    if [ "$skip_increment" = "true" ]; then
        extra_props+=("-p:SkipAutoIncrementVersion=true")
    fi

    dotnet publish "$CSPROJ" \
        -c Release \
        -r "$rid" \
        --self-contained "$SELF_CONTAINED" \
        $NO_RESTORE_ARG \
        "${extra_props[@]}" \
        -o "$publish_dir"

    local version
    version="$(get_client_version)"

    # Copy published binaries and native libraries into Contents/MacOS
    cp -R "$publish_dir/"* "$macos_dir/"
    chmod +x "$macos_dir/FolderSyncEr.Client.App"

    # Copy icon (and build .icns if running on macOS with sips + iconutil)
    local icon_png="$ROOT_DIR/src/FolderSyncEr.Client.App/Assets/icon.png"
    local icon_file_entry="icon.png"
    cp "$icon_png" "$resources_dir/icon.png"

    if command -v sips >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
        echo "==> Generating AppIcon.icns..."
        local iconset_dir="$dist_dir/AppIcon.iconset"
        mkdir -p "$iconset_dir"
        for size in 16 32 128 256 512; do
            sips -z "$size" "$size" "$icon_png" --out "$iconset_dir/icon_${size}x${size}.png" >/dev/null
            local doubled=$((size * 2))
            sips -z "$doubled" "$doubled" "$icon_png" --out "$iconset_dir/icon_${size}x${size}@2x.png" >/dev/null
        done
        if iconutil -c icns "$iconset_dir" -o "$resources_dir/AppIcon.icns"; then
            icon_file_entry="AppIcon.icns"
        fi
        rm -rf "$iconset_dir"
    fi

    # Write Info.plist
    cat << EOF > "$contents_dir/Info.plist"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>FolderSyncEr</string>
    <key>CFBundleDisplayName</key>
    <string>FolderSyncEr</string>
    <key>CFBundleIdentifier</key>
    <string>com.foldersyncer.client</string>
    <key>CFBundleVersion</key>
    <string>${version}</string>
    <key>CFBundleShortVersionString</key>
    <string>${version}</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleExecutable</key>
    <string>FolderSyncEr.Client.App</string>
    <key>CFBundleIconFile</key>
    <string>${icon_file_entry}</string>
    <key>LSMinimumSystemVersion</key>
    <string>12.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
</dict>
</plist>
EOF

    # Apply ad-hoc code signature when building on macOS
    if command -v codesign >/dev/null 2>&1; then
        echo "==> Applying ad-hoc macOS code signature..."
        codesign --force --deep --sign - "$app_bundle"
    fi

    # Package as .tar.gz (preserves executable permissions across platforms)
    local tarball="$ROOT_DIR/dist/FolderSyncEr-Client-${rid}-${version}.tar.gz"
    echo "==> Creating archive: $tarball"
    tar -czf "$tarball" -C "$dist_dir" "FolderSyncEr.app"

    echo "==> macOS package built successfully:"
    echo "    App Bundle: $app_bundle"
    echo "    Archive:    $tarball"
}

first="true"
for rid in "${RIDS[@]}"; do
    if [ "$first" = "true" ]; then
        build_for_rid "$rid" "false"
        first="false"
    else
        build_for_rid "$rid" "true"
    fi
done

echo ""
echo "Note for first launch on macOS (unsigned builds):"
echo "  1. Extract the .tar.gz and move FolderSyncEr.app into /Applications"
echo "  2. If Gatekeeper blocks launch, run: xattr -cr /Applications/FolderSyncEr.app"
echo "     (or right-click FolderSyncEr.app -> Open)"
