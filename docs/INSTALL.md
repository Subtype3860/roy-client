# Установка и поставка

Поставка по §13: установочные пакеты, ключи подписи у заказчика и инструкции
установки для каждой ОС.

| Платформа | Пакет | Сценарий сборки | Сборка возможна на |
|---|---|---|---|
| Windows x64 | MSIX | `build/package-msix.ps1` | Windows с Windows SDK |
| Linux x86_64 | AppImage, .deb | `build/package-linux.sh` | Linux |
| macOS | DMG (Universal, нотаризованный) | `build/package-macos.sh` | macOS с Xcode |
| Android arm64-v8a | APK, AAB | `build/package-android.ps1` | Windows или Linux с Android SDK |
| iOS | IPA | `build/package-ios.sh` | macOS с Xcode |

Ключи подписи в репозитории не хранятся: их выпускает и хранит заказчик. Скрипты
принимают путь к ключу и пароль аргументами или через переменные окружения.

## Windows: MSIX

```powershell
# Пакет с сертификатом заказчика
pwsh -NoProfile -File build/package-msix.ps1 -Version 1.0.0.0 -CertificatePath C:\keys\roy.pfx -CertificatePassword $env:ROY_SIGN_PASSWORD

# Пакет для внутреннего тестирования: сертификат создаётся автоматически
pwsh -NoProfile -File build/package-msix.ps1
```

Готовый пакет: `artifacts/msix/Roy_<версия>_x64.msix`.

Установка пакета с сертификатом заказчика:

```powershell
Add-AppxPackage artifacts\msix\Roy_1.0.0.0_x64.msix
```

Установка тестового пакета с самоподписанным сертификатом: сертификат из файла
`artifacts/msix/Roy-DevCertificate.cer` сначала добавляется в доверенные корни
машины, иначе установщик откажется ставить недоверенный пакет.

```powershell
Import-Certificate -FilePath artifacts\msix\Roy-DevCertificate.cer -CertStoreLocation Cert:\CurrentUser\Root
Add-AppxPackage artifacts\msix\Roy_0.1.0.0_x64.msix
```

Удаление: `Remove-AppxPackage Roy.Client`.

Приложение работает с полным доверием (обычное настольное приложение в пакете),
поэтому входящие P2P-соединения не блокируются контейнером. Каталог данных —
`%LOCALAPPDATA%\Roy`; если он недоступен для записи, приложение выбирает
запасной каталог и сообщает об этом в строке состояния.

## Linux: AppImage и .deb

Сборка выполняется на Linux:

```bash
./build/package-linux.sh
VERSION=1.0.0 ./build/package-linux.sh
```

Готовые пакеты: `artifacts/linux/Roy_<версия>_x86_64.AppImage` и
`artifacts/linux/roy_<версия>_x86_64.deb`.

AppImage не требует прав root:

```bash
chmod +x Roy_1.0.0_x86_64.AppImage
./Roy_1.0.0_x86_64.AppImage
```

Пакет .deb ставится по выбору пользователя:

```bash
sudo apt install ./roy_1.0.0_x86_64.deb
```

После установки приложение запускается командой `roy`. Удаление: `sudo apt remove roy`.

Подпись .deb выполняется ключом заказчика: задайте переменную окружения
`ROY_DEB_KEY` (отпечаток GPG-ключа) перед сборкой — рядом с пакетом появится
файл подписи. Без ключа пакет собирается, но не подписывается.

## macOS: DMG

Сборка выполняется на macOS с Xcode:

```bash
./build/package-macos.sh
VERSION=1.0.0 NOTARY_PROFILE=ROY ./build/package-macos.sh
```

Готовый пакет: `artifacts/macos/Roy_<версия>_universal.dmg`.

Приложение подписывается Developer ID и нотаризуется (`notarytool`), поэтому
Gatekeeper открывает образ без исключений: достаточно перетащить «Рой» в
«Программы». Учётные данные нотаризации хранятся у заказчика в профиле
`notarytool`:

```bash
xcrun notarytool store-credentials "ROY" --apple-id <почта> --team-id <команда> --password <пароль>
```

## Android: APK и AAB

Требования: .NET SDK 10 с рабочими нагрузками `android` и `wasm-tools`, JDK 17+,
Android SDK (platform-tools и build-tools).

```powershell
dotnet workload install android wasm-tools

pwsh -NoProfile -File build/package-android.ps1 -KeystorePath C:\keys\roy.keystore -KeystorePassword $env:ROY_KEYSTORE_PASSWORD -KeyAlias roy -KeyPassword $env:ROY_KEY_PASSWORD
```

Готовые пакеты: `artifacts/android/apk` и `artifacts/android/aab`.

Установка APK на устройство или эмулятор:

```bash
adb install -r artifacts/android/apk/Roy.Android-Signed.apk
```

Идентификатор приложения — `net.roy.client`; имя файла APK задаёт сборка,
поэтому при другой версии оно может отличаться.

AAB загружается в Play Console; подпись загрузочным ключом выполняется на
стороне магазина. Разрешения камеры, микрофона и уведомлений запрашиваются
при первом запуске; приложение работает и без них (звонок идёт с тестовым
узором, уведомления не приходят).

## iOS: IPA

Сборка выполняется на macOS с Xcode и рабочими нагрузками `ios` и `wasm-tools`:

```bash
dotnet workload install ios wasm-tools

TEAM_ID=TEAMID PROFILE="Рой AppStore" ./build/package-ios.sh
```

Готовый пакет: `artifacts/ios/Roy_<версия>_ios-arm64.ipa`. Загрузка в TestFlight
выполняется командой `xcrun altool` (переменная `ALTOOL_UPLOAD`) или через
приложение Transporter.

## Где лежат данные

| Платформа | Каталог данных |
|---|---|
| Windows | `%LOCALAPPDATA%\Roy` |
| Linux | `~/.local/share/Roy` |
| macOS | `~/Library/Application Support/Roy` |
| Android, iOS | Служебный каталог приложения, доступный приложению |

Каталог можно переопределить переменной окружения `ROY_DATA_ROOT` — это нужно
для portable-запуска и для развёртываний с закрытым каталогом. Личность
устройства и ключи лежат в этом каталоге: при переносе на другой каталог
приложение заводит новую личность, поэтому прежние данные остаются в старом.
Резервная копия ключа переносится QR-кодом в двух частях (ключ и подпись
владельца), см. `docs/PLATFORMS.md`.

## Что проверено, а что нет

- MSIX собран и подписан на этой машине: пакет устанавливается структурой,
  приложение запускается из макета пакета, лента и канал рисуются.
- AppImage, .deb, DMG, APK и AAB на этой машине не собирались: нужны Linux,
  macOS с Xcode и рабочие нагрузки .NET для мобильных голов. Сценарии сборки
  подготовлены и проверены синтаксически.
