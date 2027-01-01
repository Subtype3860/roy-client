#!/usr/bin/env bash
#
# Сборка установочного пакета DMG для macOS (Universal, нотаризованный) — §13, AC-16.
#
# Требуется macOS с Xcode: .NET SDK 10, codesign и notarytool из Xcode.
# Подпись Developer ID и учётные данные нотаризации хранятся у заказчика:
# профиль notarytool создаётся один раз командой
#   xcrun notarytool store-credentials "ROY" --apple-id ... --team-id ... --password ...
#
# Пример:
#   ./build/package-macos.sh
#   VERSION=1.0.0 NOTARY_PROFILE=ROY ./build/package-macos.sh

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${VERSION:-0.1.0}"
BUNDLE_ID="${BUNDLE_ID:-net.roy.client}"
SIGN_IDENTITY="${SIGN_IDENTITY:-Developer ID Application: Roy}"
NOTARY_PROFILE="${NOTARY_PROFILE:-ROY}"
STAGE="$ROOT/build/macos"
OUT="$ROOT/artifacts/macos"

cd "$ROOT"

if [ ! -d "$ROOT/build/assets/iconset" ]; then
    echo "==> Генерация ресурсов приложения"
    dotnet run "$ROOT/build/package-assets.cs" -- "$ROOT/src/Roy.Ui/Assets/roy-icon.png" "$ROOT/build"
fi

if [ "$(uname -s)" != "Darwin" ]; then
    echo "Сборка DMG выполняется только на macOS с Xcode." >&2
    exit 1
fi

echo "==> Публикация для Intel и Apple Silicon"
dotnet publish src/Roy.Desktop/Roy.Desktop.csproj -c Release -r osx-x64 --self-contained true -o "$STAGE/osx-x64" -v:m --nologo
dotnet publish src/Roy.Desktop/Roy.Desktop.csproj -c Release -r osx-arm64 --self-contained true -o "$STAGE/osx-arm64" -v:m --nologo

APP="$STAGE/Roy.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

echo "==> Сборка универсального приложения"
lipo -create -output "$STAGE/Roy-universal" "$STAGE/osx-x64/Roy" "$STAGE/osx-arm64/Roy"

# Файлы приложения и словарь орфографии — рядом с исполняемым файлом.
cp -a "$STAGE/osx-arm64/." "$APP/Contents/MacOS/"

# Исполняемый файл — универсальный: Intel и Apple Silicon в одном пакете.
cp "$STAGE/Roy-universal" "$APP/Contents/MacOS/Roy"

iconutil -c icns "$ROOT/build/assets/iconset" -o "$APP/Contents/Resources/AppIcon.icns"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>Рой</string>
  <key>CFBundleDisplayName</key>
  <string>Рой</string>
  <key>CFBundleIdentifier</key>
  <string>$BUNDLE_ID</string>
  <key>CFBundleExecutable</key>
  <string>Roy</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>$VERSION</string>
  <key>CFBundleVersion</key>
  <string>$VERSION</string>
  <key>LSMinimumSystemVersion</key>
  <string>12.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>LSApplicationCategoryType</key>
  <string>public.app-category.social-networking</string>
  <key>NSCameraUsageDescription</key>
  <string>Камера нужна для звонка внутри сети.</string>
  <key>NSMicrophoneUsageDescription</key>
  <string>Микрофон нужен для звонка внутри сети.</string>
</dict>
</plist>
PLIST

printf 'APPL????' > "$APP/Contents/PkgInfo"

echo "==> Подпись приложения"
codesign --force --deep --options runtime --timestamp --sign "$SIGN_IDENTITY" "$APP"
codesign --verify --deep --strict --verbose=2 "$APP"

echo "==> Нотаризация"
ditto -c -k --keepParent "$APP" "$STAGE/Roy.zip"
xcrun notarytool submit "$STAGE/Roy.zip" --keychain-profile "$NOTARY_PROFILE" --wait
xcrun stapler staple "$APP"

echo "==> Сборка DMG"
mkdir -p "$OUT"
hdiutil create -volname "Рой" -srcfolder "$APP" -ov -format UDZO "$OUT/Roy_${VERSION}_universal.dmg"
hdiutil attach "$OUT/Roy_${VERSION}_universal.dmg" -nobrowse
cp "$ROOT/build/assets/roy-512.png" /Volumes/Рой/roy.png || true
hdiutil detach /Volumes/Рой

echo ""
echo "==> Готово: $OUT"
ls -la "$OUT"
