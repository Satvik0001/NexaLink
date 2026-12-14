using System.Runtime.InteropServices;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace NexaLink.NativeMedia;

/// <summary>
/// Hardware-accelerated H.264 encoder using Windows Media Foundation MFT (NVENC/QSV/AMF when available,
/// falling back to Microsoft H.264 Video Encoder MFT). Configured for low-latency real-time streaming.
/// </summary>
public sealed class H264HardwareEncoder : IDisposable
{
    private IMFTransform? _encoder;
    private IMFMediaEventGenerator? _eventGen;
    private bool _isAsyncMft;
    private int _pendingInputTokens;
    private byte[]? _nv12Buffer;
    private int _width;
    private int _height;
    private int _fps;
    private int _bitrateBps;
    private long _frameIndex;
    private bool _mfStarted;

    public bool IsHardwareAccelerated { get; private set; }
    public string EncoderName { get; private set; } = "Uninitialized";
    public string LastError { get; private set; } = string.Empty;

    public bool Initialize(int width, int height, int fps, int bitrateBps)
    {
        Dispose();

        // H.264 requires even dimensions
        _width = width & ~1;
        _height = height & ~1;
        _fps = Math.Clamp(fps, 10, 60);
        _bitrateBps = Math.Clamp(bitrateBps, 300_000, 20_000_000);
        _frameIndex = 0;
        _pendingInputTokens = 0;
        LastError = string.Empty;

        try
        {
            MFStartup(true).CheckError();
            _mfStarted = true;

            var outputType = new RegisterTypeInfo
            {
                GuidMajorType = MediaTypeGuids.Video,
                GuidSubtype = VideoFormatGuids.H264
            };

            // Try hardware MFT (QuickSync / NVENC) first with a smoke encode; fall back cleanly to tuned synchronous MFT
            if (!TryActivateHardwareWithSmokeTest(outputType) &&
                !TryActivateAndConfigure(outputType, EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter, isHardware: false))
            {
                return false;
            }

            _encoder!.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            if (_nv12Buffer is null)
                _nv12Buffer = new byte[_width * _height * 3 / 2];
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            Dispose();
            return false;
        }
    }

    private bool TryActivateHardwareWithSmokeTest(RegisterTypeInfo outputType)
    {
        if (!TryActivateAndConfigure(outputType, EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter, isHardware: true))
            return false;

        try
        {
            _encoder!.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _encoder.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            _nv12Buffer = new byte[_width * _height * 3 / 2];
            // Feed 5 test frames without resetting timestamps so async MFT state & sample times remain strictly monotonic
            for (int i = 0; i < 5; i++)
            {
                _ = EncodeNv12FrameInternal();
            }
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"HW MFT smoke failed ({EncoderName}): {ex.Message}";
            _eventGen?.Dispose();
            _eventGen = null;
            _isAsyncMft = false;
            _encoder?.Dispose();
            _encoder = null;
            _nv12Buffer = null;
            IsHardwareAccelerated = false;
            return false;
        }
    }

    private bool TryActivateAndConfigure(RegisterTypeInfo outputType, EnumFlag flags, bool isHardware)
    {
        using var activates = MFTEnumEx(TransformCategoryGuids.VideoEncoder, (uint)flags, null, outputType);
        foreach (var activate in activates)
        {
            IMFTransform? candidate = null;
            try
            {
                candidate = activate.ActivateObject<IMFTransform>();
                var attrs = candidate.Attributes;
                bool unlockedAsync = false;
                if (attrs is not null)
                {
                    try { attrs.Set(SinkWriterAttributeKeys.LowLatency, 1u); } catch { }
                    try
                    {
                        attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
                        unlockedAsync = true;
                    }
                    catch { }
                }

                _encoder = candidate;
                ConfigureLowLatencyCodecApi();
                ConfigureMediaTypes();
                _eventGen = unlockedAsync ? _encoder.QueryInterfaceOrNull<IMFMediaEventGenerator>() : null;
                _isAsyncMft = _eventGen is not null;
                IsHardwareAccelerated = isHardware;
                var name = activate.FriendlyName;
                EncoderName = string.IsNullOrWhiteSpace(name)
                    ? (isHardware ? "Hardware H.264 MFT" : "Microsoft H.264 Video Encoder MFT")
                    : name;
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"{activate.FriendlyName}: {ex.Message}";
                candidate?.Dispose();
                _encoder = null;
                _eventGen = null;
                _isAsyncMft = false;
            }
        }
        return false;
    }

    private static readonly Guid CodecApiIid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid CodecApiLowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CodecApiDefaultBPictureCount = new("753f5990-61b4-4d6e-8bb5-15a74e780912");
    private static readonly Guid CodecApiGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CodecApiQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    private static readonly Guid CodecApiRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeCodecApi
    {
        int IsSupported(ref Guid Api);
        int IsModifiable(ref Guid Api);
        int GetParameterRange(ref Guid Api, out object ValueMin, out object ValueMax, out object SteppingDelta);
        int GetParameterValues(ref Guid Api, out IntPtr Values, out uint ValuesCount);
        int GetDefaultValue(ref Guid Api, [MarshalAs(UnmanagedType.Struct)] out object Value);
        int GetValue(ref Guid Api, [MarshalAs(UnmanagedType.Struct)] out object Value);
        int SetValue(ref Guid Api, [MarshalAs(UnmanagedType.Struct)] in object Value);
    }

    private void ConfigureLowLatencyCodecApi()
    {
        if (_encoder is null) return;
        IntPtr codecPtr = IntPtr.Zero;
        try
        {
            var iid = CodecApiIid;
            if (Marshal.QueryInterface(_encoder.NativePointer, ref iid, out codecPtr) != 0 || codecPtr == IntPtr.Zero)
                return;

            var codecApi = (INativeCodecApi)Marshal.GetObjectForIUnknown(codecPtr);
            SetCodecProp(codecApi, CodecApiLowLatency, true);
            SetCodecProp(codecApi, CodecApiDefaultBPictureCount, 0u);
            SetCodecProp(codecApi, CodecApiGopSize, (uint)Math.Max(15, _fps));
            SetCodecProp(codecApi, CodecApiQualityVsSpeed, 20u); // High speed real-time 60fps
            SetCodecProp(codecApi, CodecApiRateControlMode, 0u); // CBR
        }
        catch { }
        finally
        {
            if (codecPtr != IntPtr.Zero) Marshal.Release(codecPtr);
        }
    }

    private static void SetCodecProp(INativeCodecApi api, Guid prop, object val)
    {
        try
        {
            var g = prop;
            api.SetValue(ref g, in val);
        }
        catch { }
    }

    private void ConfigureMediaTypes()
    {
        if (_encoder is null) return;

        using var outType = MFCreateMediaType();
        outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)_bitrateBps);
        outType.Set(MediaTypeAttributeKeys.InterlaceMode, 2); // Progressive
        outType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)_width, (uint)_height));
        outType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt64((uint)_fps, 1));
        outType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66); // Baseline / Low-latency
        _encoder.SetOutputType(0, outType, 0);

        using var inType = MFCreateMediaType();
        inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        inType.Set(MediaTypeAttributeKeys.InterlaceMode, 2);
        inType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)_width, (uint)_height));
        inType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt64((uint)_fps, 1));
        _encoder.SetInputType(0, inType, 0);
    }

    public byte[]? EncodeBgraFrame(ReadOnlySpan<byte> bgra, int srcWidth, int srcHeight)
    {
        if (_encoder is null || _nv12Buffer is null) return null;

        ConvertBgraToNv12(bgra, srcWidth, srcHeight, _nv12Buffer, _width, _height);
        return EncodeNv12FrameInternal();
    }

    private byte[]? EncodeNv12FrameInternal()
    {
        if (_encoder is null || _nv12Buffer is null) return null;

        byte[]? latestOutput = null;
        if (_isAsyncMft && _eventGen is not null)
        {
            // Drain pending async MFT events with a bounded timeout so an incompatible driver MFT can never hang
            int polls = 0;
            while (_pendingInputTokens == 0 && polls < 100)
            {
                try
                {
                    using var ev = _eventGen.GetEvent(1); // MF_EVENT_FLAG_NO_WAIT
                    if (ev.EventType == MediaEventTypes.TransformNeedInput)
                    {
                        _pendingInputTokens++;
                    }
                    else if (ev.EventType == MediaEventTypes.TransformHaveOutput)
                    {
                        latestOutput = DrainOneOutputSample() ?? latestOutput;
                    }
                }
                catch
                {
                    Thread.Sleep(1);
                    polls++;
                }
            }
            if (_pendingInputTokens == 0)
                throw new TimeoutException("Async MFT did not request input within 100ms.");
            _pendingInputTokens--;
        }

        using var inSample = MFCreateSample();
        using var inBuffer = MFCreateMemoryBuffer(_nv12Buffer.Length);
        inBuffer.Lock(out IntPtr ptr, out _, out _);
        try
        {
            unsafe
            {
                fixed (byte* srcPtr = _nv12Buffer)
                {
                    Buffer.MemoryCopy(srcPtr, (void*)ptr, _nv12Buffer.Length, _nv12Buffer.Length);
                }
            }
            inBuffer.CurrentLength = _nv12Buffer.Length;
        }
        finally
        {
            inBuffer.Unlock();
        }

        long durationHns = 10_000_000L / _fps;
        inSample.AddBuffer(inBuffer);
        inSample.SampleTime = _frameIndex * durationHns;
        inSample.SampleDuration = durationHns;
        _frameIndex++;

        _encoder.ProcessInput(0, inSample, 0);

        if (_isAsyncMft && _eventGen is not null)
        {
            // Poll non-blocking for any output ready right now
            while (true)
            {
                try
                {
                    using var ev = _eventGen.GetEvent(1); // MF_EVENT_FLAG_NO_WAIT
                    if (ev.EventType == MediaEventTypes.TransformNeedInput)
                        _pendingInputTokens++;
                    else if (ev.EventType == MediaEventTypes.TransformHaveOutput)
                        latestOutput = DrainOneOutputSample() ?? latestOutput;
                }
                catch
                {
                    break;
                }
            }
            return latestOutput;
        }

        return DrainOneOutputSample();
    }

    private byte[]? DrainOneOutputSample()
    {
        if (_encoder is null) return null;
        var outStreamInfo = _encoder.GetOutputStreamInfo(0);
        using var outSample = MFCreateSample();
        using var outBuffer = MFCreateMemoryBuffer(Math.Max((int)outStreamInfo.Size, 512 * 1024));
        outSample.AddBuffer(outBuffer);

        var outputBuffer = new OutputDataBuffer
        {
            StreamID = 0,
            Sample = outSample
        };

        var hr = _encoder.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);
        if (hr.Failure)
            return null;

        using var encodedBuf = outSample.ConvertToContiguousBuffer();
        encodedBuf.Lock(out IntPtr outPtr, out _, out int curLen);
        try
        {
            if (curLen <= 0) return null;
            var result = new byte[curLen];
            Marshal.Copy(outPtr, result, 0, curLen);
            return result;
        }
        finally
        {
            encodedBuf.Unlock();
        }
    }

    /// <summary>
    /// Parallel unsafe BT.601 BGRA -> NV12 conversion with zero-allocation resolution scaling into pre-allocated NV12 buffer.
    /// Processes 2 rows at a time across CPU cores for ~6x higher throughput at 1080p/60fps.
    /// </summary>
    public static void ConvertBgraToNv12(
        ReadOnlySpan<byte> bgra,
        int srcW,
        int srcH,
        byte[] nv12,
        int dstW,
        int dstH)
    {
        if (srcW <= 0 || srcH <= 0 || dstW <= 1 || dstH <= 1) return;
        int srcRequired = srcW * srcH * 4;
        if (bgra.Length < srcRequired || nv12.Length < dstW * dstH * 3 / 2) return;

        // Pin managed byte[] and copy from span pointer safely for Parallel.For execution
        int yPlaneSize = dstW * dstH;
        int pairRows = dstH >> 1;
        int pairCols = dstW >> 1;
        bool sameSize = srcW == dstW && srcH == dstH;

        unsafe
        {
            fixed (byte* srcBase = bgra)
            fixed (byte* dstBase = nv12)
            {
                nint srcAddr = (nint)srcBase;
                nint dstAddr = (nint)dstBase;

                Parallel.For(0, pairRows, pairY =>
                {
                    byte* sBase = (byte*)srcAddr;
                    byte* dBase = (byte*)dstAddr;

                    int dy0 = pairY << 1;
                    int dy1 = dy0 + 1;
                    int sy0 = sameSize ? dy0 : (int)((long)dy0 * srcH / dstH);
                    int sy1 = sameSize ? dy1 : (int)((long)dy1 * srcH / dstH);

                    byte* srcRow0 = sBase + (nint)sy0 * srcW * 4;
                    byte* srcRow1 = sBase + (nint)sy1 * srcW * 4;
                    byte* yRow0 = dBase + (nint)dy0 * dstW;
                    byte* yRow1 = dBase + (nint)dy1 * dstW;
                    byte* uvRow = dBase + yPlaneSize + (nint)pairY * dstW;

                    if (sameSize)
                    {
                        for (int x = 0; x < dstW; x += 2)
                        {
                            byte* p00 = srcRow0 + (x << 2);
                            byte* p01 = p00 + 4;
                            byte* p10 = srcRow1 + (x << 2);
                            byte* p11 = p10 + 4;

                            int b00 = p00[0], g00 = p00[1], r00 = p00[2];
                            int b01 = p01[0], g01 = p01[1], r01 = p01[2];
                            int b10 = p10[0], g10 = p10[1], r10 = p10[2];
                            int b11 = p11[0], g11 = p11[1], r11 = p11[2];

                            yRow0[x]     = (byte)Math.Clamp(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16, 0, 255);
                            yRow0[x + 1] = (byte)Math.Clamp(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16, 0, 255);
                            yRow1[x]     = (byte)Math.Clamp(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16, 0, 255);
                            yRow1[x + 1] = (byte)Math.Clamp(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16, 0, 255);

                            int avgB = (b00 + b01 + b10 + b11 + 2) >> 2;
                            int avgG = (g00 + g01 + g10 + g11 + 2) >> 2;
                            int avgR = (r00 + r01 + r10 + r11 + 2) >> 2;

                            uvRow[x]     = (byte)Math.Clamp(((-38 * avgR - 74 * avgG + 112 * avgB + 128) >> 8) + 128, 0, 255);
                            uvRow[x + 1] = (byte)Math.Clamp(((112 * avgR - 94 * avgG - 18 * avgB + 128) >> 8) + 128, 0, 255);
                        }
                    }
                    else
                    {
                        for (int pairX = 0; pairX < pairCols; pairX++)
                        {
                            int dx0 = pairX << 1;
                            int dx1 = dx0 + 1;
                            int sx0 = (int)((long)dx0 * srcW / dstW);
                            int sx1 = (int)((long)dx1 * srcW / dstW);

                            byte* p00 = srcRow0 + (sx0 << 2);
                            byte* p01 = srcRow0 + (sx1 << 2);
                            byte* p10 = srcRow1 + (sx0 << 2);
                            byte* p11 = srcRow1 + (sx1 << 2);

                            int b00 = p00[0], g00 = p00[1], r00 = p00[2];
                            int b01 = p01[0], g01 = p01[1], r01 = p01[2];
                            int b10 = p10[0], g10 = p10[1], r10 = p10[2];
                            int b11 = p11[0], g11 = p11[1], r11 = p11[2];

                            yRow0[dx0] = (byte)Math.Clamp(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16, 0, 255);
                            yRow0[dx1] = (byte)Math.Clamp(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16, 0, 255);
                            yRow1[dx0] = (byte)Math.Clamp(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16, 0, 255);
                            yRow1[dx1] = (byte)Math.Clamp(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16, 0, 255);

                            int avgB = (b00 + b01 + b10 + b11 + 2) >> 2;
                            int avgG = (g00 + g01 + g10 + g11 + 2) >> 2;
                            int avgR = (r00 + r01 + r10 + r11 + 2) >> 2;

                            uvRow[dx0] = (byte)Math.Clamp(((-38 * avgR - 74 * avgG + 112 * avgB + 128) >> 8) + 128, 0, 255);
                            uvRow[dx1] = (byte)Math.Clamp(((112 * avgR - 94 * avgG - 18 * avgB + 128) >> 8) + 128, 0, 255);
                        }
                    }
                });
            }
        }
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    public void Dispose()
    {
        try
        {
            _encoder?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
        }
        catch { }
        _eventGen?.Dispose();
        _eventGen = null;
        _isAsyncMft = false;
        _encoder?.Dispose();
        _encoder = null;
        _nv12Buffer = null;
        if (_mfStarted)
        {
            try { MFShutdown(); } catch { }
            _mfStarted = false;
        }
    }
}
