#!/usr/bin/env bash
set -euo pipefail

RID="${1:-osx-arm64}"
VERSION="${2:-4.0.0}"
FLAVOR="${3:-Production}"
OUT_DIR="${4:-dist}"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "package-macos-app.sh must run on macOS." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd -P)"
[[ "$OUT_DIR" = /* ]] || OUT_DIR="$ROOT_DIR/$OUT_DIR"

mkdir -p "$OUT_DIR"
PUBLISH_DIR="$ROOT_DIR/artifacts/publish/$RID/app"
rm -rf "$PUBLISH_DIR"

dotnet publish "$ROOT_DIR/src/OpenCap.Desktop/OpenCap.Desktop.csproj" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:OpenCapBuildFlavor="$FLAVOR" \
  -p:OpenCapTargetMacOS=true \
  -p:ApplicationDisplayVersion="$VERSION" \
  -o "$PUBLISH_DIR"

APP_BUNDLE="$(find "$PUBLISH_DIR" -maxdepth 2 -name '*.app' -type d | head -n 1)"
if [[ -z "$APP_BUNDLE" ]]; then
  echo "No .app bundle was produced under $PUBLISH_DIR" >&2
  exit 1
fi

APP_NAME="$(basename "$APP_BUNDLE")"
ARCHIVE_ZIP="$OUT_DIR/OpenCap-${VERSION}-${RID}.zip"
ARCHIVE_DMG="$OUT_DIR/OpenCap-${VERSION}-${RID}.dmg"

if [[ -n "${APPLE_SIGN_IDENTITY:-}" ]]; then
  codesign --force --deep --options runtime --timestamp --sign "$APPLE_SIGN_IDENTITY" \
    --entitlements "$ROOT_DIR/src/OpenCap.Desktop/Entitlements.plist" "$APP_BUNDLE"
else
  codesign --force --deep --sign - "$APP_BUNDLE" || true
fi

rm -f "$ARCHIVE_ZIP" "$ARCHIVE_DMG"
ditto -c -k --keepParent "$APP_BUNDLE" "$ARCHIVE_ZIP"

DMG_STAGE="$ROOT_DIR/artifacts/publish/$RID/dmg-stage"
rm -rf "$DMG_STAGE"
mkdir -p "$DMG_STAGE"
cp -R "$APP_BUNDLE" "$DMG_STAGE/$APP_NAME"
ln -s /Applications "$DMG_STAGE/Applications"
hdiutil create -volname "OpenCap 4" -srcfolder "$DMG_STAGE" -ov -format UDZO "$ARCHIVE_DMG"

echo "Packaged: $ARCHIVE_ZIP"
echo "Packaged: $ARCHIVE_DMG"
