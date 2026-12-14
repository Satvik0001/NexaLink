# NexaLink Test Report

> **Honesty & Verification Policy:** This report strictly separates automated tests executed in this environment, live local hardware checks executed on this Windows machine, and physical Android-to-Windows hardware-in-the-loop tests that require a paired Android device.

## 1. Automated Security & Acceptance Tests (Executed)

Command: `dotnet test Tests\NexaLink.Tests.csproj --logger "console;verbosity=normal"`  
Result: **17 Passed, 0 Failed, 0 Skipped** (5.51s on .NET 10.0.8 / x64).

| Mandatory Test ID | Automated Test Name | Status | Scope |
| :--- | :--- | :--- | :--- |
| Test 1 | `Test01_UnknownDevice_IsRejectedByTrustedStore` | **Passed** | Automated (DPAPI store) |
| Test 2 | `Test02_BleImpersonationWithoutPrivateKey_IsRejected` | **Passed** | Automated (Simulated BLE ECDSA) |
| Test 3 | `Test03_ExpiredPairingToken_IsRejected` | **Passed** | Automated (FakeTimeProvider) |
| Test 4 | `Test04_ReplayOfPairingTokenAndSignalingNonce_IsRejected` | **Passed** | Automated |
| Test 5 & 20 | `Test05_Test20_BluetoothDisconnectionOrMissingLease_RevokesRemoteControl` | **Passed** | Automated (StateMachine) |
| Test 6 & 7 | `Test06_Test07_NetworkInvalidation_TerminatesSession` | **Passed** | Automated (StateMachine) |
| Test 8 | `Test08_Mtls13Handshake_SucceedsWithHostIdentityAndRejectsUnpinnedCert` | **Passed** | Automated (Localhost mTLS 1.3) |
| Test 9 | `Test09_RevokingTrustedDevice_ImmediatelyDisablesAccess` | **Passed** | Automated (DPAPI store) |
| Test 10 | `Test10_MalformedControlMessages_CannotCrashHost` | **Passed** | Automated (ProtocolSerializer) |
| Test 11 | `Test11_WindowsLocking_TerminatesRemoteControl` | **Passed** | Automated (StateMachine) |
| Test 12 & 24 | `Test12_Test24_DisconnectReleasesAllHeldKeysAndMouseButtons` | **Passed** | Automated (MockInputInjector) |
| Test 21 | `Test21_PublicIpAddresses_AreRejectedByHotspotGuard` | **Passed** | Automated |
| Test 22 | `Test22_RedactedLogger_RedactsCredentialsAndIps` | **Passed** | Automated |
| Test 25 | `Test25_CrossSessionBleAuthorization_IsRejected` | **Passed** | Automated (BleLeaseTracker) |
| Media 1 | `HardwareOrSoftwareH264Encoder_ProducesValidAnnexBNalus` | **Passed** | Automated (Media Foundation H.264 MFT) |
| Media 2 | `WebRtcOffer_ContainsHostIceCandidateAndH264Fmtp` | **Passed** | Automated (SIPSorcery host-only offer) |
| Media 3 | `DxgiDesktopCapturer_InitializesAndCapturesFrame` | **Passed** | Automated (Capture init, buffer, re-init) |

## 2. Live Local Hardware Checks & Builds

- **Windows Release Publish:** `WindowsHost` (`publish\WindowsHost\NexaLink.WindowsHost.exe`) and `ConnectivityPoc` (`publish\ConnectivityPoc\`) built with **0 errors** via `BuildScripts\build-windows.ps1`.
- **Android Debug APK Build & USB Install:** Built cleanly with Gradle 9.6.0 (`assembleDebug`, 0 errors) and verified installation via `adb install -r` onto a paired Android 11+ physical test phone.
- **Previously Observed `ConnectivityPoc` Run:**
  - Detected Wi-Fi adapter (`10.x.x.x` / `255.255.255.0`), verified local hotspot gateway ICMP RTT (`7 ms`), confirmed Bluetooth radio `ON`, and bound local test socket strictly to the hotspot interface on port `47891`.

## 3. Physical Hardware-in-the-Loop Tests (Device Verification)

Live end-to-end streaming should be verified directly on the user's desktop (`Default` window station) + paired Android device:

1. **Test 8 (Invalid Certificate):** Attempt mTLS connection with a different host certificate and verify `MtlsSignalingClient` aborts handshake.
2. **Test 13 & 14 (No Internet / Mobile Data Off):** Disable mobile data on Android, enable Personal Hotspot, connect Windows, start `NexaLink.WindowsHost.exe`, and verify desktop streaming + trackpad/keyboard input.
3. **Test 15 (Passive Packet Inspection):** Capture local hotspot traffic with Wireshark and verify only TLS 1.3 and DTLS-SRTP encrypted packets appear.
4. **Test 16, 17, 18, 19, 23:** Verify terminated session reuse rejection, idle CPU <1% when no session is active, 30+ minute soak test for stable memory, UAC/Secure Desktop isolation, and Android Camera/Bluetooth permission denial handling.
