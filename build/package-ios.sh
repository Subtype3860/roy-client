#!/usr/bin/env bash
#
# Сборка установочного пакета IPA для iOS и загрузка в TestFlight (§13, AC-16).
#
# Требуется macOS с Xcode и .NET SDK 10 с рабочими нагрузками ios и wasm-tools.
# Профили подписи и идентификатор команды хранятся у заказчика:
#   -p:CodesignKey="Apple Distribution: Рой (TEAMID)"
#   -p:CodesignProvision="Рой AppStore"
#
# Пример:
#   ./build/package-ios.sh
#   TEAM_ID=TEAMID PROFILE="Рой AppStore" ./build/package-ios.sh

set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="${VERSION:-0.1.0}"
BUNDLE_ID="${BUNDLE_ID:-net.roy.client}"
TEAM_ID="${TEAM_ID:-}"
PROFILE="${PROFILE:-}"
ALTOOL_PROFILE="${ALTOOL_PROFILE:-ROY}"
OUT="$ROOT/artifacts/ios"

cd "$ROOT"

if [ "$(uname -s)" != "Darwin" ]; then
    echo "Сборка IPA выполняется только на macOS с Xcode." >&2
    exit 1
fi

echo "==> Проверка рабочих нагрузок .NET"
dotnet workload list

if [ -z "$TEAM_ID" ] || [ -z "$PROFILE" ]; then
    echo "Не заданы TEAM_ID и PROFILE: подпись приложения невозможна." >&2
    echo "Профиль подписи хранится у заказчика." >&2
    exit 1
fi

echo "==> Сборка IPA"
dotnet publish src/Roy.Ios/Roy.Ios.csproj -c Release -f net10.0-ios \
    -p:RuntimeIdentifier=ios-arm64 \
    -p:BuildIpa=true \
    -p:CreateAppBundle=true \
    -p:ApplicationId="$BUNDLE_ID" \
    -p:ApplicationVersion=1 \
    -p:ApplicationDisplayVersion="$VERSION" \
    -p:CodesignKey="Apple Distribution" \
    -p:CodesignProvision="$PROFILE" \
    -p:CodesignEntitlements=src/Roy.Ios/Entitlements.plist \
    -v:m --nologo

mkdir -p "$OUT"
IPA=$(find src/Roy.Ios/bin/Release -name '*.ipa' -print -quit)
if [ -z "$IPA" ]; then
    echo "IPA не собран." >&2
    exit 1
fi

cp "$IPA" "$OUT/Roy_${VERSION}_ios-arm64.ipa"

if [ -n "${ALTOOL_UPLOAD:-}" ]; then
    echo "==> Загрузка в TestFlight"
    xcrun altool --upload-app --file "$OUT/Roy_${VERSION}_ios-arm64.ipa" \
        --apiKey "$ALTOOL_UPLOAD" --type ios
else
    echo "==> Загрузка в TestFlight пропущена: задайте ALTOOL_UPLOAD (ключ App Store Connect)."
fi

echo ""
echo "==> Готово: $OUT"
ls -la "$OUT"
