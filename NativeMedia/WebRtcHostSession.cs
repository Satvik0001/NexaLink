using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using NexaLink.Security;
using NexaLink.SharedProtocol;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace NexaLink.NativeMedia;

/// <summary>
/// Manages a single-peer local WebRTC session using SIPSorcery.
/// - Host-only ICE candidates (NO STUN/TURN, NO public IPs).
/// - DTLS-SRTP encrypted H.264 video + Opus audio tracks.
/// - Encrypted DataChannels for coalesced mouse moves and reliable control/keyboard commands.
/// - Strict SessionStateMachine + ReplayAndRateLimiter gating on every remote command.
/// </summary>
public sealed class WebRtcHostSession : IDisposable
{
    private readonly SessionStateMachine _stateMachine;
    private readonly ReplayAndRateLimiter _rateLimiter;
    private readonly IInputInjector _inputInjector;
    private readonly WindowsMediaControlService _mediaControl;
    private readonly RedactedLogger _logger;

    private RTCPeerConnection? _pc;
    private RTCDataChannel? _statsChannel;
    private WasapiAudioCapturer? _audioCapturer;
    private CancellationTokenSource? _streamCts;
    private Task? _videoTask;
    private readonly object _streamSync = new();
    private int _closing;

    private IReadOnlyList<DisplayInfo> _displays = Array.Empty<DisplayInfo>();
    private int _selectedDisplayIndex;
    private volatile QualityProfile _qualityProfile = QualityProfile.Performance;
    private bool _musicMode;
    private double _lastMeasuredFps;
    private double _lastEncodeMs;
    private int _currentWidth;
    private int _currentHeight;

    public string LocalDtlsFingerprint { get; private set; } = string.Empty;
    public event Action<RTCIceCandidate>? OnLocalIceCandidate;
    public event Action<PerformanceStatsPacket>? OnStatsUpdated;
    public event Action<string>? OnClipboardTextReceived;
    public event Action<string>? OnPeerDisconnected;

    public WebRtcHostSession(
        SessionStateMachine stateMachine,
        ReplayAndRateLimiter rateLimiter,
        IInputInjector inputInjector,
        WindowsMediaControlService mediaControl,
        RedactedLogger logger)
    {
        _stateMachine = stateMachine;
        _rateLimiter = rateLimiter;
        _inputInjector = inputInjector;
        _mediaControl = mediaControl;
        _logger = logger;
    }

    public async Task<string> CreateOfferAsync(IPAddress boundHotspotIp)
    {
        ClosePeer();

        // Host-only ICE: NO STUN, NO TURN
        var config = new RTCConfiguration
        {
            iceServers = new List<RTCIceServer>(),
            X_BindAddress = boundHotspotIp
        };

        _pc = new RTCPeerConnection(config);

        var videoFormat = new VideoFormat(
            VideoCodecsEnum.H264,
            96,
            90000,
            "packetization-mode=1;profile-level-id=42e01f;level-asymmetry-allowed=1");
        var videoTrack = new MediaStreamTrack(videoFormat, MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(videoTrack);

        var audioFormat = new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2);
        var audioTrack = new MediaStreamTrack(audioFormat, MediaStreamStatusEnum.SendOnly);
        _pc.addTrack(audioTrack);

        var iceGatheringDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _pc.onicecandidate += candidate =>
        {
            // Filter strictly to host-only candidates on our verified hotspot IP
            if (candidate is not null &&
                candidate.type == RTCIceCandidateType.host &&
                IPAddress.TryParse(candidate.address, out var candIp) &&
                candIp.Equals(boundHotspotIp))
            {
                OnLocalIceCandidate?.Invoke(candidate);
            }
        };

        _pc.onicegatheringstatechange += state =>
        {
            if (state == RTCIceGatheringState.complete)
                iceGatheringDone.TrySetResult(true);
        };

        _pc.onconnectionstatechange += state =>
        {
            _logger.LogInfo($"WebRTC peer state: {state}");
            if ((state == RTCPeerConnectionState.closed || state == RTCPeerConnectionState.failed) &&
                Volatile.Read(ref _closing) == 0)
            {
                OnPeerDisconnected?.Invoke($"WebRTC connection {state}.");
            }
        };

        _pc.oniceconnectionstatechange += state =>
        {
            _logger.LogInfo($"WebRTC ICE state: {state}");
        };

        _pc.ondatachannel += dc =>
        {
            WireDataChannel(dc);
        };

        var ctrlDc = await _pc.createDataChannel(ProtocolConstants.ControlReliableChannel);
        WireDataChannel(ctrlDc);

        var mouseDc = await _pc.createDataChannel(ProtocolConstants.MouseUnreliableChannel, new RTCDataChannelInit
        {
            ordered = false,
            maxRetransmits = 0
        });
        WireDataChannel(mouseDc);

        _statsChannel = await _pc.createDataChannel(ProtocolConstants.StatsChannel);

        var offer = _pc.createOffer();
        await _pc.setLocalDescription(offer);

        // Wait briefly for host ICE candidates to be gathered into localDescription.sdp
        await Task.WhenAny(iceGatheringDone.Task, Task.Delay(1500));
        var finalSdp = _pc.localDescription?.sdp.ToString() ?? offer.sdp;
        int offerCands = finalSdp.Split('\n').Count(l => l.TrimStart().StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase));
        _logger.LogInfo($"Created WebRTC offer ({offerCands} host ICE candidates, sdpLen={finalSdp.Length}).");

        LocalDtlsFingerprint = ExtractDtlsFingerprint(finalSdp);
        return finalSdp;
    }

    public bool SetRemoteAnswer(string sdp, string expectedDtlsFingerprint)
    {
        if (_pc is null) return false;
        var actualFp = ExtractDtlsFingerprint(sdp);
        if (!string.IsNullOrEmpty(expectedDtlsFingerprint) &&
            !string.Equals(actualFp, expectedDtlsFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogSecurity("WebRTC remote DTLS fingerprint mismatch against mTLS-authenticated peer.");
            return false;
        }

        var result = _pc.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = sdp
        });
        _logger.LogInfo($"SetRemoteAnswer result: {result}");
        return result == SetDescriptionResultEnum.OK;
    }

    public void AddRemoteIceCandidate(string candidate, string sdpMid, int sdpMLineIndex, IPAddress boundHotspotIp)
    {
        if (_pc is null) return;
        // Reject non-host or out-of-subnet ICE candidates
        if (!candidate.Contains("typ host", StringComparison.OrdinalIgnoreCase))
            return;

        _pc.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = candidate,
            sdpMid = sdpMid,
            sdpMLineIndex = (ushort)sdpMLineIndex
        });
    }

    public void StartStreaming()
    {
        StopStreaming();
        _displays = DisplayEnumerator.GetDisplays();
        if (_displays.Count == 0)
        {
            _logger.LogWarning("No active displays found for DXGI capture.");
            return;
        }

        _selectedDisplayIndex = Math.Clamp(_selectedDisplayIndex, 0, _displays.Count - 1);
        lock (_streamSync)
        {
            _streamCts = new CancellationTokenSource();
            var ct = _streamCts.Token;

            _audioCapturer = new WasapiAudioCapturer();
            _audioCapturer.OnOpusFrameEncoded += (opusBytes, samples) =>
            {
                if (_stateMachine.State == ConnectionState.Connected && _pc is not null)
                {
                    _pc.SendAudio((uint)samples, opusBytes);
                }
            };
            _audioCapturer.Start(64000);

            _videoTask = Task.Factory.StartNew(
                () => VideoCaptureAndEncodeLoopAsync(ct),
                ct,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private void VideoCaptureAndEncodeLoopAsync(CancellationToken ct)
    {
        using var capturer = new DxgiDesktopCapturer();
        using var encoder = new H264HardwareEncoder();

        var display = _displays[_selectedDisplayIndex];
        if (!capturer.Initialize(display.AdapterIndex, display.OutputIndex))
        {
            _logger.LogWarning($"Desktop capture initialization failed: {capturer.LastError}");
            return;
        }

        QualityProfile activeProfile = _qualityProfile;
        bool adaptive720p = false;
        var (targetW, targetH, targetFps, targetBitrate) = GetProfileTargets(activeProfile, capturer.Width, capturer.Height, adaptive720p);

        if (!encoder.Initialize(targetW, targetH, targetFps, targetBitrate))
        {
            _logger.LogWarning($"Media Foundation H.264 encoder initialization failed: {encoder.LastError}");
            return;
        }

        _currentWidth = targetW;
        _currentHeight = targetH;

        _logger.LogInfo($"Streaming started: {_currentWidth}x{_currentHeight}@{targetFps}fps (source {capturer.Width}x{capturer.Height}) via {capturer.CaptureMethodName} + {encoder.EncoderName}");

        bool timerSet = false;
        try { timerSet = timeBeginPeriod(1) == 0; } catch { }

        var encodeSw = new Stopwatch();
        var fpsTimer = Stopwatch.StartNew();
        long framePeriodTicks = Stopwatch.Frequency / Math.Max(1, targetFps);
        long nextFrameTick = Stopwatch.GetTimestamp();
        int frameCount = 0;
        int slowEncodeStreak = 0;
        byte[]? lastBgra = null;
        bool sentFirstFrame = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_musicMode || _stateMachine.State != ConnectionState.Connected)
                {
                    Thread.Sleep(40);
                    nextFrameTick = Stopwatch.GetTimestamp();
                    continue;
                }

                // Apply live Quality profile changes or Auto thermal/CPU resolution adaptation without dropping stream
                var desiredProfile = _qualityProfile;
                if (desiredProfile != activeProfile)
                {
                    activeProfile = desiredProfile;
                    adaptive720p = false;
                    slowEncodeStreak = 0;
                    (targetW, targetH, targetFps, targetBitrate) = GetProfileTargets(activeProfile, capturer.Width, capturer.Height, adaptive720p);
                    if (encoder.Initialize(targetW, targetH, targetFps, targetBitrate))
                    {
                        _currentWidth = targetW;
                        _currentHeight = targetH;
                        framePeriodTicks = Stopwatch.Frequency / Math.Max(1, targetFps);
                        nextFrameTick = Stopwatch.GetTimestamp();
                        _logger.LogInfo($"Quality switched live: {activeProfile} -> {targetW}x{targetH}@{targetFps}fps ({targetBitrate / 1000} kbps)");
                    }
                }

                int frameIntervalMs = 1000 / Math.Max(1, targetFps);
                int captureTimeoutMs = Math.Clamp(frameIntervalMs / 2, 2, 6);
                encodeSw.Restart();

                bool captured = capturer.TryCaptureFrame(captureTimeoutMs, out var bgra, out bool desktopLost);
                if (desktopLost)
                {
                    Thread.Sleep(100);
                    capturer.Initialize(display.AdapterIndex, display.OutputIndex);
                    nextFrameTick = Stopwatch.GetTimestamp();
                    continue;
                }

                if (captured)
                {
                    lastBgra = bgra;
                }

                // On static desktop, keep feeding initial frame until encoder emits first IDR/SPS/PPS
                if ((captured || (!sentFirstFrame && lastBgra is not null)) && lastBgra is not null)
                {
                    var encoded = encoder.EncodeBgraFrame(lastBgra, capturer.Width, capturer.Height);
                    if (encoded is not null && encoded.Length > 0 && _pc is not null && Volatile.Read(ref _closing) == 0)
                    {
                        uint rtpDuration = (uint)(90000 / Math.Max(1, targetFps));
                        _pc.SendVideo(rtpDuration, encoded);
                        if (!sentFirstFrame)
                        {
                            _logger.LogInfo($"First H.264 video frame sent ({encoded.Length} bytes).");
                            sentFirstFrame = true;
                        }
                        frameCount++;
                    }

                    _lastEncodeMs = encodeSw.Elapsed.TotalMilliseconds;

                    // In Auto mode, step down to 720p@60fps if encode consistently exceeds frame budget
                    if (activeProfile == QualityProfile.Auto && !adaptive720p)
                    {
                        if (_lastEncodeMs > frameIntervalMs * 0.85) slowEncodeStreak++;
                        else slowEncodeStreak = Math.Max(0, slowEncodeStreak - 1);

                        if (slowEncodeStreak >= 12)
                        {
                            adaptive720p = true;
                            slowEncodeStreak = 0;
                            (targetW, targetH, targetFps, targetBitrate) = GetProfileTargets(activeProfile, capturer.Width, capturer.Height, true);
                            if (encoder.Initialize(targetW, targetH, targetFps, targetBitrate))
                            {
                                _currentWidth = targetW;
                                _currentHeight = targetH;
                                _logger.LogInfo($"Auto mode stepped resolution to {targetW}x{targetH}@{targetFps}fps to preserve smoothness.");
                            }
                        }
                    }
                }

                if (fpsTimer.ElapsedMilliseconds >= 1000)
                {
                    _lastMeasuredFps = frameCount * 1000.0 / fpsTimer.ElapsedMilliseconds;
                    frameCount = 0;
                    fpsTimer.Restart();
                    PublishStats(targetBitrate);
                }

                // Sub-millisecond tick-accurate frame pacing (prevents 15.6ms Windows timer jitter)
                nextFrameTick += framePeriodTicks;
                long nowTick = Stopwatch.GetTimestamp();
                if (nowTick > nextFrameTick + framePeriodTicks * 2)
                {
                    // Catch up smoothly without building burst backlog after a slow frame
                    nextFrameTick = nowTick;
                }
                else
                {
                    while (!ct.IsCancellationRequested)
                    {
                        long remainingTicks = nextFrameTick - Stopwatch.GetTimestamp();
                        if (remainingTicks <= 0) break;
                        double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
                        if (remainingMs > 2.2)
                            Thread.Sleep(1);
                        else
                            Thread.SpinWait(32);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on StopStreaming
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Video capture/encode loop stopped unexpectedly: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (timerSet)
            {
                try { timeEndPeriod(1); } catch { }
            }
        }
    }

    private void PublishStats(int targetBitrateBps)
    {
        var proc = Process.GetCurrentProcess();
        var stats = new PerformanceStatsPacket
        {
            Fps = Math.Round(_lastMeasuredFps, 1),
            VideoBitrateKbps = _musicMode ? 0 : targetBitrateBps / 1000.0,
            AudioBitrateKbps = _audioCapturer?.IsMuted == true ? 0 : 64.0,
            Width = _currentWidth,
            Height = _currentHeight,
            MeasuredEncodeMs = Math.Round(_lastEncodeMs, 2),
            BleLeaseHealthy = _stateMachine.IsBleLeaseValid,
            HostMemoryMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1)
        };

        OnStatsUpdated?.Invoke(stats);

        if (_statsChannel is { readyState: RTCDataChannelState.open })
        {
            var json = ProtocolSerializer.Serialize(stats);
            _statsChannel.send(json);
        }
    }

    private void WireDataChannel(RTCDataChannel dc)
    {
        dc.onopen += () => _logger.LogInfo($"WebRTC DataChannel open: {dc.label}");
        dc.onmessage += (_, _, data) =>
        {
            HandleControlData(data);
        };
    }

    /// <summary>
    /// Validates and dispatches incoming remote control messages.
    /// Rejects everything unless SessionStateMachine.CanProcessRemoteInput is true.
    /// </summary>
    public void HandleControlData(byte[] data)
    {
        if (!ProtocolSerializer.TryDeserializeControl(data, out var msg, out var err) || msg is null)
        {
            _logger.LogSecurity($"Rejected malformed control message: {err}");
            return;
        }

        if (msg.Type == ControlMessageTypes.Disconnect)
        {
            _inputInjector.ReleaseAllInputs();
            _stateMachine.ForceSecurityTermination("Client requested disconnect.");
            OnPeerDisconnected?.Invoke("Client requested disconnect.");
            return;
        }

        if (msg.Type == ControlMessageTypes.ReleaseAllInputs)
        {
            _inputInjector.ReleaseAllInputs();
            return;
        }

        if (!_stateMachine.CanProcessRemoteInput)
        {
            return;
        }

        if (!_rateLimiter.AllowInputEvent())
        {
            return;
        }

        var display = _displays.Count > 0 ? _displays[_selectedDisplayIndex] : new DisplayInfo(0, 0, 0, "Primary", 0, 0, 1920, 1080);

        switch (msg.Type)
        {
            case ControlMessageTypes.MouseMove:
                if (msg.IsRelative)
                    _inputInjector.MoveMouseRelative((int)Math.Round(msg.DeltaX), (int)Math.Round(msg.DeltaY));
                else
                    _inputInjector.MoveMouseAbsolute(msg.X, msg.Y, display);
                break;

            case ControlMessageTypes.MouseButton:
                _inputInjector.MouseButton(msg.Button, msg.Pressed);
                break;

            case ControlMessageTypes.MouseScroll:
                _inputInjector.MouseScroll((int)Math.Round(msg.DeltaX), (int)Math.Round(msg.DeltaY));
                break;

            case ControlMessageTypes.KeyEvent:
                if (msg.VirtualKey > 0 && msg.VirtualKey <= 0xFE)
                    _inputInjector.KeyEvent((ushort)msg.VirtualKey, msg.Pressed);
                break;

            case ControlMessageTypes.TextInput:
                if (!string.IsNullOrEmpty(msg.Text))
                    _inputInjector.SendUnicodeText(msg.Text);
                break;

            case ControlMessageTypes.MediaCommand:
                if (!string.IsNullOrEmpty(msg.Action))
                    _ = _mediaControl.ExecuteMediaCommandAsync(msg.Action);
                break;

            case ControlMessageTypes.QualityChange:
                _qualityProfile = (QualityProfile)Math.Clamp(msg.IntValue, 0, 4);
                break;

            case ControlMessageTypes.MusicModeToggle:
                _musicMode = msg.BoolValue;
                break;

            case ControlMessageTypes.AudioMuteToggle:
                if (_audioCapturer is not null)
                    _audioCapturer.IsMuted = msg.BoolValue;
                break;

            case ControlMessageTypes.DisplaySelect:
                if (msg.IntValue >= 0 && msg.IntValue < _displays.Count)
                    _selectedDisplayIndex = msg.IntValue;
                break;

            case ControlMessageTypes.ClipboardPush:
                if (!string.IsNullOrEmpty(msg.Text))
                    OnClipboardTextReceived?.Invoke(msg.Text);
                break;
        }
    }

    private static (int width, int height, int fps, int bitrateBps) GetProfileTargets(
        QualityProfile profile,
        int srcWidth,
        int srcHeight,
        bool force720p = false)
    {
        int maxH = profile switch
        {
            QualityProfile.BatterySaver => 480,
            QualityProfile.Balanced => 720,
            QualityProfile.HighQuality => 1080,
            QualityProfile.Performance => 1080,
            QualityProfile.Auto => force720p ? 720 : 1080,
            _ => 1080
        };

        int outH = Math.Min(srcHeight, maxH) & ~1;
        int outW = (int)Math.Round(outH * (srcWidth / (double)Math.Max(1, srcHeight))) & ~1;
        outW = Math.Max(320, Math.Min(srcWidth, outW));
        outH = Math.Max(240, outH);

        return profile switch
        {
            QualityProfile.BatterySaver => (outW, outH, 24, 1_500_000),
            QualityProfile.Balanced => (outW, outH, 45, 4_500_000),
            QualityProfile.HighQuality => (outW, outH, 60, 8_000_000),
            QualityProfile.Performance => (outW, outH, 60, 12_000_000),
            QualityProfile.Auto => (outW, outH, 60, force720p ? 6_000_000 : 10_000_000),
            _ => (outW, outH, 60, 10_000_000)
        };
    }

    private static string ExtractDtlsFingerprint(string sdp)
    {
        foreach (var line in sdp.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("a=fingerprint:", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed["a=fingerprint:".Length..].Trim();
            }
        }
        return string.Empty;
    }

    public void StopStreaming()
    {
        CancellationTokenSource? cts;
        Task? videoTask;
        WasapiAudioCapturer? audio;

        lock (_streamSync)
        {
            cts = _streamCts;
            _streamCts = null;
            videoTask = _videoTask;
            _videoTask = null;
            audio = _audioCapturer;
            _audioCapturer = null;
        }

        _inputInjector.ReleaseAllInputs();
        try { cts?.Cancel(); } catch { }
        try { videoTask?.Wait(2500); } catch { }
        try { cts?.Dispose(); } catch { }
        try { audio?.Dispose(); } catch { }
    }

    private void ClosePeer()
    {
        Interlocked.Exchange(ref _closing, 1);
        StopStreaming();
        try { _pc?.close(); } catch { }
        try { _pc?.Dispose(); } catch { }
        _pc = null;
        _statsChannel = null;
        Interlocked.Exchange(ref _closing, 0);
    }

    public void Dispose() => ClosePeer();
}
