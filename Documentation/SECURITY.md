# NexaLink Security Architecture

## 1. Zero-Trust Principles

- **No Implicit Network Trust:** Being on the same Wi-Fi hotspot or paired in Windows/Android OS Bluetooth settings grants zero access.
- **Asymmetric Device Identity:**
  - Windows: ECDSA P-256 keypair stored in Windows CNG (`Microsoft Platform Crypto Provider` TPM when available, else `Microsoft Software Key Storage Provider`).
  - Android: ECDSA P-256 keypair stored in `AndroidKeyStore` (hardware-backed TEE/StrongBox when available).
  - Trusted peer public keys on Windows are encrypted at rest with **Windows DPAPI** (`DataProtectionScope.CurrentUser`).
- **QR First-Time Pairing:**
  - 32-byte CSPRNG one-time token with 60-second TTL, atomically consumed on first use.
  - QR contains only local IP/port, public key fingerprint/SPKI, BLE UUID, and ephemeral token — never private keys or Windows passwords.
  - Both devices compute a 6-digit Short Authentication String (SAS) over `SHA256(hostPubKey || clientPubKey || clientNonce || token)` and require physical confirmation on Windows.
- **Mutually Authenticated TLS 1.3 + DTLS Binding:**
  - `SslStream` (Windows) and `SSLSocket` (Android) enforce `TLSv1.3` and strict public-key pinning.
  - WebRTC SDP DTLS fingerprints are bound to the mTLS signaling session and verified before media starts.
- **Standard-User Execution & OS Boundaries:**
  - `WindowsHost` runs with `requestedExecutionLevel level="asInvoker"`.
  - Never bypasses UAC, Windows lock screen, or Secure Desktop.
  - `SystemEvents.SessionSwitch` (`SessionLock`) immediately terminates any active session.
  - Emergency local disconnect hotkey: `Ctrl + Alt + F12`.
- **Privacy:**
  - Zero telemetry, analytics, cloud calls, or third-party SDKs.
  - `RedactedLogger` strips credentials/tokens and masks IPv4 octets; typed keyboard content, screen frames, and audio are never logged.
