# Security Policy

NexaLink is designed as a **zero-trust, local-only** personal remote desktop system. Security takes priority over convenience.

## Core Security Invariants

1. **Zero Cloud & Zero Internet Fallback:** All signaling uses mutually authenticated TLS 1.3 (`mTLS 1.3`) strictly bound to the phone's verified Wi-Fi hotspot IPv4 interface. WebRTC uses host-only ICE candidates (`iceServers = []`) with DTLS-SRTP media encryption.
2. **Dual-Channel Cryptographic Verification:** A active Wi-Fi session must remain continuously authorized by rotating ECDSA P-256 Bluetooth Low Energy (BLE GATT) challenge-responses bound to `sessionId + DTLS fingerprints`. If BLE authorization expires (10s lease), Windows releases all held inputs and terminates the session immediately.
3. **Hardware-Backed Keys:**
   - Windows private keys are stored in Windows CNG (TPM-backed when available); device trust records are encrypted via DPAPI.
   - Android private keys are stored in `AndroidKeyStore` and gated by `BiometricPrompt`.
4. **Standard User Privileges:** NexaLink Host runs strictly as `asInvoker` (never requests UAC/admin) and immediately terminates sessions if Windows locks (`Win + L`).
5. **No Telemetry / No Logging of Inputs:** Keystrokes, desktop frames, audio samples, and private keys are never recorded or transmitted externally. Diagnostic logs redact IP octets and credentials.

## Reporting a Vulnerability

If you discover a security vulnerability, **do not** open a public issue with exploit details or private logs. Please open a minimal issue asking for a private contact channel or use GitHub Private Vulnerability Reporting if enabled on the repository.
