<#
.SYNOPSIS
    Замер бюджетов §10.1 (AC-22): конвертация ролика, публикация фото, запуск плеера, раздача в LAN.

.DESCRIPTION
    Запускает приложение в режиме стенда (--bench=media) и печатает отчёт:
      * конвертация ролика 1080p в WebM VP9 + Opus: время, выбранный профиль, размер результата;
      * публикация фото: время конвертации и время появления поста;
      * запуск готового WebM во встроенном плеере;
      * скорость раздачи в локальной сети двумя узлами libp2p на одной машине.

    Полный отчёт сохраняется в docs/artifacts/bench/bench-media.json.

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для артефактов и отчёта. По умолчанию — docs/artifacts/bench.

.PARAMETER Seconds
    Длительность исходника ролика в секундах. По умолчанию — 180 (как в §10.1).

.PARAMETER Seeding
    Размер раздаваемого файла, байт. По умолчанию — 20 МБ.

.PARAMETER BudgetSeconds
    Бюджет конвертации, с. По умолчанию — 240 (настольный эталон §10.1).

.EXAMPLE
    ./build/bench-media.ps1
    ./build/bench-media.ps1 -Seconds 30 -Seeding 4194304
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [int]$Seconds = 180,
    [int]$Seeding = 20971520,
    [int]$BudgetSeconds = 240
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

if (-not $Exe) {
    $Exe = Join-Path $repo 'src\Roy.Desktop\bin\Debug\net10.0\Roy.exe'
}
if (-not (Test-Path $Exe)) {
    throw "Не найден исполняемый файл: $Exe"
}
if (-not $Artifacts) {
    $Artifacts = Join-Path $repo 'docs\artifacts\bench'
}

New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

Write-Host "Стенд замеров §10.1: ролик $Seconds с, раздача $(([math]::Round($Seeding / 1MB, 1))) МБ" -ForegroundColor Cyan
Write-Host "Отчёт: $(Join-Path $Artifacts 'bench-media.json')"

# Приложение собрано как WinExe, поэтому обычный вызов не ждёт его завершения.
# Запускаем через Start-Process и ждём: иначе отчёт читается до его записи.
$process = Start-Process -FilePath $Exe -NoNewWindow -Wait -PassThru -ArgumentList @(
    '--bench=media'
    "--bench-artifacts=$Artifacts"
    "--bench-seconds=$Seconds"
    "--bench-seeding=$Seeding"
    "--bench-budget=$($BudgetSeconds * 1000)"
)

if ($process.ExitCode -ne 0) {
    throw "Стенд завершился с кодом $($process.ExitCode)"
}

Write-Host "Готово." -ForegroundColor Green
