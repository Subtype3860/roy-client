<#
.SYNOPSIS
    Сквозной прогон продуктового звонка 1:1 между двумя экземплярами приложения «Рой» (§5.10, CA-01…CA-09).

.DESCRIPTION
    Поднимаются два независимых процесса приложения с экраном «Звонок»:
      * вызываемый публикует свой адрес входа и ждёт входящего вызова;
      * вызывающий звонит по этому адресу и отправляет видео и звук.
    Сигналинг идёт по P2P-каналу (call.offer / call.answer / call.ice), медиа — напрямую
    по WebRTC с DTLS-SRTP. Двусторонний поток: два соединения, по одному на направление.

    Прогон проверяет след звонка обоих экземпляров (состояние active, принятые кадры и звук)
    и снимает экраны обоих окон (§9.2, экраны 11–12).

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для следов звонка и снимков экрана. По умолчанию — docs/artifacts/call-ui.

.PARAMETER Seconds
    Через сколько секунд снимаются экраны и завершается прогон.

.EXAMPLE
    ./build/call-ui-p2p.ps1
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [int]$Seconds = 25,
    [int]$Timeout = 120,
    [switch]$RequireRealCamera,
    [string]$AdvertisedHost = '127.0.0.1',
    [int]$CallerPort = 9101,
    [int]$CalleePort = 9102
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
    $Artifacts = Join-Path $repo 'docs\artifacts\call-ui'
}

$work = Join-Path $repo 'build\.call-ui'
if (Test-Path $work) { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $work | Out-Null
New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

$calleeAddress = Join-Path $work 'callee-address.txt'
$calleeTrace = Join-Path $Artifacts 'callee-trace.log'
$callerTrace = Join-Path $Artifacts 'caller-trace.log'
$calleeShot = Join-Path $Artifacts 'callee-call.png'
$callerShot = Join-Path $Artifacts 'caller-call.png'

# Старые следы и снимки удаляются: иначе прогон читает результат прошлого запуска.
foreach ($stale in $calleeTrace, $callerTrace, $calleeShot, $callerShot, "$calleeShot.error.txt", "$callerShot.error.txt") {
    if (Test-Path $stale) { Remove-Item -Force $stale -ErrorAction SilentlyContinue }
}

Write-Host "Запуск двух экземпляров приложения с экраном «Звонок»: $Exe"

# Вызываемый: публикует адрес и принимает входящий вызов с видео.
$callee = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = (Join-Path $work 'callee') } -ArgumentList @(
    '--screen=call',
    "--call-host=$AdvertisedHost",
    "--listen-port=$CalleePort",
    "--call-export=$calleeAddress",
    "--call-trace=$calleeTrace",
    '--call-auto=accept',
    "--screenshot=$calleeShot",
    "--screenshot-delay=$Seconds"
) -RedirectStandardOutput (Join-Path $work 'callee.out.log') -RedirectStandardError (Join-Path $work 'callee.err.log')

$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline -and -not (Test-Path $calleeAddress)) {
    Start-Sleep -Milliseconds 250
}
if (-not (Test-Path $calleeAddress)) {
    Stop-Process -Id $callee.Id -Force -ErrorAction SilentlyContinue
    throw "Вызываемый не опубликовал адрес входа."
}

$peerAddress = (Get-Content $calleeAddress -Raw).Trim()
Write-Host "Адрес вызываемого: $peerAddress"

# Вызывающий: звонит по адресу вызываемого и отправляет видео и звук.
$caller = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = (Join-Path $work 'caller') } -ArgumentList @(
    '--screen=call',
    "--call-host=$AdvertisedHost",
    "--listen-port=$CallerPort",
    "--call-peer=$peerAddress",
    "--call-trace=$callerTrace",
    '--call-auto=call',
    "--screenshot=$callerShot",
    "--screenshot-delay=$Seconds"
) -RedirectStandardOutput (Join-Path $work 'caller.out.log') -RedirectStandardError (Join-Path $work 'caller.err.log')

# Ждём, пока оба экземпляра дойдут до состояния active и примут медиа.
$limit = (Get-Date).AddSeconds($Timeout)
$connected = $false
while ((Get-Date) -lt $limit) {
    $callerTraceText = if (Test-Path $callerTrace) { Get-Content $callerTrace -Raw } else { '' }
    $calleeTraceText = if (Test-Path $calleeTrace) { Get-Content $calleeTrace -Raw } else { '' }

    if ($callerTraceText -match 'state=Active' -and $calleeTraceText -match 'state=Active') {
        $connected = $true
        break
    }

    if ($caller.HasExited -and $callee.HasExited) { break }
    Start-Sleep -Milliseconds 500
}

# Ждём снимков экранов: они снимаются приложением по таймеру.
# Приложение пишет снимок целиком (через временный файл), поэтому размер
# перестаёт меняться сразу после появления файла.
$shotLimit = (Get-Date).AddSeconds($Timeout)
$ready = $false
while ((Get-Date) -lt $shotLimit) {
    $complete = $true

    foreach ($file in $callerShot, $calleeShot) {
        if (-not (Test-Path $file) -or (Get-Item $file).Length -lt 5000) {
            $complete = $false
        }
    }

    if ($complete) {
        $ready = $true
        break
    }

    if ($caller.HasExited -and $callee.HasExited) { break }
    Start-Sleep -Milliseconds 300
}

# Дополнительная пауза: размер снимков не должен меняться.
if ($ready) {
    $previous = -1

    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 250
        $current = 0

        foreach ($file in $callerShot, $calleeShot) {
            if (Test-Path $file) { $current += (Get-Item $file).Length }
        }

        if ($current -eq $previous) { break }
        $previous = $current
    }
}

if (-not $caller.HasExited) { Stop-Process -Id $caller.Id -Force -ErrorAction SilentlyContinue }
if (-not $callee.HasExited) { Stop-Process -Id $callee.Id -Force -ErrorAction SilentlyContinue }

Write-Host ''
Write-Host '--- след вызывающего ---'
if (Test-Path $callerTrace) { Get-Content $callerTrace } else { Write-Host 'след отсутствует' }
Write-Host '--- след вызываемого ---'
if (Test-Path $calleeTrace) { Get-Content $calleeTrace } else { Write-Host 'след отсутствует' }

$failures = @()

foreach ($name in 'caller.out.log', 'caller.err.log', 'callee.out.log', 'callee.err.log') {
    $path = Join-Path $work $name
    if ((Test-Path $path) -and (Get-Item $path).Length -gt 0) {
        Write-Host "--- $name ---"
        Get-Content $path -Raw
    }
}

foreach ($file in $callerTrace, $calleeTrace) {
    if (-not (Test-Path $file)) {
        $failures += "нет следа звонка: $file"
    }
}

foreach ($file in $callerShot, $calleeShot) {
    if (-not (Test-Path $file)) {
        $failures += "нет снимка экрана: $file"
    }
    elseif ((Get-Item $file).Length -lt 5000) {
        $failures += "снимок экрана подозрительно мал: $file"
    }
}

if (-not $connected) {
    $failures += 'звонок не дошёл до состояния active'
}

# Медиа в обоих направлениях: принятые кадры и пакеты в следе.
$callerText = if (Test-Path $callerTrace) { Get-Content $callerTrace -Raw } else { '' }
$calleeText = if (Test-Path $calleeTrace) { Get-Content $calleeTrace -Raw } else { '' }

if ($callerText -notmatch 'received=[1-9]') { $failures += 'вызывающий: принятый поток пуст' }
if ($calleeText -notmatch 'received=[1-9]') { $failures += 'вызываемый: принятый поток пуст' }

# Устройства, использованные в звонке: движок пишет их при старте медиа (§4.2).
# По этой строке видно, какая камера и какой микрофон были в деле.
$devicePattern = 'devices camera="([^"]*)"(?: cameraError="([^"]*)")? mic="([^"]*)" speaker="([^"]*)"'

# Камер на машине одна, и второй экземпляр может честно взять запасной узор:
# гейт требует, чтобы настоящую камеру использовал хотя бы один из них.
$realCameraSides = 0

foreach ($side in @(
    @{ Name = 'вызывающий'; Text = $callerText },
    @{ Name = 'вызываемый'; Text = $calleeText })) {
    $match = [regex]::Match($side.Text, $devicePattern)

    if (-not $match.Success) {
        $failures += ('{0}: в следе нет строки устройств' -f $side.Name)
        continue
    }

    # Источник кадров уточняется, когда настоящая камера открывается: в следе
    # это отдельная строка, и для проверки берётся последнее упоминание.
    $sources = [regex]::Matches($side.Text, '(?:camera|source)="([^"]*)"')
    $camera = if ($sources.Count -gt 0) { $sources[$sources.Count - 1].Groups[1].Value } else { $match.Groups[1].Value }

    Write-Host ('--- устройства ({0}) ---' -f $side.Name)
    Write-Host ('  камера:    {0}' -f $camera)

    if (-not [string]::IsNullOrWhiteSpace($match.Groups[2].Value)) {
        Write-Host ('  ошибка:    {0}' -f $match.Groups[2].Value)
    }

    Write-Host ('  микрофон:  {0}' -f $match.Groups[3].Value)
    Write-Host ('  динамики:  {0}' -f $match.Groups[4].Value)

    if ($RequireRealCamera) {
        if ([string]::IsNullOrWhiteSpace($camera)) {
            $failures += ('{0}: источник кадров не назван' -f $side.Name)
        }
        elseif ($camera -notmatch 'Тестовый узор') {
            $realCameraSides++
        }
    }
}

if ($RequireRealCamera -and $realCameraSides -eq 0) {
    $failures += 'ни один экземпляр не использовал настоящую камеру'
}

if ($failures.Count -eq 0) {
    Write-Host ''
    Write-Host 'Сквозной прогон продуктового звонка в интерфейсе: УСПЕХ' -ForegroundColor Green
    exit 0
}

Write-Host ''
Write-Host 'Сквозной прогон продуктового звонка в интерфейсе: НЕУСПЕХ' -ForegroundColor Red
foreach ($failure in $failures) { Write-Host " - $failure" }
exit 1
