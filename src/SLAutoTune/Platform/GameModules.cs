using System.ComponentModel;
using System.Diagnostics;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Platform;

/// <summary>
/// The overlay, capture and clip-recording hooks loaded into the running game, read from its module list (the DLLs it
/// has loaded). Player.log lists the modules only when the game crashes; a game that froze says nothing, so the tool
/// looks for itself.
/// </summary>
public static class GameModules
{
    /// <summary>"OBS Studio (game capture)", ... for the hook DLLs loaded into process <paramref name="pid"/>; empty when none or unknown.</summary>
    public static List<string> Hooks(int pid)
    {
        if (pid <= 0) return new List<string>();
        try
        {
            using var p = Process.GetProcessById(pid);
            var names = new List<string>();
            foreach (ProcessModule m in p.Modules)
            {
                names.Add(m.ModuleName);
                m.Dispose();
            }
            return PlayerLogParser.HookProgramsOfModules(names);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // Gone, still starting (its module list is not readable yet), or not ours to read.
            return new List<string>();
        }
    }

    /// <summary><paramref name="a"/> with the entries of <paramref name="b"/> it does not have, or null when both are empty.</summary>
    public static List<string>? Union(List<string>? a, IEnumerable<string>? b)
    {
        var list = new List<string>(a ?? new List<string>());
        foreach (var x in b ?? Array.Empty<string>())
            if (!list.Contains(x)) list.Add(x);
        return list.Count == 0 ? null : list;
    }
}
