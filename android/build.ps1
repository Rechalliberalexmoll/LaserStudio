# LaserStudio (Android) build script
# No Gradle: aapt2 + javac + d8 + zipalign + apksigner (same toolchain style as NovaCtl)
# Toolchain default: D:\AndroidDev (override with env ANDROID_TOOLCHAIN)
#   components: jdk-17.0.21.1+2, android-14 (build-tools), android-34-ext12 (platform android.jar)

$ErrorActionPreference = 'Stop'

$PROJ  = $PSScriptRoot
$REPO  = Split-Path $PROJ -Parent
$TOOLS = if ($env:ANDROID_TOOLCHAIN) { $env:ANDROID_TOOLCHAIN } else { "D:\AndroidDev" }

$JDK         = Join-Path $TOOLS "jdk-17.0.21.1+2"
$BT          = Join-Path $TOOLS "android-14"
$ANDROID_JAR = Join-Path $TOOLS "android-34-ext12\android.jar"
$OUT         = Join-Path $PROJ "build"
$KS          = Join-Path $PROJ "laserstudio.keystore"
$APK_NAME    = "LaserStudio.apk"

# Signing credentials are deliberately NOT stored in this script.
# Provide them either via environment variables (LASERSTUDIO_STOREPASS / LASERSTUDIO_KEYPASS)
# or via an untracked signing.local.ps1 copied from signing.local.ps1.example.
$STOREPASS = $env:LASERSTUDIO_STOREPASS
$KEYPASS   = $env:LASERSTUDIO_KEYPASS
if (-not $STOREPASS -or -not $KEYPASS) {
    $localCfg = Join-Path $PROJ "signing.local.ps1"
    if (Test-Path $localCfg) {
        . $localCfg
        if (-not $STOREPASS) { $STOREPASS = $LOCAL_STOREPASS }
        if (-not $KEYPASS)   { $KEYPASS   = $LOCAL_KEYPASS }
    }
}
if (-not $STOREPASS -or -not $KEYPASS) {
    throw "Signing password missing. Set LASERSTUDIO_STOREPASS / LASERSTUDIO_KEYPASS, or create android/signing.local.ps1 from the .example file (never commit it)."
}

foreach ($p in @($JDK, $BT, $ANDROID_JAR)) {
    if (-not (Test-Path $p)) { throw "Missing toolchain component: $p (set ANDROID_TOOLCHAIN)" }
}

$env:JAVA_HOME = $JDK
$env:PATH = "$JDK\bin;$BT;$env:PATH"

function Step($msg) { Write-Host "`n>>> $msg" -ForegroundColor Cyan }

function RunNative($exe, $arguments, $label) {
    $log = Join-Path $OUT "native.log"
    $ErrorActionPreference = 'Continue'
    & $exe @arguments *> $log
    $code = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($code -ne 0) {
        Write-Host "---- $label output ----" -ForegroundColor Yellow
        if (Test-Path $log) { Get-Content $log -Encoding Default | ForEach-Object { Write-Host "  $_" } }
        throw "$label failed (exit $code)"
    }
}

Step "0/8 Prepare assets (copy web UI)"
New-Item -ItemType Directory -Force -Path "$PROJ\assets\ui" | Out-Null
Copy-Item "$REPO\ui\index.html" "$PROJ\assets\ui\index.html" -Force
if (Test-Path "$REPO\ui\ttf.js") { Copy-Item "$REPO\ui\ttf.js" "$PROJ\assets\ui\ttf.js" -Force }
# 字体体积大，不打进 APK；文本功能在无 fonts/ 时用系统字体描摹兜底。

Step "1/8 Clean output"
Remove-Item $OUT -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path "$OUT\gen", "$OUT\classes", "$OUT\dex" | Out-Null

Step "2/8 aapt2 compile"
RunNative "$BT\aapt2.exe" @("compile", "--dir", "$PROJ\res", "-o", "$OUT\res.zip") "aapt2 compile"

Step "3/8 aapt2 link"
RunNative "$BT\aapt2.exe" @("link", "-o", "$OUT\base.apk", "-I", $ANDROID_JAR,
    "--manifest", "$PROJ\AndroidManifest.xml", "-R", "$OUT\res.zip", "-A", "$PROJ\assets",
    "--java", "$OUT\gen", "--auto-add-overlay") "aapt2 link"

Step "4/8 javac"
$srcs = @(Get-ChildItem "$PROJ\src" -Recurse -Filter *.java | ForEach-Object { $_.FullName })
$srcs += @(Get-ChildItem "$OUT\gen" -Recurse -Filter *.java | ForEach-Object { $_.FullName })
RunNative "$JDK\bin\javac.exe" (@("-nowarn", "-source", "8", "-target", "8",
    "-bootclasspath", $ANDROID_JAR, "-classpath", $ANDROID_JAR,
    "-encoding", "UTF-8", "-d", "$OUT\classes") + $srcs) "javac"

Step "5/8 jar + d8"
RunNative "$JDK\bin\jar.exe" @("cf", "$OUT\classes.jar", "-C", "$OUT\classes", ".") "jar"
RunNative "$BT\d8.bat" @("--lib", $ANDROID_JAR, "--min-api", "21",
    "--output", "$OUT\dex", "$OUT\classes.jar") "d8"

Step "6/8 Merge classes.dex into APK"
$merge = @"
import shutil, zipfile, sys
src, dex, dst = sys.argv[1], sys.argv[2], sys.argv[3]
shutil.copyfile(src, dst)
with zipfile.ZipFile(dst, 'a', zipfile.ZIP_DEFLATED) as z:
    z.write(dex, 'classes.dex')
print('dex merged')
"@
$merge | Out-File -FilePath "$OUT\merge.py" -Encoding UTF8
python "$OUT\merge.py" "$OUT\base.apk" "$OUT\dex\classes.dex" "$OUT\unsigned.apk"
if ($LASTEXITCODE -ne 0) { throw "merge dex failed" }

Step "7/8 zipalign"
RunNative "$BT\zipalign.exe" @("-f", "-p", "4", "$OUT\unsigned.apk", "$OUT\aligned.apk") "zipalign"

Step "8/8 apksigner"
if (-not (Test-Path $KS)) {
    RunNative "$JDK\bin\keytool.exe" @("-genkeypair", "-keystore", $KS,
        "-storepass", $STOREPASS, "-alias", "laserstudio", "-keypass", $KEYPASS,
        "-keyalg", "RSA", "-keysize", "2048", "-validity", "10000",
        "-dname", "CN=LaserStudio, OU=Personal, O=Local, L=Local, ST=Local, C=CN") "keytool"
    Write-Host "    created keystore $KS"
}
RunNative "$BT\apksigner.bat" @("sign", "--ks", $KS, "--ks-pass", "pass:$STOREPASS",
    "--key-pass", "pass:$KEYPASS", "--out", "$PROJ\$APK_NAME", "$OUT\aligned.apk") "apksigner sign"

$ErrorActionPreference = 'Continue'
& "$BT\apksigner.bat" verify --print-certs "$PROJ\$APK_NAME" *> "$OUT\verify.log"
$ErrorActionPreference = 'Stop'
Get-Content "$OUT\verify.log" -Encoding Default | Select-Object -First 3 | ForEach-Object { Write-Host "  $_" }

$apk = Get-Item "$PROJ\$APK_NAME"
Write-Host "`nBuild OK: $($apk.FullName)" -ForegroundColor Green
Write-Host ("Size: {0:N0} KB" -f ($apk.Length / 1KB)) -ForegroundColor Green
