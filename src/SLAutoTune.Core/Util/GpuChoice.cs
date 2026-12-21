using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Which GPU the game runs on, on a PC with more than one (a laptop's integrated and dedicated GPU, or a desktop CPU's
/// graphics next to a graphics card): Windows picks one per program, and a game on the integrated GPU is several times
/// slower. Windows' per-program setting (Settings, Display, Graphics: "High performance") makes it the fast one.
/// </summary>
public static class GpuChoice
{
    /// <summary>The registry key of Windows' per-program GPU setting (one string value per program path).</summary>
    public const string PreferencesKey = @"Software\Microsoft\DirectX\UserGpuPreferences";

    /// <summary>The value data for "High performance".</summary>
    public const string HighPerformance = "GpuPreference=2;";

    /// <summary>True when a program's setting data asks for the high-performance GPU.</summary>
    public static bool IsHighPerformance(string? data) =>
        data != null && data.Split(';').Any(p => p.Trim().Equals("GpuPreference=2", StringComparison.OrdinalIgnoreCase));

    /// <summary>The setting's data with "High performance" chosen, other settings in it (such as SwapEffectUpgradeEnable) kept.</summary>
    public static string WithHighPerformance(string? data)
    {
        var parts = (data ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                                .Select(p => p.Trim())
                                .Where(p => p.Length > 0 && !p.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase))
                                .ToList();
        parts.Insert(0, "GpuPreference=2");
        return string.Join(";", parts) + ";";
    }

    /// <summary>A GPU name without the marks vendors add, for comparing Unity's name with Windows' ("Intel(R) UHD Graphics" = "Intel UHD Graphics").</summary>
    public static string Norm(string name) => new string(name.Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    public static bool Same(string a, string b)
    {
        string x = Norm(a), y = Norm(b);
        return x.Length > 0 && y.Length > 0 && (x == y || x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal));
    }

    /// <summary>
    /// When the game rendered on another GPU than the fastest one of a PC with several: "SCP:SL ran on Intel UHD Graphics
    /// 620, not on NVIDIA GeForce MX150". Null when there is one GPU, the renderer is unknown or is the fastest GPU.
    /// </summary>
    public static string? OtherGpuUsed(SystemProfile p, string renderer)
    {
        if (renderer.Length == 0 || p.Gpus.Count < 2 || p.Gpu.Name.Length == 0) return null;
        if (Same(renderer, p.Gpu.Name)) return null;
        // Only a GPU of this PC (a remote session's or a virtual display adapter's renderer is something else).
        if (!p.Gpus.Any(g => Same(renderer, g.Name))) return null;
        return $"SCP:SL ran on {renderer}, not on {p.Gpu.Name}";
    }
}
