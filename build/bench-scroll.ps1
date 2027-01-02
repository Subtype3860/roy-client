<#
.SYNOPSIS
    Замер прокрутки ленты §10.1 (AC-15): кадры настоящего окна.

.DESCRIPTION
    Запускает приложение в режиме стенда (--bench=scroll) и печатает отчёт:
      * время кадра прокрутки: медиана, 95-й перцентиль, худший кадр;
      * раскладка и отрисовка кадра по отдельности;
      * холодный старт (первые кадры) и кадр без перерисовки;
      * сколько карточек создано в кадре (виртуализация);
      * снимок отрисованного кадра scroll-frame.png.

    Стенд рисует кадры по-настоящему: окно открывается в headless-режиме с
    движком Skia, поэтому измеряется работа потока интерфейса, а не пустота.

    Полный отчёт сохраняется в docs/artifacts/bench-scroll/bench-scroll.json.

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для артефактов и отчёта. По умолчанию — docs/artifacts/bench-scroll.

.PARAMETER Posts
    Число постов в ленте. По умолчанию — 1000 (§10.1: список из 1000 постов).

.PARAMETER Steps
    Число измеренных кадров прокрутки. По умолчанию — 120.

.PARAMETER Step
    Шаг прокрутки, px. По умолчанию — 120 (быстрая прокрутка).

.EXAMPLE
    ./build/bench-scroll.ps1
    ./build/bench-scroll.ps1 -Steps 300 -Step 60
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [int]$Posts = 1000,
    [int]$Steps = 120,
    [int]$Step = 120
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
    $Artifacts = Join-Path $repo 'docs\artifacts\bench-scroll'
}

New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

Write-Host "Стенд прокрутки §10.1: постов $Posts, кадров $Steps, шаг $Step px" -ForegroundColor Cyan
Write-Host "Отчёт: $(Join-Path $Artifacts 'bench-scroll.json')"

# Приложение собрано как WinExe, поэтому обычный вызов не ждёт его завершения.
# Запускаем через Start-Process и ждём: иначе отчёт читается до его записи.
$process = Start-Process -FilePath $Exe -NoNewWindow -Wait -PassThru -ArgumentList @(
    '--bench=scroll'
    "--bench-artifacts=$Artifacts"
    "--bench-posts=$Posts"
    "--bench-scroll-steps=$Steps"
    "--bench-scroll-step=$Step"
)

if ($process.ExitCode -ne 0) {
    throw "Стенд завершился с кодом $($process.ExitCode)"
}

Write-Host "Готово." -ForegroundColor Green
