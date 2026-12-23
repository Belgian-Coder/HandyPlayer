#!/bin/bash
# Publish HandyPlayer for macOS ARM64 (self-contained, no .NET required)

# All paths below are repo-relative; work from any current directory.
cd "$(dirname "$0")" || exit 1
. ./harness-env.sh || exit 1

CONFIGURATION="${1:-Release}"
APP_NAME="HandyPlayer"
RID="osx-arm64"
handy_release_begin "$RID" || exit 1
PUBLISH_DIR="$RELEASE_ROOT/$RID"
APP_BUNDLE="$RELEASE_ROOT/$APP_NAME.app"
CSPROJ="src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj"

# Read version from csproj (sed works on both GNU and BSD/macOS)
VERSION=$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$CSPROJ" | head -1)
[ -n "$VERSION" ] || { echo "ERROR: could not read <Version> from $CSPROJ"; exit 1; }
ARCHIVE_NAME="$APP_NAME-$VERSION-mac-arm64"

echo "========================================="
echo "Building $APP_NAME v$VERSION for macOS ARM64"
echo "========================================="

# PREBUILT_DIR: optional folder with an osx-arm64 publish produced elsewhere (e.g. cross-published on
# Windows with: dotnet publish src/HandyPlaylistPlayer.App -c Release -r osx-arm64 --self-contained -o <dir>).
# Then only bundling/signing/packaging runs here and no .NET SDK is needed on the Mac.
if [ -n "$PREBUILT_DIR" ]; then
    echo "Using prebuilt publish output: $PREBUILT_DIR"
    PUBLISH_DIR="$PREBUILT_DIR"
    KEEP_PUBLISH_DIR=1
else
    # Publish self-contained
    RESTORE_ARGS=()
    [ "${HANDY_NO_RESTORE:-0}" = 1 ] && RESTORE_ARGS=(--no-restore)
    dotnet publish src/HandyPlaylistPlayer.App \
        -c "$CONFIGURATION" \
        -r "$RID" \
        --self-contained \
        "-maxcpucount:$HANDY_MAX_PARALLELISM" \
        -p:RestoreDisableParallel=true \
        -o "$PUBLISH_DIR" "${RESTORE_ARGS[@]}"

    if [ $? -ne 0 ]; then
        echo "ERROR: dotnet publish failed!"
        exit 1
    fi
fi

echo ""
echo "--- Creating .app bundle ---"

# Create .app bundle structure
mkdir -p "$APP_BUNDLE/Contents/MacOS"
mkdir -p "$APP_BUNDLE/Contents/Resources"

# Copy published files into the bundle
cp -R "$PUBLISH_DIR/"* "$APP_BUNDLE/Contents/MacOS/" || { echo "ERROR: copying the app failed"; exit 1; }
chmod +x "$APP_BUNDLE/Contents/MacOS/$APP_NAME" || { echo "ERROR: $APP_NAME is missing from the publish output"; exit 1; }
[ -f "$APP_BUNDLE/Contents/MacOS/$APP_NAME.dll" ] || { echo "ERROR: $APP_NAME.dll is missing from the publish output"; exit 1; }
[ -f "$APP_BUNDLE/Contents/MacOS/createdump" ] && chmod +x "$APP_BUNDLE/Contents/MacOS/createdump"

# --- Bundle libmpv and ALL its dependencies from Homebrew ---
# A shell that is not a login shell can have no brew in its PATH.
BREW_PREFIX=$(brew --prefix 2>/dev/null || /opt/homebrew/bin/brew --prefix 2>/dev/null || echo "")
MACOS_DIR="$APP_BUNDLE/Contents/MacOS"

if [ -n "$BREW_PREFIX" ] && [ -f "$BREW_PREFIX/lib/libmpv.2.dylib" ]; then
    echo ""
    echo "--- Bundling libmpv and dependencies ---"

    # Use an iterative queue approach (avoids subshell issues with pipe+recursion)
    QUEUE_FILE=$(mktemp)
    DONE_FILE=$(mktemp)
    BUNDLED=0

    # Seed the queue with libmpv
    echo "$BREW_PREFIX/lib/libmpv.2.dylib" > "$QUEUE_FILE"

    while [ -s "$QUEUE_FILE" ]; do
        # Take the next library from the queue
        NEXT_QUEUE=$(mktemp)

        while IFS= read -r src; do
            name=$(basename "$src")
            dest="$MACOS_DIR/$name"

            # Skip if already processed
            if grep -Fqx "$name" "$DONE_FILE" 2>/dev/null; then
                continue
            fi
            echo "$name" >> "$DONE_FILE"

            # Copy the library
            echo "  Bundling: $name"
            cp "$src" "$dest" || { echo "ERROR: copying $src failed"; exit 1; }
            chmod 644 "$dest"
            BUNDLED=$((BUNDLED + 1))

            # Set its install name to @executable_path/
            install_name_tool -id "@executable_path/$name" "$dest" || { echo "ERROR: naming $name failed"; exit 1; }

            # Find Homebrew dependencies and queue them
            otool -L "$dest" | tail -n +2 | sed 's/^[[:space:]]*//; s/ (compatibility version.*//' > "$MACOS_DIR/_deps_tmp" 2>/dev/null
            while IFS= read -r dep; do
                case "$dep" in
                    "$BREW_PREFIX"/*|/opt/homebrew/*|/usr/local/Cellar/*|/usr/local/opt/*|/usr/local/lib/*)
                        dep_name=$(basename "$dep")
                        # Fix the reference to use @executable_path
                        install_name_tool -change "$dep" "@executable_path/$dep_name" "$dest" || { echo "ERROR: $name still needs $dep"; exit 1; }
                        # Queue this dependency if not yet processed and file exists
                        if ! grep -Fqx "$dep_name" "$DONE_FILE" 2>/dev/null && [ -f "$dep" ]; then
                            echo "$dep" >> "$NEXT_QUEUE"
                        fi
                        ;;
                esac
            done < "$MACOS_DIR/_deps_tmp"
            rm -f "$MACOS_DIR/_deps_tmp"

        done < "$QUEUE_FILE"

        mv "$NEXT_QUEUE" "$QUEUE_FILE"
    done

    rm -f "$QUEUE_FILE" "$DONE_FILE"
    echo "  Bundled $BUNDLED libraries total"
else
    echo "ERROR: Homebrew libmpv not found, and the app plays nothing without it. Install it with: brew install mpv"
    exit 1
fi

# Every library that a library needs must be in the bundle: on another Mac there is no Homebrew.
MISSING=0
for f in "$MACOS_DIR"/*; do
    [ -f "$f" ] || continue
    file -b "$f" | grep -q '^Mach-O' || continue
    while IFS= read -r dep; do
        case "$dep" in
            /usr/lib/*|/System/*) continue ;;
            @*) [ -f "$MACOS_DIR/$(basename "$dep")" ] && continue ;;
        esac
        [ "$(basename "$dep")" = "$(basename "$f")" ] && continue
        echo "ERROR: $(basename "$f") needs $dep, which is not in the app"
        MISSING=1
    # Without its own name (-D). A library for two processor types has a line without a tab for each of them.
    done < <(otool -L "$f" | grep '^[[:space:]]' | sed 's/^[[:space:]]*//; s/ (compatibility version.*//' \
        | grep -vxF -f <(otool -D "$f" | grep -v ':$'; echo "-"))
done
[ "$MISSING" = 0 ] || exit 1
echo "  Every needed library is in the app"

# Ad-hoc sign every native binary (required on Apple Silicon). install_name_tool invalidates the
# signatures of the bundled Homebrew libraries, and not all of them end in .dylib (e.g. the Python
# framework binary pulled in via vapoursynth), so select by Mach-O type, not by extension.
echo ""
echo "--- Signing ---"
SIGN_FAILED=0
for f in "$MACOS_DIR"/*; do
    [ -f "$f" ] || continue
    [ "$(basename "$f")" = "$APP_NAME" ] && continue
    file -b "$f" | grep -q '^Mach-O' || continue
    codesign --force --sign - "$f" || SIGN_FAILED=1
done
# The apphost must be signed outside the bundle: inside it, codesign treats the managed .dll files
# next to it as unsigned nested code and refuses.
APPHOST_TMP=$(mktemp -d)
cp "$MACOS_DIR/$APP_NAME" "$APPHOST_TMP/$APP_NAME"
codesign --force --sign - --identifier com.handyplayer.app "$APPHOST_TMP/$APP_NAME" || SIGN_FAILED=1
codesign --verify --strict "$APPHOST_TMP/$APP_NAME" || SIGN_FAILED=1
cp "$APPHOST_TMP/$APP_NAME" "$MACOS_DIR/$APP_NAME" || SIGN_FAILED=1
rm -rf "$APPHOST_TMP"

# Verify: macOS kills the process (SIGKILL, Code Signature Invalid) when it loads a binary whose
# signature does not match, so a single bad library makes the app crash on first video load.
for f in "$MACOS_DIR"/*; do
    [ -f "$f" ] || continue
    [ "$(basename "$f")" = "$APP_NAME" ] && continue
    file -b "$f" | grep -q '^Mach-O' || continue
    if ! codesign --verify --strict "$f" 2>/dev/null; then
        echo "  ERROR: invalid signature: $(basename "$f")"
        SIGN_FAILED=1
    fi
done
if [ "$SIGN_FAILED" -ne 0 ]; then
    echo "ERROR: code signing failed"
    exit 1
fi
echo "  Signed and verified all native binaries"

# Generate .icns from PNG using macOS native tools
# Try multiple icon source locations
ICON_PNG=""
for candidate in \
    "images/h2-winegold-2a-balanced-minimal.png" \
    "src/HandyPlaylistPlayer.App/Assets/app-icon.png" \
    "Assets/app-icon.png"; do
    if [ -f "$candidate" ]; then
        ICON_PNG="$candidate"
        break
    fi
done

echo ""
echo "--- App icon ---"
if [ -n "$ICON_PNG" ]; then
    echo "  Source: $ICON_PNG"
    ICONSET_DIR=$(mktemp -d)/app-icon.iconset
    mkdir -p "$ICONSET_DIR"

    sips -z 16 16     "$ICON_PNG" --out "$ICONSET_DIR/icon_16x16.png"      > /dev/null 2>&1
    sips -z 32 32     "$ICON_PNG" --out "$ICONSET_DIR/icon_16x16@2x.png"   > /dev/null 2>&1
    sips -z 32 32     "$ICON_PNG" --out "$ICONSET_DIR/icon_32x32.png"      > /dev/null 2>&1
    sips -z 64 64     "$ICON_PNG" --out "$ICONSET_DIR/icon_32x32@2x.png"   > /dev/null 2>&1
    sips -z 128 128   "$ICON_PNG" --out "$ICONSET_DIR/icon_128x128.png"    > /dev/null 2>&1
    sips -z 256 256   "$ICON_PNG" --out "$ICONSET_DIR/icon_128x128@2x.png" > /dev/null 2>&1
    sips -z 256 256   "$ICON_PNG" --out "$ICONSET_DIR/icon_256x256.png"    > /dev/null 2>&1
    sips -z 512 512   "$ICON_PNG" --out "$ICONSET_DIR/icon_256x256@2x.png" > /dev/null 2>&1
    sips -z 512 512   "$ICON_PNG" --out "$ICONSET_DIR/icon_512x512.png"    > /dev/null 2>&1
    sips -z 1024 1024 "$ICON_PNG" --out "$ICONSET_DIR/icon_512x512@2x.png" > /dev/null 2>&1

    iconutil -c icns "$ICONSET_DIR" -o "$APP_BUNDLE/Contents/Resources/app-icon.icns" || { echo "ERROR: creating the icon failed"; exit 1; }
    rm -rf "$(dirname "$ICONSET_DIR")"
    echo "  Generated: app-icon.icns"
else
    echo "  WARNING: No icon PNG found. Tried:"
    echo "    images/h2-winegold-2a-balanced-minimal.png"
    echo "    src/HandyPlaylistPlayer.App/Assets/app-icon.png"
    echo "  Copy an icon PNG to one of these locations and re-run."
fi

# Create Info.plist (with dynamic version)
cat > "$APP_BUNDLE/Contents/Info.plist" << PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>HandyPlayer</string>
    <key>CFBundleDisplayName</key>
    <string>Handy Player</string>
    <key>CFBundleIdentifier</key>
    <string>com.handyplayer.app</string>
    <key>CFBundleVersion</key>
    <string>$VERSION</string>
    <key>CFBundleShortVersionString</key>
    <string>$VERSION</string>
    <key>CFBundleExecutable</key>
    <string>HandyPlayer</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleSignature</key>
    <string>????</string>
    <key>CFBundleIconFile</key>
    <string>app-icon</string>
    <key>LSMinimumSystemVersion</key>
    <string>12.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSHumanReadableCopyright</key>
    <string>HandyPlayer</string>
</dict>
</plist>
PLIST

echo ""
echo "--- App bundle ready ---"
echo "  $APP_BUNDLE"
echo "  To test: open $APP_BUNDLE"

# --- Create ZIP ---
echo ""
echo "--- Creating ZIP ---"
ZIP_NAME="$ARCHIVE_NAME.zip"
ZIP_PATH="$RELEASE_ROOT/$ZIP_NAME"

# A full disk can leave a broken file behind, so the result of the command counts, not only the file.
if (cd "$RELEASE_ROOT" && zip -r -y "$ZIP_NAME" "$APP_NAME.app") && [ -f "$ZIP_PATH" ]; then
    SIZE=$(du -sh "$ZIP_PATH" | cut -f1)
    echo "  $ZIP_PATH ($SIZE)"
else
    echo "ERROR: ZIP creation failed"
    exit 1
fi

# --- Create DMG ---
echo ""
echo "--- Creating DMG ---"
DMG_NAME="$ARCHIVE_NAME.dmg"
DMG_PATH="$RELEASE_ROOT/$DMG_NAME"
DMG_STAGING="$RELEASE_ROOT/dmg-staging"

mkdir -p "$DMG_STAGING"
cp -R "$APP_BUNDLE" "$DMG_STAGING/" || { echo "ERROR: copying the app for the DMG failed"; exit 1; }
ln -s /Applications "$DMG_STAGING/Applications"

hdiutil create -volname "$APP_NAME" \
    -srcfolder "$DMG_STAGING" \
    -ov -format UDZO \
    "$DMG_PATH"
DMG_RESULT=$?

rm -rf "$DMG_STAGING"

if [ "$DMG_RESULT" -eq 0 ] && [ -f "$DMG_PATH" ]; then
    SIZE=$(du -sh "$DMG_PATH" | cut -f1)
    echo "  $DMG_PATH ($SIZE)"
else
    echo "ERROR: DMG creation failed"
    exit 1
fi

# Clean intermediate publish dir (never a caller-supplied prebuilt folder)
[ -z "$KEEP_PUBLISH_DIR" ] && rm -rf "$PUBLISH_DIR"

echo ""
echo "========================================="
echo "Build outputs:"
[ -f "$ZIP_PATH" ] && echo "  Portable:  $ZIP_PATH"
[ -f "$DMG_PATH" ] && echo "  Installer: $DMG_PATH"
echo "========================================="
