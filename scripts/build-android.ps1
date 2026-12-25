#Requires -Version 5.1
<#
.SYNOPSIS
    Builds CableBridge-android.apk without Gradle: aapt2 -> javac -> d8 -> PackApk -> zipalign -> apksigner.

.DESCRIPTION
    Native libraries must already be built into android\libs-native (see build-native.ps1).
    The APK is signed with the keystore given by -Keystore; if the file does not exist yet, a new
    self-signed keystore is generated (handy for local development, never commit it).
    In CI, pass the release keystore and its passwords via parameters.

.PARAMETER SdkRoot
    Android SDK root. Defaults to ANDROID_HOME / ANDROID_SDK_ROOT / C:\Android\Sdk / %LOCALAPPDATA%\Android\Sdk.

.PARAMETER JdkHome
    JDK 17 home. Defaults to JAVA_HOME / C:\Android\jdk17 / %LOCALAPPDATA%\Android\jdk17.

.PARAMETER WorkDir
    ASCII-only build directory. Default: build\android (ASCII repo path) or C:\tlt\android-build.

.PARAMETER OutDir
    Where CableBridge-android.apk is written. Default: <repo>\dist.

.PARAMETER Keystore
    Signing keystore path. Default: android\cablebridge.jks (git-ignored).

.PARAMETER VersionName
    versionName written into the APK manifest.

.PARAMETER VersionCode
    versionCode written into the APK manifest.
#>
param(
    [string]$SdkRoot = '',
    [string]$JdkHome = '',
    [string]$WorkDir = '',
    [string]$OutDir = '',
    [string]$VersionName = '1.0.0',
    [int]$VersionCode = 1,
    [string]$Keystore = '',
    [string]$KeyAlias = 'cablebridge',
    [string]$StorePass = 'cablebridge',
    [string]$KeyPass = 'cablebridge',
    [string]$BuildToolsVersion = '34.0.0',
    [string]$Platform = 'android-34',
    [int]$MinSdk = 24,
    [int]$TargetSdk = 34
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root = Split-Path -Parent $PSScriptRoot
$abis = @('arm64-v8a', 'armeabi-v7a', 'x86_64')

# ---- Android SDK ------------------------------------------------------------
$sdkCandidates = @()
if ($SdkRoot) { $sdkCandidates += $SdkRoot }
if ($env:ANDROID_HOME) { $sdkCandidates += $env:ANDROID_HOME }
if ($env:ANDROID_SDK_ROOT) { $sdkCandidates += $env:ANDROID_SDK_ROOT }
$sdkCandidates += 'C:\Android\Sdk'
if ($env:LOCALAPPDATA) { $sdkCandidates += (Join-Path $env:LOCALAPPDATA 'Android\Sdk') }

$sdk = $null
foreach ($c in $sdkCandidates) {
    if ($c -and (Test-Path (Join-Path $c "platforms\$Platform\android.jar"))) { $sdk = (Resolve-Path $c).Path; break }
}
if (-not $sdk) {
    throw "Android SDK с платформой $Platform не найден. Укажите -SdkRoot или ANDROID_HOME (sdkmanager `"platforms;$Platform`")."
}
$bt = Join-Path $sdk "build-tools\$BuildToolsVersion"
$androidJar = Join-Path $sdk "platforms\$Platform\android.jar"
if (-not (Test-Path $bt)) {
    throw "Build-tools $BuildToolsVersion не найдены: $bt (sdkmanager `"build-tools;$BuildToolsVersion`")"
}

# ---- JDK --------------------------------------------------------------------
$jdkCandidates = @()
if ($JdkHome) { $jdkCandidates += $JdkHome }
if ($env:JAVA_HOME) { $jdkCandidates += $env:JAVA_HOME }
$jdkCandidates += 'C:\Android\jdk17'
if ($env:LOCALAPPDATA) { $jdkCandidates += (Join-Path $env:LOCALAPPDATA 'Android\jdk17') }

$jdk = $null
foreach ($c in $jdkCandidates) {
    if ($c -and (Test-Path (Join-Path $c 'bin\javac.exe'))) { $jdk = (Resolve-Path $c).Path; break }
}
if (-not $jdk) {
    throw 'JDK 17 не найден. Укажите -JdkHome или задайте JAVA_HOME (нужен JDK 17).'
}
$env:JAVA_HOME = $jdk
$env:ANDROID_HOME = $sdk

# ---- paths ------------------------------------------------------------------
if (-not $WorkDir) {
    $WorkDir = if ($root -match '[^\x20-\x7E]') { 'C:\tlt\android-build' } else { Join-Path $root 'build\android' }
}
if ($WorkDir -match '[^\x20-\x7E]') {
    throw "WorkDir должен содержать только ASCII-символы: $WorkDir"
}
if (-not $OutDir) { $OutDir = Join-Path $root 'dist' }
if (-not $Keystore) { $Keystore = Join-Path $root 'android\cablebridge.jks' }

$appSrc = Join-Path $root 'android\app'
$libsSrc = Join-Path $root 'android\libs-native'
$outApk = Join-Path $OutDir 'CableBridge-android.apk'

foreach ($abi in $abis) {
    if (-not (Test-Path (Join-Path $libsSrc "$abi\libhev-socks5-tunnel.so"))) {
        throw "Нет нативных библиотек в $libsSrc - сначала запустите scripts\build-native.ps1"
    }
}

if (Test-Path $WorkDir) { Remove-Item -Recurse -Force $WorkDir }
New-Item -ItemType Directory -Force -Path $WorkDir, $OutDir | Out-Null
Copy-Item -Recurse $appSrc (Join-Path $WorkDir 'app')
Copy-Item -Recurse $libsSrc (Join-Path $WorkDir 'libs-native')

# ---- signing key (generated once for local development) ---------------------
if (-not (Test-Path $Keystore)) {
    $ksDir = Split-Path -Parent $Keystore
    if ($ksDir -and -not (Test-Path $ksDir)) { New-Item -ItemType Directory -Force -Path $ksDir | Out-Null }
    Write-Host "[0/7] Создаю ключ подписи $Keystore ..."
    # cmd /c keeps PowerShell 5.1 from turning keytool's stderr progress output into terminating errors.
    cmd /c "`"$jdk\bin\keytool.exe`" -genkeypair -keystore `"$Keystore`" -storepass $StorePass -keypass $KeyPass -alias $KeyAlias -keyalg RSA -keysize 2048 -validity 10000 -dname `"CN=CableBridge, OU=CableBridge, O=CableBridge, C=RU`" >nul 2>nul"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $Keystore)) { throw "keytool failed: $Keystore" }
}

# ---- 1. resources -----------------------------------------------------------
Write-Host "[1/7] aapt2 compile/link (version $VersionName / $VersionCode) ..."
$resZip = Join-Path $WorkDir 'res.zip'
$gen = Join-Path $WorkDir 'gen'
$baseApk = Join-Path $WorkDir 'base.apk'
& "$bt\aapt2.exe" compile --dir "$WorkDir\app\res" -o $resZip
if ($LASTEXITCODE -ne 0) { throw 'aapt2 compile failed' }
& "$bt\aapt2.exe" link -o $baseApk -I $androidJar --manifest "$WorkDir\app\AndroidManifest.xml" --java $gen `
    --min-sdk-version $MinSdk --target-sdk-version $TargetSdk --version-code $VersionCode --version-name $VersionName --auto-add-overlay $resZip
if ($LASTEXITCODE -ne 0) { throw 'aapt2 link failed' }

# ---- 2. javac ---------------------------------------------------------------
Write-Host '[2/7] javac ...'
$classes = Join-Path $WorkDir 'classes'
New-Item -ItemType Directory -Force -Path $classes | Out-Null
$srcFiles = @()
$srcFiles += Get-ChildItem "$WorkDir\app\src" -Recurse -Filter *.java | ForEach-Object { $_.FullName }
$srcFiles += Get-ChildItem $gen -Recurse -Filter *.java | ForEach-Object { $_.FullName }
& "$jdk\bin\javac.exe" -encoding UTF-8 -source 8 -target 8 -Xlint:-options -nowarn `
    -bootclasspath $androidJar -classpath $androidJar -d $classes @srcFiles
if ($LASTEXITCODE -ne 0) { throw 'javac failed' }

# ---- 3. d8 ------------------------------------------------------------------
Write-Host '[3/7] d8 ...'
$dexDir = Join-Path $WorkDir 'dex'
New-Item -ItemType Directory -Force -Path $dexDir | Out-Null
$classFiles = @(Get-ChildItem $classes -Recurse -Filter *.class | ForEach-Object { $_.FullName })
if ($classFiles.Count -eq 0) { throw 'no .class files' }
& "$bt\d8.bat" --release --min-api $MinSdk --lib $androidJar --output $dexDir @classFiles
if ($LASTEXITCODE -ne 0) { throw 'd8 failed' }
if (-not (Test-Path "$dexDir\classes.dex")) { throw 'classes.dex not produced' }

# ---- 4. package (resources.arsc and .so must be STORED uncompressed for targetSdk >= 30) ----
# System.IO.Compression.ZipArchive always deflates entries, so a tiny Java packer is used.
Write-Host '[4/7] Упаковка APK ...'
$toolsSrc = Join-Path $root 'android\tools'
$toolsClasses = Join-Path $WorkDir 'tools-classes'
New-Item -ItemType Directory -Force -Path $toolsClasses | Out-Null
& "$jdk\bin\javac.exe" -encoding UTF-8 -d $toolsClasses (Join-Path $toolsSrc 'PackApk.java')
if ($LASTEXITCODE -ne 0) { throw 'javac PackApk failed' }

$unsigned = Join-Path $WorkDir 'unsigned.apk'
& "$jdk\bin\java.exe" -cp $toolsClasses PackApk $baseApk $unsigned (Join-Path $dexDir 'classes.dex') `
    (Join-Path $WorkDir 'libs-native') @abis
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $unsigned)) { throw 'PackApk failed' }

# ---- 5. zipalign ------------------------------------------------------------
Write-Host '[5/7] zipalign ...'
$aligned = Join-Path $WorkDir 'aligned.apk'
& "$bt\zipalign.exe" -p -f 4 $unsigned $aligned
if ($LASTEXITCODE -ne 0) { throw 'zipalign failed' }

# ---- 6. sign -----------------------------------------------------------------
Write-Host '[6/7] apksigner ...'
& "$bt\apksigner.bat" sign --ks $Keystore --ks-key-alias $KeyAlias `
    --ks-pass "pass:$StorePass" --key-pass "pass:$KeyPass" `
    --v1-signing-enabled true --v2-signing-enabled true --v3-signing-enabled true --v4-signing-enabled false `
    --out $outApk $aligned
if ($LASTEXITCODE -ne 0) { throw 'apksigner sign failed' }

# ---- 7. verify ----------------------------------------------------------------
Write-Host '[7/7] Проверка подписи и выравнивания ...'
$verifyOut = & "$bt\apksigner.bat" verify --print-certs $outApk
$verifyCode = $LASTEXITCODE
$verifyOut | Select-Object -First 4 | ForEach-Object { Write-Host "  $_" }
if ($verifyCode -ne 0) { throw 'apksigner verify failed' }
& "$bt\zipalign.exe" -c -p 4 $outApk | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'zipalign check failed' }

$size = (Get-Item $outApk).Length
Write-Host ("ГОТОВО: {0} ({1:N0} байт)" -f $outApk, $size)
