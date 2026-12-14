# NexaLink Threat Model

| Threat | Mitigation in NexaLink |
| :--- | :--- |
| **Unauthorized device on hotspot** | mTLS 1.3 client certificate required + pinned ECDSA P-256 public key in DPAPI store + explicit Windows approval. |
| **Local network interception (passive sniffing)** | mTLS 1.3 for signaling; DTLS-SRTP for WebRTC video, audio, and DataChannels. No plaintext media or input. |
| **Bluetooth impersonation (name/MAC/RSSI spoofing)** | Device name, MAC, and RSSI are never trusted for auth. Requires ECDSA P-256 signature over rotating 32B challenge + session binding hash. |
| **Replay attacks** | Single-use 60s pairing tokens; bounded sliding-window nonce cache in `ReplayAndRateLimiter`; monotonic sequence numbers on BLE and control channels. |
| **Man-in-the-middle (MITM)** | QR pairing exchanges host public key + SAS confirmation; subsequent sessions pin exact SPKI public keys in mTLS 1.3 and bind WebRTC DTLS fingerprints. |
| **Stolen phone** | Android `BiometricPrompt` / device credential gate required before session start; Windows requires local approval by default; instant device revocation on Windows Host. |
| **Session hijacking / Cross-session BLE** | BLE challenges include `SHA256(sessionId:hostDtlsFp:clientDtlsFp)`; cross-session responses are rejected. Single active controller enforced. |
| **Malformed network messages** | `ProtocolSerializer` enforces strict version (`v=1`), max payload sizes (4KB control / 64KB signaling), NaN/Infinity rejection, and never deserializes arbitrary types. |
| **Denial-of-service (DoS)** | Auth lockout after 5 failures (60s), input rate limiting (240 events/sec), bounded frame buffers, and framing length limits. |
| **Accidental internet exposure** | `HotspotNetworkGuard` rejects public IPs, VPNs, Ethernet, and virtual adapters; WebRTC uses `iceServers = []` and host-only ICE candidates. |
| **Compromised dependencies** | Minimal dependency footprint (Vortice, NAudio, Concentus, SIPSorcery, QRCoder, stream-webrtc-android, CameraX/ML Kit); no telemetry SDKs. |

## Residual Risks

NexaLink **cannot** claim to be unhackable. Residual risks include:
1. **Compromised OS / Malware:** Malware running under the same Windows user account or a rooted Android device with memory/keystore access can bypass application-level protections.
2. **Bluetooth Relay Attacks:** BLE cryptographic challenge-response proves possession of the trusted key within radio/relay range, not absolute physical proximity.
3. **OEM Hotspot AP Isolation:** Some Android OEMs block client-to-host local traffic on hotspot interfaces; NexaLink detects and reports this rather than falling back to the internet.
