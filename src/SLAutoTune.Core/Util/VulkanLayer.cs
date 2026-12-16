using System.Text.Json;

namespace SLAutoTune.Core.Util;

/// <summary>
/// An implicit Vulkan layer (a manifest listed under SOFTWARE\Khronos\Vulkan\ImplicitLayers): Vulkan loads it into
/// every Vulkan program, the game included, whether the program that installed it runs or not. OBS Studio's game
/// capture is one (VK_LAYER_OBS_HOOK, graphics-hook64.dll from C:\ProgramData\obs-studio-hook), and Overwolf brings its
/// own. Closing the program does not take it out of the game; the environment variable every implicit layer must name
/// (<see cref="DisableVar"/>) does, for every program.
/// </summary>
/// <param name="Name">"VK_LAYER_OBS_HOOK".</param>
/// <param name="LibraryFile">The layer's DLL, file name only ("graphics-hook64.dll").</param>
/// <param name="AlwaysOn">False for a layer that only loads when a variable turns it on (Steam's overlay: Steam sets it for the games it starts).</param>
public sealed record VulkanLayer(string Name, string LibraryFile, string? DisableVar, string? DisableValue, bool AlwaysOn)
{
    /// <summary>"DISABLE_VULKAN_OBS_CAPTURE=1", or null when the manifest names no variable.</summary>
    public string? Off => DisableVar is { Length: > 0 } v ? $"{v}={(DisableValue is { Length: > 0 } x ? x : "1")}" : null;

    /// <summary>
    /// The layers of a manifest file: "layer" (one), or "layers" (file format 1.0.1 and later). A relative or bare
    /// library path keeps its file name, which is all that is compared.
    /// </summary>
    public static List<VulkanLayer> Parse(string json)
    {
        var list = new List<VulkanLayer>();
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return list;
        IEnumerable<JsonElement> layers = root.TryGetProperty("layers", out var many) && many.ValueKind == JsonValueKind.Array
            ? many.EnumerateArray()
            : root.TryGetProperty("layer", out var one) && one.ValueKind == JsonValueKind.Object ? new[] { one } : Array.Empty<JsonElement>();
        foreach (var l in layers)
        {
            if (l.ValueKind != JsonValueKind.Object) continue;
            string name = Str(l, "name") ?? "";
            string lib = Str(l, "library_path") ?? "";
            if (lib.Length == 0) continue;   // a meta layer: it loads others, no DLL of its own
            string file = lib.Replace('/', '\\').Split('\\')[^1];
            var (disable, value) = FirstPair(l, "disable_environment");
            bool needsEnable = l.TryGetProperty("enable_environment", out var en) && en.ValueKind == JsonValueKind.Object && en.EnumerateObject().Any();
            list.Add(new VulkanLayer(name, file, disable, value, !needsEnable));
        }
        return list;
    }

    /// <summary>
    /// Of <paramref name="hookTexts"/> (known hooks, "OBS Studio (game capture)"), those whose DLL is an always-on
    /// implicit layer's, each with that layer.
    /// </summary>
    public static List<(string Hook, VulkanLayer Layer)> Match(IEnumerable<string> hookTexts, IReadOnlyList<VulkanLayer> layers)
    {
        var found = new List<(string, VulkanLayer)>();
        foreach (var text in hookTexts)
        {
            var hook = PlayerLogParser.KnownHooks.FirstOrDefault(h => h.Text == text);
            if (hook == null) continue;
            var layer = layers.FirstOrDefault(l => l.AlwaysOn && l.LibraryFile.Equals(hook.Dll, StringComparison.OrdinalIgnoreCase));
            if (layer != null) found.Add((text, layer));
        }
        return found;
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static (string? Key, string? Value) FirstPair(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var o) || o.ValueKind != JsonValueKind.Object) return (null, null);
        foreach (var p in o.EnumerateObject())
            return (p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString());
        return (null, null);
    }
}
