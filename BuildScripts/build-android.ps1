param(
    [switch]$Install,
    [switch]$Release
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
Push-Location (Join-Path $Root "AndroidClient")
try {
    # Fix common Windows JAVA_HOME typo pointing at \bin instead of JDK root
    if ($env:JAVA_HOME -and $env:JAVA_HOME.TrimEnd('\').EndsWith('\bin', [StringComparison]::OrdinalIgnoreCase)) {
        $env:JAVA_HOME = Split-Path -Parent $env:JAVA_HOME.TrimEnd('\')
    }

    $task = if ($Release) { "assembleRelease" } else { "assembleDebug" }
    if (Test-Path ".\gradlew.bat") {
        & .\gradlew.bat $task --no-daemon
    } elseif (Get-Command gradle -ErrorAction SilentlyContinue) {
        & gradle $task --no-daemon
    } else {
        throw "Neither gradlew.bat nor global gradle found on PATH. Open AndroidClient/ in Android Studio to build the APK."
    }

    $variantDir = if ($Release) { "release" } else { "debug" }
    $apkName = if ($Release) { "app-release-unsigned.apk" } else { "app-debug.apk" }
    $oneDriveBuild = Join-Path $env:TEMP "NexaLinkAndroidBuild\app\outputs\apk\$variantDir\$apkName"
    $localBuild = Join-Path $PWD "app\build\outputs\apk\$variantDir\$apkName"
    $apkPath = if ((Get-Item .).FullName -match "OneDrive" -and (Test-Path $oneDriveBuild)) { $oneDriveBuild } else { $localBuild }
    Write-Host "Built APK: $apkPath"

    if ($Install -and -not $Release) {
        $adb = Get-Command adb -ErrorAction SilentlyContinue
        $adbExe = if ($adb) { $adb.Source } else { Join-Path $env:LOCALAPPDATA "Android\Sdk\platform-tools\adb.exe" }
        if (Test-Path $adbExe) {
            Write-Host "Installing APK onto connected Android device..."
            & $adbExe install -r $apkPath
        } else {
            Write-Warning "adb not found. Install $apkPath manually on your phone."
        }
    }
} finally {
    Pop-Location
}
