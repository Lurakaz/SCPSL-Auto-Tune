namespace SLAutoTune.Core.Util;

/// <summary>
/// Reads the "GPU Engine" performance counter instances of one process: names like
/// "pid_1234_luid_0x00000000_0x0000D1F8_phys_0_eng_0_engtype_3D", one per engine the process used.
/// </summary>
public static class GpuEngines
{
    /// <summary>
    /// How busy the process kept the GPU (percent): the busiest of its graphics and compute engines, the engines of one
    /// type on one adapter added up, as Task Manager does. Graphics engines are "3D" and, with hardware-accelerated GPU
    /// scheduling on recent NVIDIA GPUs, "Graphics_1" and the like (DirectX 12 and Vulkan work goes there while "3D"
    /// reads 0%). Copy, video and other engines are left out. Null when the process has none of them.
    /// </summary>
    public static double? BusyPct(IEnumerable<(string Name, double Value)> instances, int pid)
    {
        string prefix = $"pid_{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}_";
        var groups = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in instances)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int at = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            string type = name[(at + "_engtype_".Length)..];
            if (!IsGraphicsOrCompute(type)) continue;
            // The adapter: "luid_0x..._0x..." up to "_phys_" (or the engine index when there is no "_phys_").
            int luid = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            int phys = name.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase);
            int eng = name.IndexOf("_eng_", StringComparison.OrdinalIgnoreCase);
            int end = phys > luid ? phys : eng > luid ? eng : at;
            string adapter = luid >= 0 && end > luid ? name[luid..end] : "";
            string key = adapter + "|" + type;
            groups[key] = groups.GetValueOrDefault(key) + Math.Max(0, value);
        }
        return groups.Count == 0 ? null : Math.Min(100.0, groups.Values.Max());
    }

    /// <summary>"3D", "High Priority 3D", "Graphics_1", "Compute_0", "High Priority Compute"; not "Copy", "VideoDecode", "Cuda".</summary>
    public static bool IsGraphicsOrCompute(string engineType)
        => engineType.Contains("3D", StringComparison.OrdinalIgnoreCase) ||
           engineType.StartsWith("Graphics", StringComparison.OrdinalIgnoreCase) ||
           engineType.Contains("Compute", StringComparison.OrdinalIgnoreCase);
}
