using System.Runtime.InteropServices;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Platform;

/// <summary>The main monitor's current mode and the highest refresh rate it offers at that resolution. Reads only.</summary>
public static unsafe class Display
{
    // DEVMODEW: 220 bytes; dmSize at 68, dmPelsWidth 172, dmPelsHeight 176, dmDisplayFlags 180, dmDisplayFrequency 184.
    private const int ModeSize = 220, OffSize = 68, OffWidth = 172, OffHeight = 176, OffFlags = 180, OffFrequency = 184;
    private const int CurrentSettings = -1;
    private const uint Interlaced = 2;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int EnumDisplaySettingsW(string? deviceName, int modeNumber, byte* mode);

    /// <summary>Null when Windows does not say.</summary>
    public static MonitorInfo? Primary()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            byte* m = stackalloc byte[ModeSize];
            if (!Read(CurrentSettings, m)) return null;
            int width = *(int*)(m + OffWidth), height = *(int*)(m + OffHeight), hz = *(int*)(m + OffFrequency);
            // 0 and 1 mean "the monitor's default", which says nothing.
            if (width <= 0 || height <= 0 || hz <= 1) return null;
            int max = hz;
            for (int i = 0; i < 4096 && Read(i, m); i++)
                if (*(int*)(m + OffWidth) == width && *(int*)(m + OffHeight) == height && (*(uint*)(m + OffFlags) & Interlaced) == 0)
                    max = Math.Max(max, *(int*)(m + OffFrequency));
            return new MonitorInfo(width, height, hz, max);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool Read(int number, byte* mode)
    {
        new Span<byte>(mode, ModeSize).Clear();
        *(ushort*)(mode + OffSize) = ModeSize;
        return EnumDisplaySettingsW(null, number, mode) != 0;
    }
}
