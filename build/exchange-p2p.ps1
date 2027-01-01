<#
.SYNOPSIS
    Сквозной прогон обмена между двумя экземплярами приложения «Рой»
    (AC-02, AC-03, AC-07, AC-09, AC-11): лента, комментарии, личные сообщения и раздача медиа.

.DESCRIPTION
    Поднимаются два независимых процесса приложения:
      * автор создаёт личный канал, самодостаточное приглашение в него (§8.1),
        включает читателя в состав авторов вместе с ключом X25519 (AU-02, DM-02),
        публикует новость, фото и комментарий;
      * читатель входит по приглашению, получает ленту, комментирует новость,
        пишет личное сообщение и скачивает фото по P2P с проверкой подписанного хеша.

    Обмен идёт по сети libp2p между двумя настоящими процессами: тот же бинарник
    приложения, только без окна.

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для отчётов. По умолчанию — docs/artifacts/exchange-p2p.

.PARAMETER Timeout
    Предел ожидания обмена, секунд.

.EXAMPLE
    ./build/exchange-p2p.ps1
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [int]$Timeout = 120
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
    $Artifacts = Join-Path $repo 'docs\artifacts\exchange-p2p'
}

$work = Join-Path $repo 'build\.exchange-p2p'
# Каталог обмена очищается полностью: старый инвайт или адрес пира сломали бы прогон.
if (Test-Path $work) { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
$exchange = Join-Path $work 'exchange'
New-Item -ItemType Directory -Force -Path $exchange | Out-Null
New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

$authorReport = Join-Path $Artifacts 'author-report.json'
$readerReport = Join-Path $Artifacts 'reader-report.json'

Write-Host "Запуск двух экземпляров приложения: $Exe (предел ожидания $Timeout с)"

$author = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = (Join-Path $work 'author') } -ArgumentList @("--exchange=author", "--exchange-dir=$exchange", "--exchange-report=$authorReport", "--exchange-timeout=$Timeout") -RedirectStandardOutput (Join-Path $work 'author.out.log') -RedirectStandardError (Join-Path $work 'author.err.log')

# Читатель входит по приглашению: ждём, пока автор его опубликует.
$inviteFile = Join-Path $exchange 'exchange-invite.txt'
$inviteDeadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $inviteDeadline -and -not (Test-Path $inviteFile)) {
    Start-Sleep -Milliseconds 250
}
if (-not (Test-Path $inviteFile)) {
    Stop-Process -Id $author.Id -Force -ErrorAction SilentlyContinue
    throw "Автор не опубликовал приглашение в канал."
}

$reader = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = (Join-Path $work 'reader') } -ArgumentList @("--exchange=reader", "--exchange-dir=$exchange", "--exchange-report=$readerReport", "--exchange-timeout=$Timeout") -RedirectStandardOutput (Join-Path $work 'reader.out.log') -RedirectStandardError (Join-Path $work 'reader.err.log')

$limit = (Get-Date).AddSeconds($Timeout + 60)
while ((Get-Date) -lt $limit) {
    if ($author.HasExited -and $reader.HasExited) { break }
    Start-Sleep -Milliseconds 500
}
if (-not $author.HasExited) { Stop-Process -Id $author.Id -Force -ErrorAction SilentlyContinue }
if (-not $reader.HasExited) { Stop-Process -Id $reader.Id -Force -ErrorAction SilentlyContinue }

$authorExit = $author.ExitCode
$readerExit = $reader.ExitCode

Write-Host ''
Write-Host '--- отчёт автора ---'
if (Test-Path $authorReport) { Get-Content $authorReport -Raw } else { Write-Host 'отчёт отсутствует' }
Write-Host '--- отчёт читателя ---'
if (Test-Path $readerReport) { Get-Content $readerReport -Raw } else { Write-Host 'отчёт отсутствует' }
Write-Host '--- журналы ---'
foreach ($name in 'author.out.log', 'author.err.log', 'reader.out.log', 'reader.err.log') {
    $path = Join-Path $work $name
    if ((Test-Path $path) -and (Get-Item $path).Length -gt 0) {
        Write-Host "[$name]"
        Get-Content $path -Raw
    }
}

$failures = @()
if ($authorExit -ne 0) { $failures += "автор завершился с кодом $authorExit" }
if ($readerExit -ne 0) { $failures += "читатель завершился с кодом $readerExit" }
foreach ($file in $authorReport, $readerReport) {
    if (-not (Test-Path $file)) { $failures += "нет файла: $file" }
}

$authorJson = $null
$readerJson = $null
if (Test-Path $authorReport) { $authorJson = Get-Content $authorReport -Raw | ConvertFrom-Json }
if (Test-Path $readerReport) { $readerJson = Get-Content $readerReport -Raw | ConvertFrom-Json }

if ($authorJson) {
    if (-not $authorJson.PostPublished) { $failures += 'автор: новость не опубликована' }
    if (-not $authorJson.MediaPublished) { $failures += 'автор: фото не опубликовано' }
    if (-not $authorJson.CommentReceived) { $failures += 'автор: комментарий читателя не получен' }
    if (-not $authorJson.DirectMessageReceived) { $failures += 'автор: личное сообщение читателя не получено' }
}

if ($readerJson) {
    if (-not $readerJson.PostReceived) { $failures += 'читатель: новость не получена' }
    if (-not $readerJson.MediaPostReceived) { $failures += 'читатель: новость с фото не получена' }
    if (-not $readerJson.MediaFileReceived) { $failures += 'читатель: файл не получен по P2P или хеш не совпал' }
    if (-not $readerJson.CommentReceived) { $failures += 'читатель: комментарий автора не получен' }
    if (-not $readerJson.CommentPublished) { $failures += 'читатель: комментарий не опубликован' }
    if (-not $readerJson.DirectMessageSent) { $failures += 'читатель: личное сообщение не отправлено' }
    if (-not $readerJson.DirectMessageReceived) { $failures += 'читатель: личное сообщение автора не получено' }
}

# Хеш файла у обеих сторон должен совпасть: автор публиковал этот файл (AC-03).
if ($authorJson -and $readerJson) {
    if ($authorJson.MediaSha256 -ne $readerJson.MediaSha256) {
        $failures += "хеш файла не совпал: автор $($authorJson.MediaSha256), читатель $($readerJson.MediaSha256)"
    }
    if ($readerJson.MediaBytes -le 0) { $failures += 'читатель: файл получен нулевой длины' }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host 'ПРОГОН НЕ ПРОШЁЛ:'
    foreach ($item in $failures) { Write-Host " - $item" }
    exit 1
}

Write-Host ''
Write-Host 'ПРОГОН ПРОШЁЛ: лента, комментарии, личные сообщения и раздача медиа между двумя экземплярами.'
exit 0
