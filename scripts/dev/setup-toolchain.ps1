#Requires -Version 5.1
# Downloads and unpacks the build toolchain for CableBridge (JDK 17, Android SDK/NDK, .NET SDK).
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root       = Split-Path -Parent $PSScriptRoot
$sdk        = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
$jdk        = Join-Path $env:LOCALAPPDATA 'Android\jdk17'
$dotnetDir  = Join-Path $env:LOCALAPPDATA 'dotnet-sdk'
$dl         = Join-Path $env:TEMP 'cablebridge-dl'
New-Item -ItemType Directory -Force -Path $dl, $sdk, $dotnetDir | Out-Null

function Log($m) { Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $m) }

# ---------- JDK 17 ----------
if (-not (Test-Path (Join-Path $jdk 'bin\javac.exe'))) {
    Log 'Downloading JDK 17 (Temurin)...'
    $zip = Join-Path $dl 'jdk17.zip'
    curl.exe -L -s -S -o $zip 'https://aka.ms/download-jdk/microsoft-jdk-17-windows-x64.zip'
    $zipSize = (Get-Item $zip).Length
    Log ("JDK zip: {0:N0} MB" -f ($zipSize / 1MB))
    if ($zipSize -lt 50MB) { throw "JDK download failed (size $zipSize)" }
    if (Test-Path $jdk) { Remove-Item -Recurse -Force $jdk }
    New-Item -ItemType Directory -Force -Path $jdk | Out-Null
    & tar.exe -xf $zip -C $jdk --strip-components=1
    if ($LASTEXITCODE -ne 0) { throw "JDK extraction failed" }
    Log 'JDK extracted.'
} else { Log 'JDK already present.' }
$env:JAVA_HOME = $jdk
$env:Path = (Join-Path $jdk 'bin') + ';' + $env:Path
$javaVer = & (Join-Path $jdk 'bin\java.exe') -version 2>&1 | Out-String
Log ("  " + ($javaVer -replace '\s+', ' '))

# ---------- Android SDK packages ----------
$sdkmanager = Join-Path $sdk 'cmdline-tools\latest\bin\sdkmanager.bat'
$env:ANDROID_HOME = $sdk
$env:ANDROID_SDK_ROOT = $sdk
Log 'Accepting Android SDK licenses...'
$yes = (1..30 | ForEach-Object { 'y' }) -join "`n"
$yes | & $sdkmanager --sdk_root=$sdk --licenses 2>&1 | Out-Null
$packages = @('platforms;android-34', 'build-tools;34.0.0', 'ndk;27.2.12479018')
foreach ($p in $packages) {
    Log "Installing $p ..."
    $out = & $sdkmanager --sdk_root=$sdk $p 2>&1 | Out-String
    Log ("  exit=" + $LASTEXITCODE + " " + (($out -split "`r?`n" | Where-Object { $_ -match 'Warning|Error|Failed|Installing|done|100%' } | Select-Object -Last 3) -join ' | '))
}
$ndkDir = Join-Path $sdk 'ndk\27.2.12479018'
if (-not (Test-Path (Join-Path $ndkDir 'ndk-build.cmd'))) {
    Log 'NDK 27.2.12479018 missing, listing available...'
    & $sdkmanager --sdk_root=$sdk --list 2>&1 | Select-String -Pattern '^\s*ndk;' | Select-Object -Last 6 | ForEach-Object { Log "  $_" }
}

# ---------- .NET 8 SDK ----------
if (-not (Test-Path (Join-Path $dotnetDir 'dotnet.exe'))) {
    Log 'Downloading .NET 8 SDK...'
    $script = Join-Path $dl 'dotnet-install.ps1'
    curl.exe -L -s -S -o $script 'https://dot.net/v1/dotnet-install.ps1'
    & $script -Channel 8.0 -InstallDir $dotnetDir -NoPath
    Log '.NET SDK installed.'
} else { Log '.NET SDK already present.' }
& (Join-Path $dotnetDir 'dotnet.exe') --list-sdks | ForEach-Object { Log "  $_" }

Log 'TOOLCHAIN SETUP DONE'
Log '--- versions ---'
Log ('javac: ' + (& (Join-Path $jdk 'bin\javac.exe') -version 2>&1))
$ndk = Get-ChildItem (Join-Path $sdk 'ndk') -Directory -ErrorAction SilentlyContinue | Select-Object -First 1
if ($ndk) { Log ('ndk: ' + $ndk.FullName) }
Get-ChildItem (Join-Path $sdk 'build-tools') -Directory -ErrorAction SilentlyContinue | ForEach-Object { Log ('build-tools: ' + $_.FullName) }
Get-ChildItem (Join-Path $sdk 'platforms') -Directory -ErrorAction SilentlyContinue | ForEach-Object { Log ('platform: ' + $_.FullName) }
