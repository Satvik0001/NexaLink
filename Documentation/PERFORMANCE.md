# NexaLink Performance & Resource Optimization

## Architecture Choices for Low Latency & Low Resource Usage

1. **GPU-Assisted Desktop Capture:** `DxgiDesktopCapturer` uses `IDXGIOutputDuplication` (`Vortice.DXGI`) with a single pre-allocated staging texture, reusable BGRA buffers, crisp cursor compositing, and automatic fallback to GDI `BitBlt` if desktop duplication is unavailable. When neither the desktop nor cursor changes, no frame is encoded.
2. **Parallel BGRA → NV12 + Low-Latency H.264 Encoding:** `H264HardwareEncoder` uses multi-core `Parallel.For` unsafe pointer color-space conversion (with scaling for 720p/480p profiles), probes hardware H.264 MFTs before falling back to tuned low-latency Microsoft H.264 MFT (`MF_LOW_LATENCY`, 0 B-frames), and paces output on a dedicated `LongRunning` capture thread using `timeBeginPeriod(1)`.
3. **Coalesced Unreliable Mouse Channel:** `nexalink-mouse-unreliable` uses `ordered = false, maxRetransmits = 0` so old cursor packets never stall or queue behind lost packets (`MaxInputsPerSecond = 600` for smooth 120Hz touchscreens).
4. **Music Mode:** Disables desktop capture and H.264 encoding completely while keeping WASAPI Loopback -> Opus audio and WinRT media controls active.
5. **Idle Targets:** When no authorized session is active, desktop capture, H.264 encoding, and WASAPI capture are completely stopped.

## Quality Profiles (Configurable Live Targets)

| Profile | Target Resolution | Target FPS | Target Bitrate |
| :--- | :--- | :--- | :--- |
| Battery Saver | Up to 480p | 24 FPS | ~1.5 Mbps |
| Balanced | Up to 720p | 45 FPS | ~4.5 Mbps |
| High Quality | Up to 1080p | 60 FPS | ~8 Mbps |
| Performance (Default) | Up to 1080p | 60 FPS | ~12 Mbps |
| Auto | 1080p → 720p Adaptive | 60 FPS | 6–10 Mbps Dynamic |
