# Contributing to NexaLink

Thank you for helping improve NexaLink! Before submitting a pull request, please make sure your changes uphold every architectural invariant in [SECURITY.md](SECURITY.md).

## Development Requirements

- **Windows:** Windows 10/11 (x64), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Bluetooth LE adapter, Wi-Fi adapter.
- **Android:** Android Studio (or JDK 17–25 + Android SDK API 35), Android 10+ device with BLE & Personal Hotspot support.

## Building & Running Tests

```powershell
# Run automated .NET unit & security acceptance tests
dotnet test Tests\NexaLink.Tests.csproj --logger "console;verbosity=normal"

# Build Windows Host + ConnectivityPoC (Release)
.\BuildScripts\build-windows.ps1

# Build Android Client APK
.\BuildScripts\build-android.ps1
```

## Contribution Rules

- **No Internet Dependencies:** Never introduce external STUN/TURN servers, cloud relays, telemetry, analytics, or external API calls.
- **No Secret Leakage:** Never commit `.dpapi`, `.keystore`, `.jks`, `.pfx`, `local.properties`, or `logs/`.
- **Input Safety:** Any code path that stops, pauses, or fails a session must reliably invoke `ReleaseAllInputs()` so modifier keys or mouse buttons cannot remain stuck on Windows.
- **Standard Permissions Only:** Keep `WindowsHost/app.manifest` at `asInvoker`; do not add kernel drivers, hidden persistence, or lock-screen bypasses.
