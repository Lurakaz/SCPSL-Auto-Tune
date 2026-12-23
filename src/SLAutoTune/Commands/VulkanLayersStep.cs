using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.Platform;

namespace SLAutoTune.Commands;

/// <summary>
/// Capture layers and a Vulkan result. The benchmark starts the game without the layers OBS Studio, Overwolf and the like load
/// into every Vulkan game (<see cref="VulkanLayer.KeptOut"/>); Steam starts it with them, and on several users' PCs SCP:SL
/// crashed as it started, in a call that went through them. So before Vulkan is set for a game that ran on another API, this
/// offers to turn them off for the user's Windows account, with the variable each layer names for that. "restore" takes the
/// variables away again.
/// </summary>
public static class VulkanLayersStep
{
    /// <param name="current">The graphics API the game uses now: on Vulkan already, it runs with the layers as they are.</param>
    /// <param name="changes">Gets a line for the report when the layers are turned off.</param>
    /// <returns>False when the result should not be applied.</returns>
    public static bool BeforeApply(App app, GraphicsApi result, GraphicsApi? current, List<string> changes)
    {
        if (result != GraphicsApi.Vulkan || current == GraphicsApi.Vulkan) return true;
        var on = VulkanLayer.KeptOut(VulkanLayers.Implicit()).Where(l => !IsOff(l.Layer.DisableVar!)).ToList();
        if (on.Count == 0) return true;

        var ui = app.Ui;
        string who = PlayerLogParser.ProgramNames(on.Select(l => l.Program));
        bool one = on.Select(l => l.Program).Distinct().Count() == 1;
        ui.Warn($"{who} {(one ? "loads its" : "load their")} capture layer into every Vulkan game, also when {(one ? "it is" : "they are")} closed. On " +
                $"{PriorRules.Evidence.VulkanLayerCrashPcs} users' PCs SCP:SL crashed in a call that went through such a layer; the tune ran without {(one ? "it" : "them")}.");
        // An account-wide setting: only when someone is there to agree (or said yes to everything beforehand).
        bool canAsk = ui.AssumeYes || !Console.IsInputRedirected;
        if (canAsk && ui.AskYesNo($"Turn {(one ? "it" : "them")} off for Vulkan games on your Windows account? {who} can then no longer capture Vulkan games.", defaultYes: true))
        {
            try
            {
                foreach (var (_, layer) in on)
                {
                    string value = layer.DisableValue is { Length: > 0 } v ? v : "1";
                    Environment.SetEnvironmentVariable(layer.DisableVar!, value, EnvironmentVariableTarget.User);
                    app.Tool.VulkanLayersOff.RemoveAll(x => x.StartsWith(layer.DisableVar + "=", StringComparison.OrdinalIgnoreCase));
                    app.Tool.VulkanLayersOff.Add($"{layer.DisableVar}={value}");
                    app.Tool.Save();
                }
                changes.Add($"Windows account: {who}'s capture layer{(on.Count == 1 ? "" : "s")} off for Vulkan games ({string.Join(", ", on.Select(l => l.Layer.Off))})");
                ui.Ok($"Off for Vulkan games: {who}'s capture layer{(on.Count == 1 ? "" : "s")}.");
                ui.Warn("Restart Steam before you play: it only sees the change after that.");
                return true;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or ArgumentException or IOException)
            {
                ui.Warn("Windows did not save it: " + ex.Message);
            }
        }
        return canAsk && ui.AskYesNo("Switch to Vulkan anyway? The game may crash as it starts.", defaultYes: false, ignoreAssumeYes: true);
    }

    /// <summary>The layer's variable is set, for the account, the PC or this program.</summary>
    private static bool IsOff(string variable)
        => new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.Process }.Any(t => Environment.GetEnvironmentVariable(variable, t) != null);

    /// <summary>What "restore" would take away: the variables this tool set that still have its value.</summary>
    public static List<string> Ours(ToolState tool)
        => tool.VulkanLayersOff.Where(x => x.Split('=', 2) is [var name, var value] && Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) == value).ToList();

    /// <summary>Takes the variables away again. Returns what changed.</summary>
    public static List<string> Undo(ToolState tool)
    {
        var ours = Ours(tool);
        foreach (var x in ours) Environment.SetEnvironmentVariable(x.Split('=', 2)[0], null, EnvironmentVariableTarget.User);
        tool.VulkanLayersOff.Clear();
        tool.Save();
        return ours.Count == 0 ? new List<string>() : new List<string> { $"Windows account: Vulkan capture layers on again ({string.Join(", ", ours)} removed)" };
    }
}
