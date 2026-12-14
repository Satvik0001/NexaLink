# NexaLink Communication Protocol (v1)

## 1. Framing & Versioning

- **Signaling (over mTLS 1.3 TCP port `47890`):** 4-byte big-endian length prefix (`<= 65536` bytes) followed by UTF-8 JSON `SignalingEnvelope` (`v: 1`, `type`, `sessionId`, `nonce`, `ts`, `payload`).
- **Control (over WebRTC DataChannels):** UTF-8 JSON `ControlMessage` (`v: 1`, `seq`, `type`, bounded `<= 4096` bytes).
  - `nexalink-mouse-unreliable`: unordered, `maxRetransmits = 0` for `mouse_move` (prevents stale cursor queue buildup).
  - `nexalink-ctrl-reliable`: ordered, reliable for `mouse_btn`, `mouse_scroll`, `key_event`, `text_input`, `media_cmd`, `quality_change`, `display_select`, `music_mode`, `audio_mute`, `clipboard_push`, `release_all`, `disconnect`.
  - `nexalink-stats`: host-to-client `PerformanceStatsPacket` every 1 second.

## 2. BLE GATT Service (`7E3B1000-4A9D-4F1E-9C82-1A2B3C4D5E00`)

- `7E3B1001-...` (Write): `BleChallengePacket` (`v`, `sessionId`, `seq`, `challenge`, `sessionHash`).
- `7E3B1002-...` (Read): `BleResponsePacket` (`v`, `sessionId`, `seq`, `deviceId`, `signature`).
- Lease duration: `10s`, heartbeat interval: `3s`.
