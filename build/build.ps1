<#
.SYNOPSIS
    Сборка, тесты и запуск клиента «Рой».
.EXAMPLE
    ./build/build.ps1 -Run
#>
[CmdletBinding()]
param(
    [switch]$Run,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root

try {
    Write-Host '==> Сборка решения' -ForegroundColor Cyan
    dotnet build Roy.slnx -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw 'Сборка не удалась.' }

    Write-Host '==> Тесты' -ForegroundColor Cyan
    dotnet run --project tests/Roy.Core.Tests -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Тесты не пройдены.' }

    if ($Run) {
        Write-Host '==> Запуск клиента' -ForegroundColor Cyan
        dotnet run --project src/Roy.Desktop -c $Configuration --no-build
    }
}
finally {
    Pop-Location
}
