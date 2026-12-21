param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$sdk = $env:ANDROID_HOME
if (!$sdk) { $sdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$javaHome = $env:JAVA_HOME
if (!$javaHome) { $javaHome = Split-Path (Split-Path (Get-Command javac.exe).Source) }
$env:JAVA_HOME = $javaHome
$tools = Join-Path $sdk 'build-tools/35.0.0'
$androidJar = Join-Path $sdk 'platforms/android-35/android.jar'
$build = Join-Path $PSScriptRoot 'build'
$classes = Join-Path $build 'classes'
$dex = Join-Path $build 'dex'
$generated = Join-Path $build 'generated'
$dist = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path (Split-Path $PSScriptRoot) 'dist' }
New-Item -ItemType Directory -Force $classes,$dex,$generated,$dist | Out-Null
$resources = Join-Path $build 'resources.zip'
$unsigned = Join-Path $build 'unsigned.apk'
$aligned = Join-Path $build 'aligned.apk'
$key = Join-Path $PSScriptRoot 'nexs-debug.keystore'
$apk = Join-Path $dist 'NexS-Android.apk'
# WireGuard engine (../wg). GOOS=android, not linux: Android forbids the netlink socket linux builds open.
if (Get-Command go -ErrorAction SilentlyContinue) {
    $env:CGO_ENABLED = '0'; $env:GOOS = 'android'; $env:GOARCH = 'arm64'
    try {
        go build -C (Join-Path (Split-Path $PSScriptRoot) 'tun') -trimpath -ldflags '-s -w' -o (Join-Path $PSScriptRoot 'lib/arm64-v8a/libnexsair.so') ./cmd/air
        go build -C (Join-Path (Split-Path $PSScriptRoot) 'wg') -trimpath -ldflags '-s -w' -o (Join-Path $PSScriptRoot 'lib/arm64-v8a/libnexswg.so') . }
    finally { Remove-Item Env:CGO_ENABLED, Env:GOOS, Env:GOARCH }
}
& "$tools/aapt2.exe" compile --dir "$PSScriptRoot/res" -o $resources
& "$tools/aapt2.exe" link -I $androidJar -A "$PSScriptRoot/assets" --manifest "$PSScriptRoot/AndroidManifest.xml" --java $generated -o $unsigned $resources
# Kotlin 1.9 (the compiler Gradle already cached on this PC; no extra download). The app's own code
# is all Kotlin; R.java is the only Java left.
$gradle = Join-Path $env:USERPROFILE '.gradle/caches/modules-2/files-2.1'
function Find-Jar($group, $name, $version) {
    $jar = Get-ChildItem (Join-Path $gradle "$group/$name/$version") -Recurse -Filter "$name-$version.jar" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$jar) { throw "Falta $name $version en la caché de Gradle." }
    $jar.FullName
}
$stdlib = Find-Jar 'org.jetbrains.kotlin' 'kotlin-stdlib' '1.9.0'
$kotlinJars = @((Find-Jar 'org.jetbrains.kotlin' 'kotlin-compiler-embeddable' '1.9.0'), $stdlib,
    (Find-Jar 'org.jetbrains.kotlin' 'kotlin-stdlib-common' '1.9.0'),
    (Find-Jar 'org.jetbrains.kotlin' 'kotlin-script-runtime' '1.9.0'), (Find-Jar 'org.jetbrains.kotlin' 'kotlin-reflect' '1.9.20'),
    (Find-Jar 'org.jetbrains.kotlin' 'kotlin-daemon-embeddable' '1.9.0'), (Find-Jar 'org.jetbrains.intellij.deps' 'trove4j' '1.0.20200330'),
    (Find-Jar 'org.jetbrains' 'annotations' '13.0'))
$classpath = "$androidJar;$PSScriptRoot/libs/zxing-core-3.5.3.jar"
Remove-Item -Recurse -Force $classes -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $classes | Out-Null
$generatedR = Join-Path $generated 'com/nexs/link/R.java'
& "$javaHome/bin/javac.exe" --release 8 -Xlint:-options -classpath $classpath -d $classes $generatedR
$kotlinFiles = @(Get-ChildItem $PSScriptRoot -Filter '*.kt' | ForEach-Object FullName)
& "$javaHome/bin/java.exe" -Xss8m -cp ($kotlinJars -join ';') org.jetbrains.kotlin.cli.jvm.K2JVMCompiler `
    -no-stdlib -no-reflect -jvm-target 1.8 -nowarn -Xno-param-assertions -Xno-call-assertions -Xno-receiver-assertions `
    -classpath "$classpath;$classes;$stdlib" -d $classes @kotlinFiles
$compiled = Join-Path $build 'classes.jar'
& "$javaHome/bin/jar.exe" cf $compiled -C $classes .
# ZXing core (Apache 2.0): QR codes to share the Wi-Fi. Kotlin's standard library goes in with the app.
& "$tools/d8.bat" --release --min-api 26 --lib $androidJar --output $dex $compiled "$PSScriptRoot/libs/zxing-core-3.5.3.jar" $stdlib
Push-Location $dex
try {
    & "$javaHome/bin/jar.exe" uf $unsigned classes.dex
    & "$javaHome/bin/jar.exe" uf $unsigned -C $PSScriptRoot lib/arm64-v8a/libnexswg.so -C $PSScriptRoot lib/arm64-v8a/libnexsair.so
} finally {
    Pop-Location
}
& "$tools/zipalign.exe" -f 4 $unsigned $aligned
if (!(Test-Path $key)) {
    & "$javaHome/bin/keytool.exe" -genkeypair -keystore $key -storepass android -keypass android -alias nexs-debug -dname 'CN=NexS Debug' -keyalg RSA -keysize 2048 -validity 3650
}
& "$tools/apksigner.bat" sign --v4-signing-enabled false --ks $key --ks-pass pass:android --out $apk $aligned
& "$tools/apksigner.bat" verify --verbose $apk
# Version next to the APK: NexS on the PC installs it over the cable when the phone has an older one.
if ((Get-Content "$PSScriptRoot/AndroidManifest.xml" -Raw) -match 'versionCode="(\d+)"') { Set-Content (Join-Path $dist 'NexS-Android.version') $Matches[1] }
