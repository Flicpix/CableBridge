#Requires -Version 5.1
<#
.SYNOPSIS
    Builds libhev-socks5-tunnel.so (arm64-v8a, armeabi-v7a, x86_64) and copies it to android\libs-native.

.DESCRIPTION
    ndk-build does not cope with non-ASCII project paths, so the vendored sources are mirrored
    into an ASCII-only work directory before building (C:\tlt\native by default, or build\native
    when the repository path is already ASCII).

.PARAMETER SdkRoot
    Android SDK root. Defaults to ANDROID_HOME / ANDROID_SDK_ROOT / C:\Android\Sdk / %LOCALAPPDATA%\Android\Sdk.

.PARAMETER NdkVersion
    NDK version directory under <SdkRoot>\ndk. Default: 27.2.12479018.

.PARAMETER WorkDir
    ASCII-only directory for the source mirror and object files.

.PARAMETER OutDir
    Output directory for the stripped libraries. Default: android\libs-native.

.PARAMETER Jobs
    Parallel build jobs passed to ndk-build.
#>
param(
    [string]$SdkRoot = '',
    [string]$NdkVersion = '27.2.12479018',
    [string]$WorkDir = '',
    [string]$OutDir = '',
    [int]$Jobs = 4
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'android\native\hev-socks5-tunnel'
$abis = @('arm64-v8a', 'armeabi-v7a', 'x86_64')

# ---- Android SDK / NDK ------------------------------------------------------
$sdkCandidates = @()
if ($SdkRoot) { $sdkCandidates += $SdkRoot }
if ($env:ANDROID_HOME) { $sdkCandidates += $env:ANDROID_HOME }
if ($env:ANDROID_SDK_ROOT) { $sdkCandidates += $env:ANDROID_SDK_ROOT }
$sdkCandidates += 'C:\Android\Sdk'
if ($env:LOCALAPPDATA) { $sdkCandidates += (Join-Path $env:LOCALAPPDATA 'Android\Sdk') }

$sdk = $null
foreach ($c in $sdkCandidates) {
    if ($c -and (Test-Path (Join-Path $c 'ndk'))) { $sdk = (Resolve-Path $c).Path; break }
}
if (-not $sdk) {
    throw 'Android SDK не найден. Укажите -SdkRoot или переменную окружения ANDROID_HOME.'
}
$ndk = Join-Path $sdk "ndk\$NdkVersion"
if (-not (Test-Path (Join-Path $ndk 'ndk-build.cmd'))) {
    throw "NDK $NdkVersion не найден: $ndk (установите: sdkmanager `"ndk;$NdkVersion`")"
}

# ---- work directory (must be ASCII for ndk-build) ---------------------------
if (-not $WorkDir) {
    $WorkDir = if ($root -match '[^\x20-\x7E]') { 'C:\tlt\native' } else { Join-Path $root 'build\native' }
}
if ($WorkDir -match '[^\x20-\x7E]') {
    throw "WorkDir должен содержать только ASCII-символы: $WorkDir"
}
$dst = Join-Path $WorkDir 'hev-socks5-tunnel'
if (-not $OutDir) { $OutDir = Join-Path $root 'android\libs-native' }

Write-Host "[1/3] Копирую исходники в $dst ..."
if (Test-Path $dst) { Remove-Item -Recurse -Force $dst }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
Copy-Item -Recurse $src $dst
Remove-Item -Recurse -Force (Join-Path $dst 'obj'), (Join-Path $dst 'libs') -ErrorAction SilentlyContinue

Write-Host "[2/3] ndk-build ($($abis -join ', ')) ..."
Push-Location $dst
try {
    & "$ndk\ndk-build.cmd" "-j$Jobs" "NDK_PROJECT_PATH=$dst" "APP_BUILD_SCRIPT=$dst\Android.mk" `
        "NDK_APPLICATION_MK=$dst\Application.mk" "NDK_OUT=$dst\obj" "NDK_LIBS_OUT=$dst\libs" "REV_ID=1.0.0"
    if ($LASTEXITCODE -ne 0) { throw 'ndk-build failed' }
} finally {
    Pop-Location
}

Write-Host "[3/3] Копирую библиотеки в $OutDir ..."
foreach ($abi in $abis) {
    $so = Join-Path $dst "libs\$abi\libhev-socks5-tunnel.so"
    if (-not (Test-Path $so)) { throw "Не собрано: $so" }
    New-Item -ItemType Directory -Force -Path (Join-Path $OutDir $abi) | Out-Null
    Copy-Item $so (Join-Path $OutDir $abi) -Force
    Write-Host ("  {0}: {1:N0} байт" -f $abi, (Get-Item $so).Length)
}
Write-Host "ГОТОВО: нативные библиотеки в $OutDir"
