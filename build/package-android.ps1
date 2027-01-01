<#
.SYNOPSIS
    Сборка установочных пакетов Android: APK и AAB (§13, AC-16).

.DESCRIPTION
    Требуется .NET SDK 10 с рабочими нагрузками android и wasm-tools, JDK 17+ и
    Android SDK (platform-tools, build-tools). Ключ подписи хранится у заказчика:
    путь к хранилищу ключей и пароли передаются параметрами, в репозитории их нет.

.EXAMPLE
    ./build/package-android.ps1
    ./build/package-android.ps1 -KeystorePath C:\keys\roy.keystore -KeystorePassword $env:ROY_KEYSTORE_PASSWORD -KeyAlias roy -KeyPassword $env:ROY_KEY_PASSWORD
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.0',
    [string]$PackageFormat = 'both',
    [string]$KeystorePath,
    [string]$KeystorePassword,
    [string]$KeyAlias,
    [string]$KeyPassword,
    [string]$JavaHome = 'C:\Program Files\Android\openjdk\jdk-21.0.8',
    [string]$AndroidHome = 'C:\Program Files (x86)\Android\android-sdk',
    [string]$OutputDirectory = 'artifacts/android'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    Write-Host '==> Проверка рабочих нагрузок .NET' -ForegroundColor Cyan
    $workloads = dotnet workload list
    $workloads | Write-Host

    foreach ($needed in @('android', 'wasm-tools')) {
        if ($workloads -notmatch ("\s" + $needed + "\s")) {
            throw "Нужна рабочая нагрузка .NET $needed. Установите её: dotnet workload install $needed"
        }
    }

    $env:JAVA_HOME = $JavaHome
    $env:ANDROID_HOME = $AndroidHome
    if (-not (Test-Path $env:JAVA_HOME)) { throw "JDK не найден: $JavaHome" }
    if (-not (Test-Path $env:ANDROID_HOME)) { throw "Android SDK не найден: $AndroidHome" }

    $output = Join-Path $root $OutputDirectory
    New-Item -ItemType Directory -Path $output -Force | Out-Null

    $formats = if ($PackageFormat -eq 'both') { @('apk', 'aab') } else { @($PackageFormat) }

    foreach ($format in $formats) {
        Write-Host "==> Сборка $format" -ForegroundColor Cyan

        $args = @(
            'publish',
            'src\Roy.Android\Roy.Android.csproj',
            '-c', 'Release',
            '-f', 'net10.0-android',
            '-p:AndroidPackageFormat=' + $format,
            '-p:AndroidApplicationVersionCode=1',
            '-p:Version=' + $Version,
            '-o', (Join-Path $output $format),
            '-v:m',
            '--nologo'
        )

        if ($KeystorePath) {
            $args += @(
                '-p:AndroidKeyStore=true',
                '-p:AndroidSigningStoreFile=' + $KeystorePath,
                '-p:AndroidSigningStorePass=' + $KeystorePassword,
                '-p:AndroidSigningKeyAlias=' + $KeyAlias,
                '-p:AndroidSigningKeyPass=' + $KeyPassword
            )
        }

        dotnet @args
        if ($LASTEXITCODE -ne 0) { throw "Сборка $format не удалась." }
    }

    Write-Host ''
    Write-Host "==> Готово: $output" -ForegroundColor Green
    Get-ChildItem -Recurse $output -Include *.apk, *.aab | ForEach-Object {
        Write-Host ("  {0} ({1} МБ)" -f $_.Name, [math]::Round($_.Length / 1MB, 1))
    }
}
finally {
    Pop-Location
}
