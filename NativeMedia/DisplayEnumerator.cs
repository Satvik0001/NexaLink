using Vortice.DXGI;
using static Vortice.DXGI.DXGI;

namespace NexaLink.NativeMedia;

public sealed record DisplayInfo(
    int Index,
    int AdapterIndex,
    int OutputIndex,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height);

/// <summary>
/// Enumerates physical monitors attached to DXGI adapters for multi-monitor selection and coordinate mapping.
/// </summary>
public static class DisplayEnumerator
{
    public static IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var displays = new List<DisplayInfo>();
        using var factory = CreateDXGIFactory1<IDXGIFactory1>();

        int globalIndex = 0;
        for (uint adapterIdx = 0; factory.EnumAdapters1(adapterIdx, out var adapter).Success; adapterIdx++)
        {
            using (adapter)
            {
                for (uint outputIdx = 0; adapter.EnumOutputs(outputIdx, out var output).Success; outputIdx++)
                {
                    using (output)
                    {
                        var desc = output.Description;
                        if (!desc.AttachedToDesktop)
                            continue;

                        var bounds = desc.DesktopCoordinates;
                        int w = bounds.Right - bounds.Left;
                        int h = bounds.Bottom - bounds.Top;
                        if (w <= 0 || h <= 0)
                            continue;

                        displays.Add(new DisplayInfo(
                            globalIndex++,
                            (int)adapterIdx,
                            (int)outputIdx,
                            desc.DeviceName,
                            bounds.Left,
                            bounds.Top,
                            w,
                            h));
                    }
                }
            }
        }

        return displays;
    }
}
