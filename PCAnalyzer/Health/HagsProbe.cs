using System.Runtime.InteropServices;

namespace PCAnalyzer.Health;

public sealed record HagsCapability(bool Supported, bool Enabled, bool EnabledByDefault);

/// <summary>
/// Asks the graphics kernel whether any display adapter supports hardware-accelerated GPU
/// scheduling (the same WDDM 2.7 query Windows Settings uses). Returns null when the query
/// itself is unavailable, so callers report "Unsupported" instead of guessing.
/// </summary>
public static class HagsProbe
{
    private const int KmtqaitypeWddm27Caps = 70;

    public static HagsCapability? Query()
    {
        try
        {
            var enumeration = new EnumAdapters2();
            if (D3DKMTEnumAdapters2(ref enumeration) != 0 || enumeration.NumAdapters == 0)
            {
                return null;
            }

            int size = Marshal.SizeOf<AdapterInfo>();
            IntPtr buffer = Marshal.AllocHGlobal(size * (int)enumeration.NumAdapters);
            try
            {
                enumeration.Adapters = buffer;
                if (D3DKMTEnumAdapters2(ref enumeration) != 0)
                {
                    return null;
                }

                bool supported = false, enabled = false, byDefault = false, answered = false;
                for (int index = 0; index < enumeration.NumAdapters; index++)
                {
                    AdapterInfo adapter = Marshal.PtrToStructure<AdapterInfo>(buffer + index * size);
                    uint caps = 0;
                    IntPtr capsBuffer = Marshal.AllocHGlobal(sizeof(uint));
                    try
                    {
                        var query = new QueryAdapterInfo
                        {
                            Adapter = adapter.Adapter,
                            Type = KmtqaitypeWddm27Caps,
                            PrivateDriverData = capsBuffer,
                            PrivateDriverDataSize = sizeof(uint)
                        };
                        if (D3DKMTQueryAdapterInfo(ref query) == 0)
                        {
                            caps = (uint)Marshal.ReadInt32(capsBuffer);
                            answered = true;
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(capsBuffer);
                        var close = new CloseAdapter { Adapter = adapter.Adapter };
                        D3DKMTCloseAdapter(ref close);
                    }

                    supported |= (caps & 0x1) != 0;
                    enabled |= (caps & 0x2) != 0;
                    byDefault |= (caps & 0x4) != 0;
                }

                return answered ? new HagsCapability(supported, enabled, byDefault) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterInfo
    {
        public uint Adapter;
        public uint LuidLow;
        public int LuidHigh;
        public uint NumOfSources;
        public int PrecisePresentRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumAdapters2
    {
        public uint NumAdapters;
        public IntPtr Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint Adapter;
        public int Type;
        public IntPtr PrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapter
    {
        public uint Adapter;
    }

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters2(ref EnumAdapters2 enumeration);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo query);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref CloseAdapter close);
}
