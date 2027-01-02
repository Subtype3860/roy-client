<#
.SYNOPSIS
    Долгий прогон фазера протокола (AC-13).

.DESCRIPTION
    Запускает фазер-стенд (src/Roy.Fuzz) по парсерам протокола: CBOR, контейнеры
    WebM и WebP, JSON и текстовые ссылки. Стенд мутирует корпус и следит за тем,
    чтобы разбор не падал, не зависал и не текла памятью.

    Прогон детерминированный: зерно мутатора и номер итерации задают вход, поэтому
    находку можно повторить через --replay=файл. Находки складываются в каталог
    артефактов: рядом с входом лежит описание, что сломалось.

    Код возврата стенда: 0 — находок нет, 2 — находки, 1 — ошибка команды,
    3 — прогон прерван.

.PARAMETER Seconds
    Время прогона на каждую цель, секунд. По умолчанию — 60.

.PARAMETER Target
    Цели через запятую: cbor, webm, webp, json, text. По умолчанию — все.

.PARAMETER Artifacts
    Каталог для находок. По умолчанию — docs/artifacts/fuzz.

.PARAMETER Configuration
    Конфигурация сборки: Release или Debug. По умолчанию — Release.

.EXAMPLE
    ./build/fuzz-long.ps1 -Seconds 60
    ./build/fuzz-long.ps1 -Seconds 900 -Target cbor,webm
#>
param(
    [int]$Seconds = 60,
    [string]$Target = '',
    [string]$Artifacts = '',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

if (-not $Artifacts) {
    $Artifacts = Join-Path $repo 'docs\artifacts\fuzz'
}

New-Item -ItemType Directory -Force -Path $Artifacts | Out-Null

$arguments = @('--fuzz', "--seconds=$Seconds", "--artifacts=$Artifacts")

foreach ($name in ($Target -split ',' | Where-Object { $_.Trim() })) {
    $arguments += "--target=$($name.Trim())"
}

Write-Host "Фазер протокола (AC-13): $Seconds с на цель, цели: $(if ($Target) { $Target } else { 'все' })" -ForegroundColor Cyan
Write-Host "Находки: $Artifacts"

dotnet run --project (Join-Path $repo 'src\Roy.Fuzz') -c $Configuration -- @arguments
$code = $LASTEXITCODE

if ($code -eq 2) {
    throw 'Фазер нашёл находки: смотрите каталог артефактов и повторите вход через --replay.'
}

if ($code -ne 0) {
    throw "Фазер-стенд завершился с кодом $code"
}

Write-Host 'Находок нет.' -ForegroundColor Green