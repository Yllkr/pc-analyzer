using System.Runtime.InteropServices;

namespace PCAnalyzer.Services;

/// <summary>
/// A small wrapper over the Windows performance-counter (PDH) API. Wildcard counters return
/// one value per instance; a counter Windows does not have is simply skipped.
/// </summary>
public sealed class PdhQuery : IDisposable
{
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhFormatNoCap100 = 0x00008000;
    private readonly IntPtr _query;
    private readonly IntPtr?[] _counters;

    private PdhQuery(IntPtr query, IntPtr?[] counters)
    {
        _query = query;
        _counters = counters;
    }

    public static PdhQuery? TryOpen(IReadOnlyList<string> paths)
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) != 0)
            {
                return null;
            }

            var counters = new IntPtr?[paths.Count];
            for (int index = 0; index < paths.Count; index++)
            {
                counters[index] = PdhAddEnglishCounterW(query, paths[index], IntPtr.Zero, out IntPtr counter) == 0 ? counter : null;
            }

            // Rate counters need a first sample before they can report a value.
            PdhCollectQueryData(query);
            return new PdhQuery(query, counters);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public bool Collect() => PdhCollectQueryData(_query) == 0;

    public bool Has(int counterIndex) => _counters[counterIndex] is not null;

    /// <summary>Values of the last collection for one counter, by instance name.</summary>
    public IReadOnlyList<(string Instance, double Value)> Read(int counterIndex)
    {
        if (_counters[counterIndex] is not { } counter)
        {
            return [];
        }

        uint size = 0, count = 0;
        uint format = PdhFormatDouble | PdhFormatNoCap100;
        if (PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, IntPtr.Zero) != PdhMoreData || size == 0)
        {
            return [];
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, buffer) != 0)
            {
                return [];
            }

            int itemSize = Marshal.SizeOf<FormattedItem>();
            var values = new List<(string, double)>((int)count);
            for (int index = 0; index < count; index++)
            {
                FormattedItem item = Marshal.PtrToStructure<FormattedItem>(buffer + index * itemSize);
                if (item.CStatus is 0 or 1 && double.IsFinite(item.DoubleValue))
                {
                    values.Add((Marshal.PtrToStringUni(item.Name) ?? string.Empty, item.DoubleValue));
                }
            }

            return values;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose() => PdhCloseQuery(_query);

    [StructLayout(LayoutKind.Sequential)]
    private struct FormattedItem
    {
        public IntPtr Name;
        public uint CStatus;
        public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
