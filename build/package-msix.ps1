<#
.SYNOPSIS
    Сборка установочного пакета MSIX (Windows x64) — §13, AC-16.

.DESCRIPTION
    Пакет собирается из опубликованной настольной головы: makeappx складывает
    манифест и ресурсы, signtool подписывает пакет. Ключ подписи хранится у
    заказчика: если сертификат не передан, создаётся временный самоподписанный —
    такой пакет ставится только на машину с этим сертификатом.

.EXAMPLE
    ./build/package-msix.ps1
    ./build/package-msix.ps1 -CertificatePath C:\keys\roy.pfx -CertificatePassword $env:ROY_SIGN_PASSWORD
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.0.0',
    [string]$Publisher = 'CN=Roy',
    [string]$PackageName = 'Roy.Client',
    [string]$CertificatePath,
    [string]$CertificatePassword,
    [string]$OutputDirectory = 'artifacts/msix',
    [string]$TimestampUrl = '',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    function Find-SdkTool([string]$name) {
        $roots = @(
            (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\bin'),
            (Join-Path $env:ProgramFiles 'Windows Kits\10\bin')
        )

        $found = foreach ($base in $roots) {
            if (-not (Test-Path $base)) { continue }
            Get-ChildItem -Path $base -Directory -ErrorAction SilentlyContinue |
                ForEach-Object { Join-Path $_.FullName 'x64' } |
                Where-Object { Test-Path (Join-Path $_ $name) } |
                ForEach-Object { Join-Path $_ $name }
        }

        if (-not $found) {
            throw "Инструмент $name не найден: установите Windows SDK (10.0.22621.0 или новее)."
        }

        return ($found | Sort-Object -Descending)[0]
    }

    $makeappx = Find-SdkTool 'makeappx.exe'
    $signtool = Find-SdkTool 'signtool.exe'
    Write-Host "==> makeappx: $makeappx" -ForegroundColor DarkGray
    Write-Host "==> signtool: $signtool" -ForegroundColor DarkGray

    $stage = Join-Path $root 'build\msix'
    $layout = Join-Path $stage 'layout'
    $publish = Join-Path $stage 'publish'
    $output = Join-Path $root $OutputDirectory
    $assets = Join-Path $root 'build\assets\msix'

    # Ресурсы пакета (иконки, плитка, заставка) генерируются из знака приложения.
    if (-not (Test-Path $assets)) {
        Write-Host '==> Генерация ресурсов пакета' -ForegroundColor Cyan
        dotnet run (Join-Path $root 'build\package-assets.cs') -- (Join-Path $root 'src\Roy.Ui\Assets\roy-icon.png') (Join-Path $root 'build')
        if ($LASTEXITCODE -ne 0) { throw 'Ресурсы пакета не сгенерированы.' }
    }

    if (-not $SkipPublish) {
        Write-Host '==> Публикация настольной головы (win-x64, self-contained)' -ForegroundColor Cyan
        dotnet publish src\Roy.Desktop\Roy.Desktop.csproj -c Release -r win-x64 --self-contained true -o $publish -v:m --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Публикация не удалась.' }
    }

    Write-Host '==> Сборка макета пакета' -ForegroundColor Cyan
    if (Test-Path $layout) {
        & 'C:\Users\boora\.minimax\bin\mavis-trash-34f2511fbd29.cmd' $layout | Out-Null
    }

    New-Item -ItemType Directory -Path $layout -Force | Out-Null
    Copy-Item -Path (Join-Path $publish '*') -Destination $layout -Recurse -Force
    Copy-Item -Path $assets -Destination (Join-Path $layout 'Assets') -Recurse -Force

    # Манифест пакета: имя, издатель и версия подставляются из параметров.
    $versionParts = $Version.Split('.')
    while ($versionParts.Length -lt 4) { $versionParts += '0' }
    $versionQuad = ($versionParts[0..3]) -join '.'

    $manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package
  xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
  xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
  IgnorableNamespaces="uap rescap">
  <Identity Name="$PackageName" Publisher="$Publisher" Version="$versionQuad" />
  <Properties>
    <DisplayName>Рой</DisplayName>
    <PublisherDisplayName>Рой</PublisherDisplayName>
    <Description>Децентрализованная лента: каналы, медиа и звонки без внешних сервисов.</Description>
    <Logo>Assets\StoreLogo.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.22621.0" />
  </Dependencies>
  <Resources>
    <Resource Language="ru" />
  </Resources>
  <Applications>
    <Application Id="App" Executable="Roy.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements
        DisplayName="Рой"
        Description="Децентрализованная лента"
        BackgroundColor="#F3F0E8"
        Square150x150Logo="Assets\Square150x150Logo.png"
        Square44x44Logo="Assets\Square44x44Logo.png">
        <uap:DefaultTile Wide310x150Logo="Assets\Wide310x150Logo.png" />
        <uap:SplashScreen Image="Assets\SplashScreen.png" BackgroundColor="#F3F0E8" />
      </uap:VisualElements>
    </Application>
  </Applications>
  <Capabilities>
    <rescap:Capability Name="runFullTrust" />
  </Capabilities>
</Package>
"@

    $manifestPath = Join-Path $layout 'AppxManifest.xml'
    [System.IO.File]::WriteAllText($manifestPath, $manifest, (New-Object System.Text.UTF8Encoding($false)))

    New-Item -ItemType Directory -Path $output -Force | Out-Null
    $package = Join-Path $output ("Roy_{0}_x64.msix" -f $versionQuad)

    Write-Host '==> Упаковка MSIX' -ForegroundColor Cyan
    & $makeappx pack /d $layout /p $package /o
    if ($LASTEXITCODE -ne 0) { throw 'makeappx не собрал пакет.' }

    Write-Host '==> Подпись пакета' -ForegroundColor Cyan

    if ($CertificatePath) {
        $signArgs = @('sign', '/fd', 'SHA256', '/f', $CertificatePath)
        if ($CertificatePassword) { $signArgs += @('/p', $CertificatePassword) }
        if ($TimestampUrl) { $signArgs += @('/tr', $TimestampUrl, '/td', 'SHA256') }
        $signArgs += $package

        & $signtool @signArgs
        if ($LASTEXITCODE -ne 0) { throw 'Подпись пакета не удалась.' }
    }
    else {
        Write-Host '    Сертификат заказчика не передан: создаётся временный самоподписанный.' -ForegroundColor Yellow

        $cert = New-SelfSignedCertificate -Subject $Publisher -Type CodeSigningCert -CertStoreLocation 'Cert:\CurrentUser\My' -KeyUsage DigitalSignature -NotAfter (Get-Date).AddYears(2)
        $thumbprint = $cert.Thumbprint

        $signArgs = @('sign', '/fd', 'SHA256', '/sha1', $thumbprint)
        if ($TimestampUrl) { $signArgs += @('/tr', $TimestampUrl, '/td', 'SHA256') }
        $signArgs += $package

        & $signtool @signArgs
        if ($LASTEXITCODE -ne 0) { throw 'Подпись пакета не удалась.' }

        Export-Certificate -Cert $cert -FilePath (Join-Path $output 'Roy-DevCertificate.cer') | Out-Null
        Write-Host "    Отпечаток сертификата: $thumbprint" -ForegroundColor Yellow
    }

    & $signtool verify /pa $package
    if ($LASTEXITCODE -ne 0) {
        Write-Host '    Подпись есть, но цепочка не доверенная: временный сертификат не добавлен' -ForegroundColor Yellow
        Write-Host '    в доверенные корни. Для установки добавьте Roy-DevCertificate.cer в хранилище' -ForegroundColor Yellow
        Write-Host '    «Доверенные корневые центры сертификации» целевой машины.' -ForegroundColor Yellow
    }

    Write-Host ''
    Write-Host "==> Пакет готов: $package" -ForegroundColor Green
}
finally {
    Pop-Location
}
