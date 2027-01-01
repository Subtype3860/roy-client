<#
.SYNOPSIS
    Живая проверка квоты хранилища и прекращения раздачи удалённого файла (AC-05, MD-05).

.DESCRIPTION
    Поднимаются два узла libp2p в одном процессе приложения:
      * раздающий публикует фото и ролик, включает активный просмотр фото
        и публикует ещё один фото — кэш переполняется, ролик вытесняется
        раньше фото, активный просмотр не трогается (MD-05);
      * читатель скачивает пережившее фото по P2P с проверкой подписанного
        хеша; во время загрузки его кэш переполняется — неактивный старый
        файл вытесняется, активная загрузка остаётся на месте;
      * вытесненный ролик больше не отдаётся: пир не может его скачать.

    Проверяются все требования приёмки AC-05: занято не выше лимита,
    резерв свободного места соблюдён, ролик вытесняется раньше фото,
    активный просмотр и активная загрузка не вытесняются, удалённые
    файлы больше не сидируются.

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для отчёта. По умолчанию — docs/artifacts/quota-p2p.

.PARAMETER Limit
    Лимит кэша в байтах. По умолчанию — 1 ГБ, как в приёмочном сценарии AC-05.

.PARAMETER Timeout
    Предел ожидания проверки, секунд.

.EXAMPLE
    ./build/quota-p2p.ps1
    ./build/quota-p2p.ps1 -Limit 67108864
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [long]$Limit = 1073741824,
    [int]$Timeout = 900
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
    $Artifacts = Join-Path $repo 'docs\artifacts\quota-p2p'
}

$work = Join-Path $repo 'build\.quota-p2p'
New-Item -ItemType Directory -Force -Path $work | Out-Null
New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

$report = Join-Path $Artifacts 'quota-report.json'
$outLog = Join-Path $work 'quota.out.log'
$errLog = Join-Path $work 'quota.err.log'

Write-Host "Проверка квоты хранилища: лимит $Limit байт, предел ожидания $Timeout с"

$process = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = $work } -ArgumentList @(
    '--quota-check',
    "--quota-data=$work",
    "--quota-report=$report",
    "--quota-limit=$Limit"
) -RedirectStandardOutput $outLog -RedirectStandardError $errLog

$null = $process.WaitForExit($Timeout * 1000)
if (-not $process.HasExited) {
    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    throw "Проверка квоты не уложилась в $Timeout с."
}

$exit = $process.ExitCode

Write-Host ''
Write-Host '--- отчёт проверки ---'
if (Test-Path $report) {
    Get-Content $report -Raw
} else {
    Write-Host 'отчёт отсутствует'
}

Write-Host ''
Write-Host '--- журналы ---'
foreach ($path in $outLog, $errLog) {
    if ((Test-Path $path) -and (Get-Item $path).Length -gt 0) {
        Write-Host "[$([System.IO.Path]::GetFileName($path))]"
        Get-Content $path -Raw
    }
}

$json = $null
if (Test-Path $report) {
    $json = Get-Content $report -Raw | ConvertFrom-Json
}

$failures = @()
if ($exit -ne 0) { $failures += "проверка завершилась с кодом $exit" }
if (-not $json) {
    $failures += "нет отчёта: $report"
} else {
    if (-not $json.VideoEvictedFirst) { $failures += 'ролик не вытеснен первым' }
    if (-not $json.ActivePhotoSurvived) { $failures += 'активный просмотр вытеснен' }
    if (-not $json.ActiveDownloadStarted) { $failures += 'активная загрузка не началась' }
    if (-not $json.ActiveDownloadSurvived) { $failures += 'активная загрузка вытеснена' }
    if (-not $json.OldFileEvicted) { $failures += 'неактивный старый файл не вытеснен' }
    if (-not $json.PhotoFetched) { $failures += 'переживший файл не скачан по P2P' }
    if ($json.PhotoSha256 -ne $json.PhotoSha256Expected) { $failures += 'хеш скачанного файла не совпал' }
    if ($json.EvictedServed) { $failures += 'вытесненный файл всё ещё раздаётся' }
    if (-not $json.SeederWithinLimit) { $failures += 'на раздающем занято больше лимита' }
    if (-not $json.ReaderWithinLimit) { $failures += 'на читателе занято больше лимита' }
    if (-not $json.ReserveOk) { $failures += 'резерв свободного места не соблюдён' }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host 'ПРОГОН НЕ ПРОШЁЛ:'
    foreach ($item in $failures) { Write-Host " - $item" }
    exit 1
}

Write-Host ''
Write-Host 'ПРОГОН ПРОШЁЛ: квота хранилища соблюдена, вытесненный файл больше не раздаётся.'
exit 0
