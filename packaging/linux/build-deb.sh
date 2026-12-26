#!/usr/bin/env bash
# Builds a Debian/Ubuntu .deb package for FilamentSync Desktop (linux-x64)
# Usage: bash packaging/linux/build-deb.sh <version> <publish_dir> <icon_png> <icon_svg> <output_deb>
set -euo pipefail

if [ "$#" -ne 5 ]; then
  echo "Usage: $0 <version> <publish_dir> <icon_png> <icon_svg> <output_deb>" >&2
  exit 1
fi

APP_VERSION="$1"
PUBLISH_DIR="$2"
ICON_PNG="$3"
ICON_SVG="$4"
OUTPUT_DEB="$5"

if [ ! -d "$PUBLISH_DIR" ]; then
  echo "Publish directory not found: $PUBLISH_DIR" >&2
  exit 1
fi

STAGE_DIR=$(mktemp -d)
trap 'rm -rf "$STAGE_DIR"' EXIT

# Package directory layout
mkdir -p \
  "$STAGE_DIR/DEBIAN" \
  "$STAGE_DIR/opt/filamentsync" \
  "$STAGE_DIR/usr/bin" \
  "$STAGE_DIR/usr/share/applications" \
  "$STAGE_DIR/usr/share/icons/hicolor/256x256/apps" \
  "$STAGE_DIR/usr/share/icons/hicolor/scalable/apps"

# Copy published application binaries & assets
cp -a "$PUBLISH_DIR/." "$STAGE_DIR/opt/filamentsync/"
chmod 0755 "$STAGE_DIR/opt/filamentsync/FilamentSync"

# Launcher wrapper in /usr/bin
cat > "$STAGE_DIR/usr/bin/filamentsync" <<'EOF'
#!/usr/bin/env sh
exec /opt/filamentsync/FilamentSync "$@"
EOF
chmod 0755 "$STAGE_DIR/usr/bin/filamentsync"

# App icons
if [ -f "$ICON_PNG" ]; then
  cp "$ICON_PNG" "$STAGE_DIR/usr/share/icons/hicolor/256x256/apps/filamentsync.png"
fi
if [ -f "$ICON_SVG" ]; then
  cp "$ICON_SVG" "$STAGE_DIR/usr/share/icons/hicolor/scalable/apps/filamentsync.svg"
fi

# Desktop entry
cat > "$STAGE_DIR/usr/share/applications/filamentsync.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=FilamentSync
Comment=NFC & Barcode Filament Manager for Bambuddy, Spoolman & Offline Storage
Exec=/usr/bin/filamentsync
Path=/opt/filamentsync
Icon=filamentsync
Terminal=false
Categories=Utility;Graphics;3DGraphics;
Keywords=filament;nfc;rfid;bambuddy;spoolman;3dprint;
StartupWMClass=FilamentSync
EOF
chmod 0644 "$STAGE_DIR/usr/share/applications/filamentsync.desktop"

# Compute Installed-Size in KiB
INSTALLED_SIZE=$(du -sk "$STAGE_DIR/opt" "$STAGE_DIR/usr" | awk '{s+=$1} END {print s}')

# Control metadata
cat > "$STAGE_DIR/DEBIAN/control" <<EOF
Package: filamentsync
Version: ${APP_VERSION}
Section: utils
Priority: optional
Architecture: amd64
Installed-Size: ${INSTALLED_SIZE}
Maintainer: CodeDevMLH <codedevmlh@users.noreply.github.com>
Depends: libwebkit2gtk-4.1-0 | libwebkit2gtk-4.0-37, libpcsclite1, pcscd
Description: Cross-platform NFC & Barcode Filament Manager
 FilamentSync bridges Bambu Lab RFID spools and third-party filaments
 with Bambuddy, Spoolman, or local offline CSV storage using USB PC/SC
 NFC readers (such as ACR122U) and manual/barcode lookup.
EOF
chmod 0644 "$STAGE_DIR/DEBIAN/control"

# Post-install script to refresh icon/desktop caches and enable pcscd if present
cat > "$STAGE_DIR/DEBIAN/postinst" <<'EOF'
#!/usr/bin/env sh
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
EOF
chmod 0755 "$STAGE_DIR/DEBIAN/postinst"

# Build the .deb package
dpkg-deb --build --root-owner-group "$STAGE_DIR" "$OUTPUT_DEB"
echo "Built Debian package: $OUTPUT_DEB"
