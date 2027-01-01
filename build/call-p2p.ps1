<#
.SYNOPSIS
    Сквозной прогон звонка между двумя экземплярами приложения «Рой» (PoC этапа 0, §5.10).

.DESCRIPTION
    Поднимаются два независимых процесса приложения:
      * вызывающий создаёт личный канал, самодостаточное приглашение в него (§8.1)
        и отправляет предложение звонка по своему слоту «a»;
      * вызываемый принимает приглашение, попадает в тот же канал, отвечает по слоту «a»
        и предлагает свой поток по слоту «b».
    Сигналинг (call.offer / call.answer / call.ice) идёт по P2P-каналу libp2p;
    каждый сигнал называет свой слот, поэтому соединения не путаются.
    Медиа — напрямую по WebRTC с DTLS-SRTP: видео VP9 и звук Opus в обе стороны.
    Каждая сторона пишет принятый поток в свой контейнер WebM, оба проверяются валидатором §5.8.

    Параметр -Response задаёт ответ вызываемого:
      answer — вызов принят: медиа, запись WebM и штатное завершение (call.hangup / call.ended);
      reject — вызов отклонён: в сеть уходит call.reject, звонок не состоится;
      busy   — вызываемый занят: в сеть уходит call.busy, звонок не состоится.

.PARAMETER Exe
    Путь к исполняемому файлу приложения. По умолчанию — сборка в src/Roy.Desktop/bin/Debug.

.PARAMETER Artifacts
    Каталог для отчётов и записанных WebM. По умолчанию — docs/artifacts/call-p2p.

.EXAMPLE
    ./build/call-p2p.ps1
    ./build/call-p2p.ps1 -Response reject
    ./build/call-p2p.ps1 -Response busy
#>
param(
    [string]$Exe = '',
    [string]$Artifacts = '',
    [int]$Seconds = 10,
    [int]$Timeout = 90,
    [string]$Profile = '854x480@30',
    [string]$AdvertisedHost = '127.0.0.1',
    [ValidateSet('answer', 'reject', 'busy')]
    [string]$Response = 'answer'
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
    $Artifacts = Join-Path $repo 'docs\artifacts\call-p2p'
}

# Отказы и занятость сохраняются отдельными файлами: основной прогон не перетирается.
$tag = if ($Response -eq 'answer') { '' } else { "-$Response" }

$work = Join-Path $repo 'build\.call-p2p'
# Каталог обмена очищается полностью: старый инвайт или адрес пира сломали бы прогон.
if (Test-Path $work) { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
$exchange = Join-Path $work 'exchange'
New-Item -ItemType Directory -Force -Path $exchange | Out-Null
New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

$callerReport = Join-Path $Artifacts "caller-report$tag.json"
$calleeReport = Join-Path $Artifacts "callee-report$tag.json"
$callerWebm = Join-Path $Artifacts "caller-stream$tag.webm"
$calleeWebm = Join-Path $Artifacts "callee-stream$tag.webm"

$common = @(
    "--call-dir=$exchange",
    "--call-profile=$Profile",
    "--call-seconds=$Seconds",
    "--call-timeout=$Timeout",
    "--call-host=$AdvertisedHost"
)

Write-Host "Запуск двух экземпляров приложения: $Exe (ответ вызываемого: $Response)"

$caller = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = (Join-Path $work 'caller') } -ArgumentList (@("--call=caller", "--call-response=$Response", "--call-report=$callerReport", "--call-webm=$callerWebm") + $common) -RedirectStandardOutput (Join-Path $work 'caller.out.log') -RedirectStandardError (Join-Path $work 'caller.err.log')

# Вызывающий публикует приглашение в канал — по нему второй экземпляр войдёт в тот же канал.
$inviteFile = Join-Path $exchange 'invite.txt'
$inviteDeadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $inviteDeadline -and -not (Test-Path $inviteFile)) {
    Start-Sleep -Milliseconds 250
}
if (-not (Test-Path $inviteFile)) {
    Stop-Process -Id $caller.Id -Force -ErrorAction SilentlyContinue
    throw "Вызывающий не опубликовал приглашение в канал."
}

$callee = Start-Process -FilePath $Exe -PassThru -NoNewWindow -Environment @{ ROY_DATA_ROOT = (Join-Path $work 'callee') } -ArgumentList (@("--call=callee", "--call-response=$Response", "--call-report=$calleeReport", "--call-webm=$calleeWebm") + $common) -RedirectStandardOutput (Join-Path $work 'callee.out.log') -RedirectStandardError (Join-Path $work 'callee.err.log')

$limit = (Get-Date).AddSeconds($Timeout + 120)
while ((Get-Date) -lt $limit) {
    if ($caller.HasExited -and $callee.HasExited) { break }
    Start-Sleep -Milliseconds 500
}
if (-not $caller.HasExited) { Stop-Process -Id $caller.Id -Force -ErrorAction SilentlyContinue }
if (-not $callee.HasExited) { Stop-Process -Id $callee.Id -Force -ErrorAction SilentlyContinue }

$callerExit = $caller.ExitCode
$calleeExit = $callee.ExitCode

Write-Host ''
Write-Host '--- отчёт вызывающего ---'
if (Test-Path $callerReport) { Get-Content $callerReport -Raw } else { Write-Host 'отчёт отсутствует' }
Write-Host '--- отчёт вызываемого ---'
if (Test-Path $calleeReport) { Get-Content $calleeReport -Raw } else { Write-Host 'отчёт отсутствует' }
Write-Host '--- журналы ---'
foreach ($name in 'caller.out.log', 'caller.err.log', 'callee.out.log', 'callee.err.log') {
    $path = Join-Path $work $name
    if ((Test-Path $path) -and (Get-Item $path).Length -gt 0) {
        Write-Host "[$name]"
        Get-Content $path -Raw
    }
}

$failures = @()
if ($callerExit -ne 0) { $failures += "вызывающий завершился с кодом $callerExit" }
if ($calleeExit -ne 0) { $failures += "вызываемый завершился с кодом $calleeExit" }
foreach ($file in $callerReport, $calleeReport) {
    if (-not (Test-Path $file)) { $failures += "нет файла: $file" }
}

$callerJson = $null
$calleeJson = $null
if (Test-Path $callerReport) { $callerJson = Get-Content $callerReport -Raw | ConvertFrom-Json }
if (Test-Path $calleeReport) { $calleeJson = Get-Content $calleeReport -Raw | ConvertFrom-Json }

if ($Response -eq 'answer') {
    foreach ($file in $callerWebm, $calleeWebm) {
        if (-not (Test-Path $file)) { $failures += "нет файла: $file" }
    }

    # Содержательная проверка отчётов: оба соединения, DTLS-SRTP, медиа в обе стороны,
    # декодирование принятого потока и запись WebM.
    if ($callerJson) {
        if (-not $callerJson.Connected) { $failures += 'вызывающий: соединение не установлено' }
        if ($callerJson.SlotsConnected -ne 2) { $failures += "вызывающий: соединено слотов $($callerJson.SlotsConnected) вместо 2" }
        if (-not $callerJson.Secure) { $failures += 'вызывающий: DTLS-SRTP не завершён' }
        if ($callerJson.VideoFramesSent -lt 1) { $failures += 'вызывающий: кадры VP9 не отправлены' }
        if ($callerJson.VideoFramesReceived -lt 1) { $failures += 'вызывающий: кадры VP9 не получены' }
        if ($callerJson.AudioPacketsSent -lt 1) { $failures += 'вызывающий: пакеты Opus не отправлены' }
        if ($callerJson.AudioPacketsReceived -lt 1) { $failures += 'вызывающий: пакеты Opus не получены' }
        if ($callerJson.VideoFramesDecoded -lt 1) { $failures += 'вызывающий: принятый кадр не декодируется как VP9' }
        if ($callerJson.AudioPacketsDecoded -lt 1) { $failures += 'вызывающий: принятый пакет не декодируется как Opus' }
        if (-not $callerJson.WebmAccepted) { $failures += 'вызывающий: запись WebM не принята валидатором' }
        if ((Get-Item $callerWebm).Length -ne $callerJson.WebmBytes) { $failures += 'размер записи вызывающего не совпадает с отчётом' }
        if ($callerJson.HangupsSent -lt 1) { $failures += 'вызывающий: сигнал call.hangup не отправлен' }
        if (-not $callerJson.EndedReceived) { $failures += 'вызывающий: подтверждение call.ended не получено' }
        if ($callerJson.CallState -ne 'Ended') { $failures += "вызывающий: состояние звонка $($callerJson.CallState) вместо Ended" }
        if ($callerJson.TerminationSource -ne 'Local') { $failures += "вызывающий: источник завершения $($callerJson.TerminationSource)" }
    }
    if ($calleeJson) {
        if (-not $calleeJson.Connected) { $failures += 'вызываемый: соединение не установлено' }
        if ($calleeJson.SlotsConnected -ne 2) { $failures += "вызываемый: соединено слотов $($calleeJson.SlotsConnected) вместо 2" }
        if (-not $calleeJson.Secure) { $failures += 'вызываемый: DTLS-SRTP не завершён' }
        if ($calleeJson.VideoFramesSent -lt 1) { $failures += 'вызываемый: кадры VP9 не отправлены' }
        if ($calleeJson.VideoFramesReceived -lt 1) { $failures += 'вызываемый: кадры VP9 не получены' }
        if ($calleeJson.AudioPacketsSent -lt 1) { $failures += 'вызываемый: пакеты Opus не отправлены' }
        if ($calleeJson.AudioPacketsReceived -lt 1) { $failures += 'вызываемый: пакеты Opus не получены' }
        if ($calleeJson.VideoFramesDecoded -lt 1) { $failures += 'вызываемый: принятый кадр не декодируется как VP9' }
        if ($calleeJson.AudioPacketsDecoded -lt 1) { $failures += 'вызываемый: принятый пакет не декодируется как Opus' }
        if (-not $calleeJson.WebmAccepted) { $failures += 'вызываемый: запись WebM не принята валидатором' }
        if ((Get-Item $calleeWebm).Length -ne $calleeJson.WebmBytes) { $failures += 'размер записи вызываемого не совпадает с отчётом' }
        if (-not $calleeJson.HangupReceived) { $failures += 'вызываемый: сигнал call.hangup не получен' }
        if ($calleeJson.EndsSent -lt 1) { $failures += 'вызываемый: подтверждение call.ended не отправлено' }
        if ($calleeJson.CallState -ne 'Ended') { $failures += "вызываемый: состояние звонка $($calleeJson.CallState) вместо Ended" }
        if ($calleeJson.TerminationSource -ne 'Remote') { $failures += "вызываемый: источник завершения $($calleeJson.TerminationSource)" }
    }
}
else {
    # Отказ или занятость: медиа не передаётся, проверяется сам отказ и терминальное состояние.
    $expectedState = if ($Response -eq 'reject') { 'Rejected' } else { 'Busy' }

    if ($callerJson) {
        if ($Response -eq 'reject' -and -not $callerJson.RejectReceived) { $failures += 'вызывающий: отказ call.reject не получен' }
        if ($Response -eq 'busy' -and -not $callerJson.BusyReceived) { $failures += 'вызывающий: сигнал call.busy не получен' }
        if ($callerJson.CallState -ne $expectedState) { $failures += "вызывающий: состояние звонка $($callerJson.CallState) вместо $expectedState" }
        if ($callerJson.TerminationSource -ne 'Remote') { $failures += "вызывающий: источник завершения $($callerJson.TerminationSource)" }
        if ($callerJson.VideoFramesSent -ne 0) { $failures += 'вызывающий: медиа отправлено, хотя звонок отклонён' }
    }
    if ($calleeJson) {
        if ($Response -eq 'reject' -and -not $calleeJson.RejectSent) { $failures += 'вызываемый: отказ call.reject не отправлен' }
        if ($Response -eq 'busy' -and -not $calleeJson.BusySent) { $failures += 'вызываемый: сигнал call.busy не отправлен' }
        if ($calleeJson.CallState -ne $expectedState) { $failures += "вызываемый: состояние звонка $($calleeJson.CallState) вместо $expectedState" }
        if ($calleeJson.TerminationSource -ne 'Local') { $failures += "вызываемый: источник завершения $($calleeJson.TerminationSource)" }
        if ($calleeJson.Connected) { $failures += 'вызываемый: соединение установлено, хотя звонок отклонён' }
    }
}

if ($failures.Count -eq 0) {
    Write-Host ''
    Write-Host "Сквозной прогон звонка между двумя экземплярами приложения ($Response): УСПЕХ" -ForegroundColor Green
    exit 0
}

Write-Host ''
Write-Host "Сквозной прогон звонка ($Response): НЕУСПЕХ" -ForegroundColor Red
foreach ($failure in $failures) { Write-Host " - $failure" }
exit 1
