#!/usr/bin/env bash
#
# Сборка пакетов поставки для Linux: AppImage и .deb (§13, AC-16).
#
# Требуется .NET SDK 10 и, для AppImage, appimagetool (https://github.com/AppImage/AppImageKit).
# Ключ подписи .deb хранится у заказчика: если переменная ROY_DEB_KEY не задана,
# пакет собирается без подписи.
#
# Пример:
#   ./build/package-linux.sh
#   VERSION=1.0.0 ./build/package-linux.sh

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${VERSION:-0.1.0}"
ARCH="${ARCH:-x86_64}"
RUNTIME="linux-${ARCH}"
STAGE="$ROOT/build/linux"
OUT="$ROOT/artifacts/linux"

cd "$ROOT"

if [ ! -f "$ROOT/build/assets/roy-512.png" ]; then
    echo "==> Генерация ресурсов приложения"
    dotnet run "$ROOT/build/package-assets.cs" -- "$ROOT/src/Roy.Ui/Assets/roy-icon.png" "$ROOT/build"
fi

echo "==> Публикация настольной головы ($RUNTIME, self-contained)"
dotnet publish src/Roy.Desktop/Roy.Desktop.csproj -c Release -r "$RUNTIME" --self-contained true -o "$STAGE/publish" -v:m --nologo

rm -rf "$STAGE/AppDir" "$STAGE/deb"
mkdir -p "$STAGE/AppDir" "$STAGE/deb/DEBIAN" "$OUT"

cp -a "$STAGE/publish/." "$STAGE/AppDir/"

# Значок приложения: тот же, что и в Windows-пакете.
cp "$ROOT/build/assets/roy-512.png" "$STAGE/AppDir/roy.png"

# Точка входа AppImage: путь к себе известен только после запуска.
cat > "$STAGE/AppDir/AppRun" <<'APPRUN'
#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
exec "$HERE/Roy" "$@"
APPRUN
chmod +x "$STAGE/AppDir/AppRun"

cat > "$STAGE/AppDir/roy.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=Рой
Comment=Децентрализованная лента
Exec=Roy
Icon=roy
Terminal=false
Categories=Network;FileTransfer;
StartupWMClass=Roy
DESKTOP

if command -v appimagetool >/dev/null 2>&1; then
    echo "==> Сборка AppImage"
    APPIMAGE_EXTRACT_AND_RUN=1 appimagetool "$STAGE/AppDir" "$OUT/Roy_${VERSION}_${ARCH}.AppImage"
    chmod +x "$OUT/Roy_${VERSION}_${ARCH}.AppImage"
else
    echo "==> appimagetool не найден: AppImage пропущен." >&2
    echo "    Установите AppImageKit и повторите сборку." >&2
fi

echo "==> Сборка .deb"
install -d "$STAGE/deb/opt/roy"
cp -a "$STAGE/publish/." "$STAGE/deb/opt/roy/"
install -d "$STAGE/deb/usr/bin" "$STAGE/deb/usr/share/applications" "$STAGE/deb/usr/share/icons/hicolor/512x512/apps"
ln -sf /opt/roy/Roy "$STAGE/deb/usr/bin/roy"
cp "$STAGE/AppDir/roy.desktop" "$STAGE/deb/usr/share/applications/roy.desktop"
cp "$ROOT/build/assets/roy-512.png" "$STAGE/deb/usr/share/icons/hicolor/512x512/apps/roy.png"

cat > "$STAGE/deb/DEBIAN/control" <<CONTROL
Package: roy
Version: $VERSION
Section: net
Priority: optional
Architecture: $ARCH
Maintainer: Roy <roy@example.invalid>
Description: Децентрализованная лента «Рой»
 Каналы, медиа и звонки без внешних сервисов: данные и медиа передаются
 только напрямую между участниками.
CONTROL

printf 'usr/bin/roy\nusr/share/applications/roy.desktop\nusr/share/icons/hicolor/512x512/apps/roy.png\n' \
    > "$STAGE/deb/DEBIAN/conffiles"

dpkg-deb --build --root-owner-group "$STAGE/deb" "$OUT/roy_${VERSION}_${ARCH}.deb"

if [ -n "${ROY_DEB_KEY:-}" ]; then
    echo "==> Подпись .deb"
    gpg --yes --detach-sign --armor --local-user "${ROY_DEB_KEY}" \
        "$OUT/roy_${VERSION}_${ARCH}.deb"
else
    echo "==> Ключ подписи не задан (ROY_DEB_KEY): пакет .deb собран без подписи."
fi

echo ""
echo "==> Готово: $OUT"
ls -la "$OUT"
