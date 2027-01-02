<#
.SYNOPSIS
    Замер показателей интерфейса §10.1 (AC-15): постраничная лента, локальное
    сохранение публикации, проверка орфографии, отклик перемотки и память.

.DESCRIPTION
    Запускает приложение в режиме стенда (--bench=ui) и печатает отчёт:
      * кэшированная лента: время первой страницы на холодной и прогретой базе;
      * постраничная стоимость: медиана страницы, время карточек в потоке интерфейса;
      * локальное сохранение публикации;
      * проверка орфографии: миллисекунд на слово;
      * отклик перемотки: до первого кадра и уточнение до точного;
      * управляемая память и рабочий набор процесса.

    Полный отчёт сохраняется в docs/artifacts/bench-ui/bench-ui.json.

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для арфактов и отчёта. По умолчанию — docs/artifacts/bench-ui.

.PARAMETER Posts
    Число постов в ленте. По умолчанию — 1000 (§10.1: список из 1000 постов).

.EXAMPLE
    ./build/bench-ui.ps1
    ./build/bench-ui.ps1 -Posts 5000
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [int]$Posts = 1000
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
    $Artifacts = Join-Path $repo 'docs\artifacts\bench-ui'
}

New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

Write-Host "Стенд показателей интерфейса §10.1: постов $Posts" -ForegroundColor Cyan
Write-Host "Отчёт: $(Join-Path $Artifacts 'bench-ui.json')"

# Приложение собрано как WinExe, поэтому обычный вызов не ждёт его завершения.
# Запускаем через Start-Process и ждём: иначе отчёт читается до его записи.
$process = Start-Process -FilePath $Exe -NoNewWindow -Wait -PassThru -ArgumentList @(
    '--bench=ui'
    "--bench-artifacts=$Artifacts"
    "--bench-posts=$Posts"
)

if ($process.ExitCode -ne 0) {
    throw "Стенд завершился с кодом $($process.ExitCode)"
}

Write-Host "Готово." -ForegroundColor Green
