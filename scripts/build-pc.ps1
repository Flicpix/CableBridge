#Requires -Version 5.1
<#
.SYNOPSIS
    Publishes the Windows client (pc\CableBridge) as a self-contained single-file CableBridge.exe.

.PARAMETER OutDir
    Output directory. Default: <repo>\dist.

.PARAMETER Version
    Product version stamped into the executable.

.PARAMETER Dotnet
    Path to dotnet.exe. Defaults to dotnet from PATH or %LOCALAPPDATA%\dotnet-sdk\dotnet.exe.
#>
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$OutDir = '',
    [string]$Version = '1.1.0',
    [string]$Dotnet = ''
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'pc\CableBridge\CableBridge.csproj'
if (-not (Test-Path $proj)) { throw "Не найден проект: $proj" }
if (-not $OutDir) { $OutDir = Join-Path $root 'dist' }

# A machine may have a runtime-only host in PATH (C:\Program Files\dotnet) next to a real SDK
# installed elsewhere, so every candidate is probed with `--list-sdks` before it is used.
$dotnetCandidates = @()
if ($Dotnet) { $dotnetCandidates += $Dotnet }
if ($env:DOTNET_ROOT) { $dotnetCandidates += (Join-Path $env:DOTNET_ROOT 'dotnet.exe') }
if ($env:LOCALAPPDATA) { $dotnetCandidates += (Join-Path $env:LOCALAPPDATA 'dotnet-sdk\dotnet.exe') }
$cmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmd) { $dotnetCandidates += $cmd.Source }
$dotnetCandidates += 'C:\Program Files\dotnet\dotnet.exe'

$dotnetExe = ''
foreach ($c in $dotnetCandidates) {
    if (-not $c -or -not (Test-Path $c)) { continue }
    $sdks = & $c --list-sdks 2>$null
    if ($LASTEXITCODE -eq 0 -and $sdks) { $dotnetExe = $c; break }
}
if (-not $dotnetExe) { throw '.NET SDK 8 не найден: установите его или укажите -Dotnet <путь к dotnet.exe>' }

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

Write-Host "[1/2] dotnet publish ($Configuration, $Runtime, версия $Version) ..."
# Do not redirect stderr here: Windows PowerShell 5.1 turns dotnet's progress output on stderr
# into terminating errors when $ErrorActionPreference is 'Stop'.
& $dotnetExe publish $proj -c $Configuration -r $Runtime --self-contained true -o $OutDir `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false `
    -p:Version=$Version -p:InformationalVersion=$Version | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

$exe = Join-Path $OutDir 'CableBridge.exe'
if (-not (Test-Path $exe)) { throw "Не найден результат сборки: $exe" }
Write-Host ("[2/2] ГОТОВО: {0} ({1:N0} байт)" -f $exe, (Get-Item $exe).Length)
