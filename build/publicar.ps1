#Requires -Version 5.1
<#
.SYNOPSIS
    Compila, testa e publica o Lts Particionador win em portable\ (self-contained, single-file, win-x64).
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File build\publicar.ps1
#>
[CmdletBinding()]
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$portable = Join-Path $root 'portable'

function Find-Dotnet {
    foreach ($c in @("$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe", "$env:ProgramFiles\dotnet\dotnet.exe")) {
        if (Test-Path $c) { return $c }
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw '.NET 10 SDK não encontrado.'
}

$dotnet = Find-Dotnet
$env:DOTNET_ROOT = Split-Path -Parent $dotnet
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

if (-not $SkipTests) {
    & $dotnet test (Join-Path $root 'tests\LtsParticionadorWin.Tests\LtsParticionadorWin.Tests.csproj') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Os testes falharam.' }
}

if (Test-Path $portable) { Remove-Item $portable -Recurse -Force }
New-Item -ItemType Directory -Force $portable | Out-Null

$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true', '-p:DebugType=none', '-p:DebugSymbols=false',
    '--nologo', '-v', 'q', '-o', $portable)

& $dotnet publish (Join-Path $root 'src\LtsParticionadorWin.Cli\LtsParticionadorWin.Cli.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Falha ao publicar mp.exe.' }
& $dotnet publish (Join-Path $root 'src\LtsParticionadorWin.App\LtsParticionadorWin.App.csproj') @common
if ($LASTEXITCODE -ne 0) { throw 'Falha ao publicar LtsParticionadorWin.exe.' }

foreach ($doc in 'README.md', 'LICENSE', 'DISCLAIMER.txt') {
    Copy-Item (Join-Path $root $doc) (Join-Path $portable $doc) -Force
}

Get-ChildItem $portable | Select-Object Name, Length | Format-Table -AutoSize
