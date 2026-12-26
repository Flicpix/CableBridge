#Requires -Version 5.1
<#
.SYNOPSIS
    Assembles the portable Windows release archive:
    CableBridge.exe + platform-tools (adb) + CableBridge-android.apk + README_RU.txt.

.DESCRIPTION
    Inputs are expected in -Dist (default <repo>\dist): CableBridge.exe and CableBridge-android.apk.
    adb.exe / AdbWinApi.dll / AdbWinUsbApi.dll are taken from -PlatformToolsDir, or from
    <Dist>\platform-tools, or downloaded from Google (platform-tools-latest-windows.zip).
    The result is <Dist>\release\CableBridge-<Version>-win64.zip.

.PARAMETER Version
    Version string used in the archive name.

.PARAMETER Dist
    Directory with the built CableBridge.exe and CableBridge-android.apk. Default: <repo>\dist.

.PARAMETER OutDir
    Output directory for the archive. Default: <Dist>\release.

.PARAMETER PlatformToolsDir
    Directory containing adb.exe, AdbWinApi.dll and AdbWinUsbApi.dll.

.PARAMETER ReadmePath
    README_RU.txt to put next to the binaries. Default: <repo>\docs\README_RU.txt.
#>
param(
    [string]$Version = '1.1.0',
    [string]$Dist = '',
    [string]$OutDir = '',
    [string]$PlatformToolsDir = '',
    [string]$ReadmePath = ''
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path -Parent $PSScriptRoot
if (-not $Dist) { $Dist = Join-Path $root 'dist' }
if (-not $OutDir) { $OutDir = Join-Path $Dist 'release' }
if (-not $ReadmePath) { $ReadmePath = Join-Path $root 'docs\README_RU.txt' }

$exe = Join-Path $Dist 'CableBridge.exe'
$apk = Join-Path $Dist 'CableBridge-android.apk'
foreach ($f in @($exe, $apk, $ReadmePath)) {
    if (-not (Test-Path $f)) { throw "Не найден файл для релиза: $f" }
}

# ---- adb (platform-tools) ---------------------------------------------------
$adbFiles = @('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll')
function Find-Adb([string]$dir) {
    if (-not $dir) { return $false }
    foreach ($f in $adbFiles) { if (-not (Test-Path (Join-Path $dir $f))) { return $false } }
    return $true
}

$adbSrc = ''
if (Find-Adb $PlatformToolsDir) { $adbSrc = $PlatformToolsDir }
elseif (Find-Adb (Join-Path $Dist 'platform-tools')) { $adbSrc = Join-Path $Dist 'platform-tools' }
else {
    Write-Host '[1/3] Скачиваю Android SDK Platform-Tools ...'
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('cablebridge-pt-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    $zip = Join-Path $tmp 'platform-tools.zip'
    & curl.exe -sSL -m 300 -o $zip 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $zip)) { throw 'Не удалось скачать platform-tools' }
    Expand-Archive -Path $zip -DestinationPath $tmp -Force
    $candidate = Join-Path $tmp 'platform-tools'
    if (-not (Find-Adb $candidate)) { throw 'В архиве platform-tools нет adb.exe' }
    $adbSrc = $candidate
}

# ---- staging ----------------------------------------------------------------
Write-Host '[2/3] Собираю каталог релиза ...'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stageName = "CableBridge-$Version"
$stage = Join-Path $OutDir $stageName
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'platform-tools') | Out-Null

Copy-Item $exe (Join-Path $stage 'CableBridge.exe') -Force
Copy-Item $apk (Join-Path $stage 'CableBridge-android.apk') -Force
Copy-Item $ReadmePath (Join-Path $stage 'README_RU.txt') -Force
foreach ($f in $adbFiles) { Copy-Item (Join-Path $adbSrc $f) (Join-Path $stage "platform-tools\$f") -Force }

# ---- archive ------------------------------------------------------------------
Write-Host '[3/3] Упаковываю zip ...'
$zipPath = Join-Path $OutDir "$stageName-win64.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
if (Test-Path $tar) {
    # bsdtar (in-box since Windows 10 1803) writes '/' as separator; Compress-Archive and
    # ZipFile.CreateFromDirectory on .NET Framework write '\', which breaks unpacking on Linux.
    Push-Location $stage
    try {
        & $tar -a -cf $zipPath -- *
        if ($LASTEXITCODE -ne 0) { throw 'tar.exe failed to create the release archive' }
    } finally {
        Pop-Location
    }
} else {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal, $false)
}
Remove-Item -Recurse -Force $stage

$size = (Get-Item $zipPath).Length
Write-Host ("ГОТОВО: {0} ({1:N0} байт)" -f $zipPath, $size)
