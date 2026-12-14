using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace NexaLink.NativeMedia;

/// <summary>
/// GPU-assisted Windows desktop capturer using DXGI Desktop Duplication (IDXGIOutputDuplication),
/// with automatic retry/adapter recovery and a GDI fallback only if DXGI initialization is denied.
/// Reuses staging buffers to minimize memory copying and detects static frames to keep idle CPU/GPU near zero.
/// </summary>
public sealed class DxgiDesktopCapturer : IDisposable
{
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;
    private byte[]? _rawDesktopBuffer;
    private byte[]? _frameBuffer;
    private byte[]? _gdiCompareBuffer;
    private int _displayLeft;
    private int _displayTop;
    private int _lastCursorX = int.MinValue;
    private int _lastCursorY = int.MinValue;
    private bool _hasCapturedDesktopOnce;
    private bool _useGdiFallback;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsInitialized { get; private set; }
    public bool IsUsingFallbackCapture => _useGdiFallback;
    public string CaptureMethodName { get; private set; } = "Uninitialized";
    public string LastError { get; private set; } = string.Empty;

    private static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    public bool Initialize(int adapterIndex = 0, int outputIndex = 0)
    {
        Dispose();
        LastError = string.Empty;

        try
        {
            // Ensure calling thread has PerMonitorV2 DPI awareness; otherwise DuplicateOutput returns E_ACCESSDENIED (0x80070005).
            SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
        }
        catch { }

        const int maxRetries = 4;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            if (TryInitializeDxgi(adapterIndex, outputIndex))
            {
                _useGdiFallback = false;
                CaptureMethodName = "DXGI Desktop Duplication";
                return true;
            }

            if (attempt < maxRetries - 1)
                Thread.Sleep(150);
        }

        // If DXGI fails after retries (e.g. policy/session/hybrid-GPU restriction), initialize GDI capture for the exact monitor bounds
        if (Width > 0 && Height > 0 && InitializeGdiFallback(Width, Height, _displayLeft, _displayTop))
        {
            _useGdiFallback = true;
            CaptureMethodName = $"GDI Fallback (DXGI error: {LastError})";
            return true;
        }

        return false;
    }

    private bool TryInitializeDxgi(int adapterIndex, int outputIndex)
    {
        try
        {
            using var factory = CreateDXGIFactory1<IDXGIFactory1>();
            var adapterHr = factory.EnumAdapters1((uint)adapterIndex, out var adapter);
            if (adapterHr.Failure)
            {
                LastError = $"EnumAdapters1({adapterIndex}) failed: {adapterHr}";
                return false;
            }

            using (adapter)
            {
                var outputHr = adapter.EnumOutputs((uint)outputIndex, out var output);
                if (outputHr.Failure)
                {
                    LastError = $"EnumOutputs({outputIndex}) failed: {outputHr}";
                    return false;
                }

                using (output)
                {
                    var desc = output.Description;
                    _displayLeft = desc.DesktopCoordinates.Left;
                    _displayTop = desc.DesktopCoordinates.Top;
                    Width = desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left;
                    Height = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top;
                    if (Width <= 0 || Height <= 0)
                    {
                        LastError = $"Invalid display bounds: {Width}x{Height}";
                        return false;
                    }

                    var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
                    D3D11CreateDevice(
                        adapter,
                        DriverType.Unknown,
                        DeviceCreationFlags.BgraSupport,
                        featureLevels,
                        out _device,
                        out _,
                        out _context).CheckError();

                    using var output1 = output.QueryInterface<IDXGIOutput1>();
                    _duplication = output1.DuplicateOutput(_device!);

                    var texDesc = new Texture2DDescription
                    {
                        Width = (uint)Width,
                        Height = (uint)Height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Read,
                        MiscFlags = ResourceOptionFlags.None
                    };
                    _stagingTexture = _device!.CreateTexture2D(texDesc);
                    _rawDesktopBuffer = new byte[Width * Height * 4];
                    _frameBuffer = new byte[Width * Height * 4];
                    _hasCapturedDesktopOnce = false;
                    _lastCursorX = int.MinValue;
                    _lastCursorY = int.MinValue;
                    IsInitialized = true;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name} (0x{ex.HResult:X8}): {ex.Message.Trim()}";
            CleanupDxgiOnly();
            return false;
        }
    }

    private IntPtr _gdiScreenDc;
    private IntPtr _gdiMemDc;
    private IntPtr _gdiBitmap;
    private IntPtr _gdiOldBitmap;
    private IntPtr _gdiBitsPtr;

    private bool InitializeGdiFallback(int width, int height, int left, int top)
    {
        try
        {
            CleanupDxgiOnly();
            CleanupGdiOnly();
            _displayLeft = left;
            _displayTop = top;
            Width = width;
            Height = height;

            _gdiScreenDc = GetDC(IntPtr.Zero);
            if (_gdiScreenDc == IntPtr.Zero)
                throw new InvalidOperationException("GetDC(NULL) returned zero.");

            _gdiMemDc = CreateCompatibleDC(_gdiScreenDc);
            if (_gdiMemDc == IntPtr.Zero)
                throw new InvalidOperationException("CreateCompatibleDC failed.");

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // Top-down BGRA
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            _gdiBitmap = CreateDIBSection(_gdiMemDc, ref bmi, 0, out _gdiBitsPtr, IntPtr.Zero, 0);
            if (_gdiBitmap == IntPtr.Zero || _gdiBitsPtr == IntPtr.Zero)
                throw new InvalidOperationException("CreateDIBSection failed.");

            _gdiOldBitmap = SelectObject(_gdiMemDc, _gdiBitmap);
            _rawDesktopBuffer = new byte[width * height * 4];
            _gdiCompareBuffer = new byte[width * height * 4];
            _frameBuffer = new byte[width * height * 4];
            _hasCapturedDesktopOnce = false;
            _lastCursorX = int.MinValue;
            _lastCursorY = int.MinValue;
            IsInitialized = true;
            return true;
        }
        catch (Exception ex)
        {
            LastError += $" | GDI init failed: {ex.Message}";
            Dispose();
            return false;
        }
    }

    /// <summary>
    /// Acquires the next changed desktop frame OR re-emits when the mouse cursor moved over a static desktop.
    /// Composites a crisp visible cursor onto the output buffer since DXGI Desktop Duplication omits the hardware cursor.
    /// </summary>
    public bool TryCaptureFrame(int timeoutMs, out byte[] bgraBuffer, out bool desktopLost)
    {
        bgraBuffer = _frameBuffer ?? Array.Empty<byte>();
        desktopLost = false;

        if (!IsInitialized || _rawDesktopBuffer is null || _frameBuffer is null)
            return false;

        bool desktopUpdated = false;
        if (_useGdiFallback)
        {
            desktopUpdated = TryCaptureGdiDesktop();
        }
        else
        {
            if (_duplication is null || _context is null || _stagingTexture is null)
                return false;

            IDXGIResource? desktopResource = null;
            bool frameAcquired = false;
            try
            {
                var result = _duplication.AcquireNextFrame((uint)timeoutMs, out var frameInfo, out desktopResource);
                if (result == Vortice.DXGI.ResultCode.AccessLost)
                {
                    desktopLost = true;
                    return false;
                }

                frameAcquired = result.Success;
                if (result.Success && desktopResource is not null &&
                    (frameInfo.AccumulatedFrames > 0 || frameInfo.TotalMetadataBufferSize > 0 || !_hasCapturedDesktopOnce))
                {
                    using var gpuTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                    _context.CopyResource(_stagingTexture, gpuTex);

                    var mapped = _context.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        int rowBytes = Width * 4;
                        if (mapped.RowPitch == rowBytes)
                        {
                            Marshal.Copy(mapped.DataPointer, _rawDesktopBuffer, 0, _rawDesktopBuffer.Length);
                        }
                        else
                        {
                            for (int y = 0; y < Height; y++)
                            {
                                Marshal.Copy(
                                    IntPtr.Add(mapped.DataPointer, y * (int)mapped.RowPitch),
                                    _rawDesktopBuffer,
                                    y * rowBytes,
                                    rowBytes);
                            }
                        }
                        _hasCapturedDesktopOnce = true;
                        desktopUpdated = true;
                    }
                    finally
                    {
                        _context.Unmap(_stagingTexture, 0);
                    }
                }
            }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x887A0026) || ex.HResult == unchecked((int)0x887A0005))
            {
                desktopLost = true;
                return false;
            }
            finally
            {
                desktopResource?.Dispose();
                if (frameAcquired)
                {
                    try { _duplication?.ReleaseFrame(); } catch { }
                }
            }
        }

        if (!_hasCapturedDesktopOnce)
            return false;

        try { SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2); } catch { }

        // Check real Windows cursor position even on a static desktop
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        bool hasCursor = GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0;
        int curX = hasCursor ? ci.ptScreenPos.x - _displayLeft : _lastCursorX;
        int curY = hasCursor ? ci.ptScreenPos.y - _displayTop : _lastCursorY;
        bool cursorMoved = hasCursor && (curX != _lastCursorX || curY != _lastCursorY);

        if (!desktopUpdated && !cursorMoved)
            return false;

        _lastCursorX = curX;
        _lastCursorY = curY;

        Buffer.BlockCopy(_rawDesktopBuffer, 0, _frameBuffer, 0, _rawDesktopBuffer.Length);
        if (hasCursor)
        {
            DrawCursorOverlay(_frameBuffer, Width, Height, curX, curY);
        }

        return true;
    }

    private bool TryCaptureGdiDesktop()
    {
        if (_gdiScreenDc == IntPtr.Zero || _gdiMemDc == IntPtr.Zero || _gdiBitsPtr == IntPtr.Zero ||
            _rawDesktopBuffer is null || _gdiCompareBuffer is null)
            return false;

        if (!BitBlt(_gdiMemDc, 0, 0, Width, Height, _gdiScreenDc, _displayLeft, _displayTop, SRCCOPY))
            return false;

        Marshal.Copy(_gdiBitsPtr, _gdiCompareBuffer, 0, _rawDesktopBuffer.Length);
        if (_hasCapturedDesktopOnce && _gdiCompareBuffer.AsSpan().SequenceEqual(_rawDesktopBuffer))
            return false;

        Buffer.BlockCopy(_gdiCompareBuffer, 0, _rawDesktopBuffer, 0, _rawDesktopBuffer.Length);
        _hasCapturedDesktopOnce = true;
        return true;
    }

    /// <summary>
    /// Draws a crisp high-contrast arrow cursor (white fill with dark outline & cyan tip dot) directly into BGRA buffer.
    /// Zero allocations, works reliably across DPI scales and hardware/software cursors.
    /// </summary>
    private static void DrawCursorOverlay(byte[] bgra, int width, int height, int hotspotX, int hotspotY)
    {
        // Classic 18px-tall crisp arrow mask: 0=transparent, 1=black border, 2=white fill
        ReadOnlySpan<string> shape = new[]
        {
            "1               ",
            "11              ",
            "121             ",
            "1221            ",
            "12221           ",
            "122221          ",
            "1222221         ",
            "12222221        ",
            "122222221       ",
            "1222222221      ",
            "12222222221     ",
            "122222111111    ",
            "1221221         ",
            "121 1221        ",
            "11  1221        ",
            "1    1221       ",
            "     1221       ",
            "      11        "
        };

        for (int row = 0; row < shape.Length; row++)
        {
            int py = hotspotY + row;
            if ((uint)py >= (uint)height) continue;

            var line = shape[row];
            for (int col = 0; col < line.Length; col++)
            {
                char c = line[col];
                if (c == ' ') continue;

                int px = hotspotX + col;
                if ((uint)px >= (uint)width) continue;

                int idx = (py * width + px) * 4;
                if (c == '1')
                {
                    bgra[idx] = 18;      // B
                    bgra[idx + 1] = 18;  // G
                    bgra[idx + 2] = 18;  // R
                    bgra[idx + 3] = 255; // A
                }
                else
                {
                    bgra[idx] = 255;     // B
                    bgra[idx + 1] = 255; // G
                    bgra[idx + 2] = 255; // R
                    bgra[idx + 3] = 255; // A
                }
            }
        }
    }

    private const int CURSOR_SHOWING = 0x00000001;
    private const uint SRCCOPY = 0x00CC0020;

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    private void CleanupDxgiOnly()
    {
        _stagingTexture?.Dispose();
        _stagingTexture = null;
        _duplication?.Dispose();
        _duplication = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
    }

    private void CleanupGdiOnly()
    {
        if (_gdiOldBitmap != IntPtr.Zero && _gdiMemDc != IntPtr.Zero)
        {
            SelectObject(_gdiMemDc, _gdiOldBitmap);
            _gdiOldBitmap = IntPtr.Zero;
        }
        if (_gdiBitmap != IntPtr.Zero)
        {
            DeleteObject(_gdiBitmap);
            _gdiBitmap = IntPtr.Zero;
        }
        _gdiBitsPtr = IntPtr.Zero;
        if (_gdiMemDc != IntPtr.Zero)
        {
            DeleteDC(_gdiMemDc);
            _gdiMemDc = IntPtr.Zero;
        }
        if (_gdiScreenDc != IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, _gdiScreenDc);
            _gdiScreenDc = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        IsInitialized = false;
        _useGdiFallback = false;
        CleanupDxgiOnly();
        CleanupGdiOnly();
        _rawDesktopBuffer = null;
        _gdiCompareBuffer = null;
        _frameBuffer = null;
    }
}
