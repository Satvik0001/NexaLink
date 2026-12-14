using Concentus.Enums;
using Concentus.Structs;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace NexaLink.NativeMedia;

/// <summary>
/// Captures Windows system playback audio via WASAPI Loopback and encodes to 48kHz stereo Opus (20ms frames).
/// Never captures microphone audio.
/// </summary>
public sealed class WasapiAudioCapturer : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int FrameSamplesPerChannel = 960; // 20ms at 48kHz

    private WasapiLoopbackCapture? _capture;
    private OpusEncoder? _opusEncoder;
    private readonly short[] _pcmFrame = new short[FrameSamplesPerChannel * Channels];
    private readonly byte[] _opusOut = new byte[4000];
    private int _pcmFillIndex;
    private readonly object _lock = new();

    public bool IsMuted { get; set; }
    public event Action<byte[], int>? OnOpusFrameEncoded;

    public bool Start(int bitrateBps = 64000)
    {
        Stop();
        try
        {
            _opusEncoder = new OpusEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
            _opusEncoder.Bitrate = Math.Clamp(bitrateBps, 16000, 128000);

            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();
            return true;
        }
        catch
        {
            Stop();
            return false;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (IsMuted || e.BytesRecorded == 0 || _capture is null || _opusEncoder is null)
            return;

        var format = _capture.WaveFormat;
        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample != 4 && bytesPerSample != 2) return;

        int srcChannels = format.Channels;
        int frameBytes = bytesPerSample * srcChannels;
        int sampleCount = e.BytesRecorded / frameBytes;

        lock (_lock)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                int offset = i * frameBytes;
                short left, right;

                if (format.Encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample == 4)
                {
                    float fl = BitConverter.ToSingle(e.Buffer, offset);
                    float fr = srcChannels > 1 ? BitConverter.ToSingle(e.Buffer, offset + 4) : fl;
                    left = (short)Math.Clamp(fl * 32767f, -32768f, 32767f);
                    right = (short)Math.Clamp(fr * 32767f, -32768f, 32767f);
                }
                else if (bytesPerSample == 2)
                {
                    left = BitConverter.ToInt16(e.Buffer, offset);
                    right = srcChannels > 1 ? BitConverter.ToInt16(e.Buffer, offset + 2) : left;
                }
                else
                {
                    continue;
                }

                _pcmFrame[_pcmFillIndex++] = left;
                _pcmFrame[_pcmFillIndex++] = right;

                if (_pcmFillIndex >= _pcmFrame.Length)
                {
                    _pcmFillIndex = 0;
                    int encodedLen = _opusEncoder.Encode(_pcmFrame.AsSpan(), FrameSamplesPerChannel, _opusOut.AsSpan(), _opusOut.Length);
                    if (encodedLen > 0)
                    {
                        var copy = new byte[encodedLen];
                        Buffer.BlockCopy(_opusOut, 0, copy, 0, encodedLen);
                        OnOpusFrameEncoded?.Invoke(copy, FrameSamplesPerChannel);
                    }
                }
            }
        }
    }

    public void Stop()
    {
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
            _capture = null;
        }
        _opusEncoder = null;
        _pcmFillIndex = 0;
    }

    public void Dispose() => Stop();
}
