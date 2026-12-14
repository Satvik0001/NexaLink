# NexaLink — Zero-Trust Local Personal Remote Desktop

**NexaLink** lets you view and control your **Windows 10/11** laptop directly from your **Android smartphone** at up to **60 FPS** with audio, laptop-style trackpad control, IME keyboard, media controls, and a dedicated **Unity Editor** mode — with **zero cloud servers, zero internet connectivity, zero accounts, and zero third-party relays**.

---

## Key Features

- **100% Local Peer-to-Peer:** Runs strictly over your Android **Personal Wi-Fi Hotspot** (no mobile data or internet connection required, no STUN/TURN/relays).
- **Zero-Trust Dual-Channel Security:**
  - **Hotspot Wi-Fi Channel:** Mutually authenticated **TLS 1.3** (`mTLS 1.3`) local signaling pinned to ECDSA P-256 device keys + host-only **WebRTC DTLS-SRTP** media & encrypted DataChannels.
  - **Mandatory Bluetooth LE Presence:** Rotating 32-byte ECDSA P-256 challenge-responses over **BLE GATT** every 3 seconds bound to the exact active Wi-Fi session ID and DTLS fingerprints. If Bluetooth drops or Windows locks (`Win + L`), remote input stops immediately and all pressed keys/mouse buttons are released.
  - **Hardware-Backed Device Identity:** Windows CNG (TPM-backed when available) + DPAPI on PC; `AndroidKeyStore` + `BiometricPrompt` on Android.
- **Smooth 60 FPS Streaming & Audio:**
  - GPU-assisted capture via **DXGI Desktop Duplication** (`IDXGIOutputDuplication`) with automatic cursor compositing and GDI fallback when duplication is restricted.
  - Parallel multi-core `BGRA → NV12` conversion + low-latency **Media Foundation H.264** encoding and Android **`MediaCodec`** hardware decoding.
  - Live **WASAPI Loopback → Opus** system audio streaming + **Music Mode** (pauses video capture to save battery/bandwidth while keeping audio and media remote active).
- **Thoughtful Mobile UX:**
  - **Virtual Trackpad Mode (Default):** Precision laptop-style cursor gliding, tap-to-click, two-finger tap right-click, two-finger scroll, drag-lock, and Direct Touch mode.
  - **Responsive Viewport Isolation:** Switch between **Wide** (full horizontal span with comfortable height margin), **Exact 16:9 Fit**, and **Full Screen**, plus pinch-to-zoom & drag-to-pan.
  - **Developer & Productivity Tools:** Full IME + special keys (`Ctrl`, `Alt`, `Shift`, `Esc`, `Tab`, `Enter`), configurable **Unity Editor** shortcut overlay (`Q/W/E/R`, `A/S/D/F`, Play, Save), Media Remote, and emergency Windows disconnect hotkey (`Ctrl + Alt + F12`).

---

## Architecture Overview

```text
+---------------------------+        Personal Wi-Fi Hotspot (Private RFC 1918)       +---------------------------+
|      NexaLink Mobile      | <=====================================================> |       NexaLink Host       |
|   (Android 10+ / Kotlin)  |   mTLS 1.3 Signaling (:47890) + WebRTC DTLS-SRTP       |  (Windows 10/11 / .NET 10)|
|                           |   H.264 Video + Opus Audio + Mouse/Ctrl DataChannels   |                           |
|   AndroidKeyStore + Bio   |                                                         |  Windows CNG (TPM) + DPAPI|
|   BLE GATT Server         | <-----------------------------------------------------> |  BLE GATT Client          |
+---------------------------+     Bluetooth Low Energy: 3s ECDSA P-256 Challenges     +---------------------------+
                                  (10s lease, bound to Session ID + DTLS fingerprints)
```

---

## 5-Minute Setup & Quick Start

### 1. Prerequisites

| Platform | Requirements |
| :--- | :--- |
| **Windows PC** | Windows 10 or 11 (x64), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Wi-Fi & Bluetooth LE |
| **Android Phone** | Android 10+ (API 29+), Android Studio (or JDK 17–25 + Android SDK 35), Camera (for QR scan only), BLE & Hotspot |

### 2. Clone & Build

```powershell
git clone https://github.com/Satvik0001/NexaLink.git
cd NexaLink
```

#### Build Windows Host & Diagnostics
```powershell
.\BuildScripts\build-windows.ps1
```
This publishes:
- `publish\WindowsHost\NexaLink.WindowsHost.exe` — main desktop app
- `publish\ConnectivityPoc\NexaLink.ConnectivityPoc.exe` — hotspot/BLE connectivity checker

#### Build & Install Android Client
Open `AndroidClient/` in **Android Studio** and click **Run**, or use PowerShell with your phone connected over USB debugging:
```powershell
.\BuildScripts\build-android.ps1 -Install
```
*(Or download the CI debug APK artifact from GitHub Actions.)*

### 3. Connect & Pair (First Time)

1. Turn on **Personal Hotspot** on your Android phone *(mobile data can stay OFF)*.
2. Connect your Windows laptop to that hotspot and ensure **Bluetooth** is ON on both devices.
3. *(Optional first check)* Run `publish\ConnectivityPoc\NexaLink.ConnectivityPoc.exe` to confirm your phone's hotspot does not block local P2P traffic (**AP Isolation**).
4. Launch `publish\WindowsHost\NexaLink.WindowsHost.exe` normally (runs as a standard user — **do not run as Admin**; accept the **Private networks** Windows Firewall prompt on first run).
5. Click **Pair Phone (QR)** on Windows.
6. Open **NexaLink** on your phone, tap **Scan Pairing QR Code**, and verify the **6-digit SAS code** matches on both screens → confirm on Windows.

### 4. Start Remote Control

1. Ensure **NexaLink Host** is hosting (**Start Hosting**).
2. In **NexaLink Mobile**, tap **Connect**, complete **BiometricPrompt** (fingerprint/face/PIN), and click **Approve** on your Windows laptop.
3. Control your laptop using **Virtual Trackpad** or **Direct Touch**!

---

## Mobile Controls & Toolbar Guide

Tap the floating **Menu (`Tune`)** pill in the top-left corner of the remote screen to expand tools (drag the pill anywhere on screen to reposition):

| Button | Action |
| :--- | :--- |
| **Mouse / Touch** | Toggle **Virtual Trackpad** (laptop-style cursor) vs **Direct Touch** |
| **Drag Lock** | Hold/release Left Mouse Button for easy window dragging & Unity selection |
| **Keyboard** | Open `Ctrl / Alt / Shift / Esc / Tab / Enter` bar + Unicode IME text box |
| **Rotate Screen** | Switch between Landscape and Portrait views |
| **Aspect Ratio** | Cycle **Wide** (96% width × 84% height), **Exact 16:9**, and **Full Screen** |
| **HD / Quality** | Switch live between `Performance (60fps)`, `Auto (60fps Adaptive)`, `Battery Saver (24fps)`, `Balanced (45fps)`, `High Quality (60fps)` |
| **Music Mode** | Disable screen video streaming while keeping Windows audio & media controls active |
| **Unity Mode** | Open quick-tap Unity Editor toolbar (`Q/W/E/R`, `A/S/D/F`, `Ctrl+P` Play, `Ctrl+S` Save) |
| **Media Remote** | Control Windows media playback (`Prev`, `Play/Pause`, `Next`, `Vol-/+`, `Mute`, `Fullscreen`) |
| **Speed** | Toggle live FPS, encode latency, resolution, and BLE lease telemetry |
| **Power** | Disconnect session safely and release all held keys/mouse buttons |

### Emergency Disconnect on Windows
Press **`Ctrl + Alt + F12`** at any moment or click **Disconnect Now** on the Windows dashboard to immediately terminate the session and release all inputs.

---

## Repository Structure

| Folder | Description |
| :--- | :--- |
| `SharedProtocol/` | Versioned protocol constants, connection state machine enum, bounded JSON messages & validation |
| `Security/` | CNG/TPM ECDSA P-256 identity, DPAPI store, 60s QR pairing, mTLS 1.3 signaling, BLE GATT client/lease tracker, hotspot guard |
| `NativeMedia/` | DXGI Desktop Duplication + GDI fallback, parallel BGRA→NV12 + Media Foundation H.264 encoder, WASAPI Loopback + Opus, `SendInput`, WinRT media & `SIPSorcery` WebRTC |
| `WindowsHost/` | .NET 10 WPF MVVM host dashboard, QR pairing UI, trusted device manager, session approval & system tray indicator |
| `AndroidClient/` | Native Kotlin + Jetpack Compose Material 3 mobile app (`stream-webrtc-android`, MediaCodec, BLE GATT server, AndroidKeyStore, BiometricPrompt, CameraX/ML Kit) |
| `ConnectivityPoc/` | Lightweight CLI tool to verify Android hotspot peer reachability & Bluetooth radio state |
| `Tests/` | Automated xUnit security, state-machine, mTLS, WebRTC, capture & encoder test suite |
| `BuildScripts/` | PowerShell build & USB install scripts (`build-windows.ps1`, `build-android.ps1`) |
| `Documentation/` | Architecture, Security, Threat Model, Protocol, Performance, Installation, Troubleshooting, Dependencies & Test Report |

---

## Running Tests

```powershell
dotnet test Tests\NexaLink.Tests.csproj --logger "console;verbosity=normal"
```

---

## Common Troubleshooting

- **Windows Firewall blocks connection:** Allow `NexaLink.WindowsHost.exe` on **Private networks** when prompted (`TCP 47890` + local UDP WebRTC). Never disable the firewall or allow Public networks.
- **Hotspot unreachable (`ConnectivityPoc` fails):** Check your phone's hotspot settings and disable **AP Isolation / Client Isolation** if your OEM enables it by default. Also try switching hotspot band between `5 GHz` and `2.4 GHz`.
- **BLE verification fails:** Keep Bluetooth enabled on both devices and keep **NexaLink Mobile** open in the foreground while connecting (Android restricts background BLE GATT advertising).
- **Windows screen stays black:** Launch `NexaLink.WindowsHost.exe` directly from your interactive desktop session (not an isolated/headless shell) and ensure Windows isn't locked (`Win + L`). See [Documentation/TROUBLESHOOTING.md](Documentation/TROUBLESHOOTING.md) for more.

---

## Documentation Index

- [Architecture](Documentation/ARCHITECTURE.md)
- [Security Architecture](Documentation/SECURITY.md)
- [Threat Model](Documentation/THREAT_MODEL.md)
- [Protocol Specification](Documentation/PROTOCOL.md)
- [Performance & Quality Profiles](Documentation/PERFORMANCE.md)
- [Installation & Signing](Documentation/INSTALLATION.md)
- [Troubleshooting](Documentation/TROUBLESHOOTING.md)
- [Verified Dependencies](Documentation/DEPENDENCIES.md)
- [Test Report](Documentation/TEST_REPORT.md)

## License

Released under the [MIT License](LICENSE).
