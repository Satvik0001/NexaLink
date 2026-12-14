# NexaLink Architecture

## 1. Dual-Channel Physical Connectivity

NexaLink strictly separates **high-bandwidth media/input** from **continuous cryptographic presence verification**:

- **Personal Wi-Fi Hotspot (Local P2P Only):**
  - Mutually authenticated TLS 1.3 (`mTLS 1.3`) local signaling on TCP port `47890`, bound strictly to the verified private Wi-Fi hotspot IPv4 address (never `0.0.0.0`).
  - Native WebRTC (`SIPSorcery` on Windows, `stream-webrtc-android` on Android) configured with **host-only ICE candidates** (`iceServers = []`) and **DTLS-SRTP** encryption.
  - Video: DXGI Desktop Duplication -> NV12 -> Media Foundation H.264 hardware encoder -> RTP/SRTP -> Android `MediaCodec` hardware decoder.
  - Audio: WASAPI Loopback -> 48kHz stereo Opus (`Concentus`) -> RTP/SRTP -> Android audio track.
  - Control: Encrypted WebRTC DataChannels (`nexalink-mouse-unreliable` unordered/0-retransmit for coalesced mouse moves; `nexalink-ctrl-reliable` ordered/reliable for clicks, keyboard, media, and session commands).

- **Bluetooth Low Energy (BLE GATT):**
  - Android hosts a BLE GATT server (`7E3B1000-4A9D-4F1E-9C82-1A2B3C4D5E00`).
  - Windows acts as the BLE GATT client, sending rotating 32-byte challenges bound to `sessionId || sequence || challenge || SHA256(sessionId:hostDtlsFp:clientDtlsFp)` every 3 seconds.
  - A 10-second authorization lease is maintained; if BLE fails or expires, Windows immediately releases all held inputs and terminates the session.

## 2. Strict Connection State Machine

```
Disconnected -> CheckingHotspot -> CheckingBluetooth -> DiscoveringAuthorizedDevice
  -> AuthenticatingDevice -> AwaitingAuthorization -> NegotiatingSecureMedia -> Connected
```

- Any failure in hotspot binding, mTLS pinning, BLE lease, or Windows workstation lock transitions immediately to `SessionTerminated` or `SecurityError` (fail-closed) and invokes `SendInputController.ReleaseAllInputs()`.
- Remote input is processed **only** when `State == Connected && IsNetworkValid && IsBleLeaseValid && !IsWindowsLocked`.

## 3. Hotspot Ownership Limitation Note

On Windows, the OS does not expose a cryptographic proof of which physical phone owns a Wi-Fi SSID. NexaLink mitigates SSID spoofing by:
1. Filtering out Ethernet, VPNs, virtual adapters, and public IPs.
2. Binding strictly to the private RFC 1918 Wi-Fi interface.
3. Requiring mTLS 1.3 with pinned ECDSA P-256 peer public keys.
4. Requiring continuous BLE GATT challenge-response bound to the exact active Wi-Fi session ID and DTLS fingerprints.
