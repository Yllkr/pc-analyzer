using System.Runtime.InteropServices;

namespace PCAnalyzer.Services;

/// <summary>Reads the selected process's dedicated GPU memory from Windows GPU counters.</summary>
public sealed class GpuMemoryProbe
{
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatLargeNoScale = 0x00000400 | 0x00001000;
    private const uint ValidData = 0;
    private const uint NewData = 1;
    private const uint MaximumBufferBytes = 8 * 1024 * 1024;

    public long? ReadProcessDedicatedBytes(int processId)
    {
        if (processId <= 0 || !OperatingSystem.IsWindows())
        {
            return null;
        }

        if (PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) != 0)
        {
            return null;
        }

        try
        {
            if (PdhAddEnglishCounterW(
                    query,
                    @"\GPU Process Memory(*)\Dedicated Usage",
                    IntPtr.Zero,
                    out IntPtr counter) != 0
                || PdhCollectQueryData(query) != 0)
            {
                return null;
            }

            uint bufferSize = 0;
            uint itemCount = 0;
            uint status = PdhGetFormattedCounterArrayW(
                counter, PdhFormatLargeNoScale, ref bufferSize, ref itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufferSize == 0 || bufferSize > MaximumBufferBytes)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal(checked((int)bufferSize));
            try
            {
                status = PdhGetFormattedCounterArrayW(
                    counter, PdhFormatLargeNoScale, ref bufferSize, ref itemCount, buffer);
                if (status != 0)
                {
                    return null;
                }

                string prefix = $"pid_{processId}_";
                int itemSize = Marshal.SizeOf<FormattedCounterItem>();
                long totalBytes = 0;
                bool found = false;
                for (int index = 0; index < itemCount; index++)
                {
                    IntPtr itemPointer = IntPtr.Add(buffer, checked(index * itemSize));
                    FormattedCounterItem item = Marshal.PtrToStructure<FormattedCounterItem>(itemPointer);
                    string? instanceName = Marshal.PtrToStringUni(item.Name);
                    if (instanceName is null
                        || !instanceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        || item.Value.Status is not (ValidData or NewData)
                        || item.Value.LargeValue < 0)
                    {
                        continue;
                    }

                    found = true;
                    totalBytes = checked(totalBytes + item.Value.LargeValue);
                }

                return found ? totalBytes : null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            PdhCloseQuery(query);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FormattedCounterItem
    {
        public IntPtr Name;
        public FormattedCounterValue Value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FormattedCounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public long LargeValue;
    }

    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(
        IntPtr query, string counterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhCloseQuery(IntPtr query);
}
