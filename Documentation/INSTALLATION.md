# NexaLink Installation & Build Guide

## Prerequisites

- **Windows Host:** Windows 10/11 (x64), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Bluetooth LE adapter, Wi-Fi adapter.
- **Android Client:** Android 10+ (API 29+), Android SDK 35, JDK 17–25, Camera (only for QR pairing), Bluetooth LE, Personal Hotspot.

## Building Windows Host

```powershell
.\BuildScripts\build-windows.ps1
```

Outputs:
- `publish\WindowsHost\NexaLink.WindowsHost.exe`
- `publish\ConnectivityPoc\NexaLink.ConnectivityPoc.exe`

Or build manually via CLI:
```powershell
dotnet build NexaLink.slnx -c Release
```

## Windows Code-Signing (Optional for Distribution)

```powershell
signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 .\publish\WindowsHost\NexaLink.WindowsHost.exe
```

## Windows Firewall Note

NexaLink binds mTLS 1.3 (`TCP 47890`) and WebRTC media strictly to the verified hotspot interface. If Windows Defender Firewall prompts on first run, allow **Private networks** for `NexaLink.WindowsHost.exe` only. Do **not** disable Windows Defender Firewall or allow unrestricted Public network access.

## Building & Installing Android Client

1. Open `AndroidClient/` in Android Studio and press **Run**, **or** use the build script:
   ```powershell
   # Build Debug APK
   .\BuildScripts\build-android.ps1

   # Build and install directly onto USB-connected phone via adb
   .\BuildScripts\build-android.ps1 -Install
   ```
   *(If cloned inside a synced OneDrive folder, `AndroidClient/build.gradle.kts` automatically places Gradle build intermediates in your OS temp directory to avoid OneDrive file locking on `zip-cache`.)*
2. For release APK signing, configure your own local `keystore.jks` (ignored by Git) and `signingConfigs` in `AndroidClient/app/build.gradle.kts`, then run `.\BuildScripts\build-android.ps1 -Release`.
