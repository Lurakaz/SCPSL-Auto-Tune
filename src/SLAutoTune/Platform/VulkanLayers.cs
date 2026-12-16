using Microsoft.Win32;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Platform;

/// <summary>
/// The implicit Vulkan layers installed on this PC: the manifests listed under SOFTWARE\Khronos\Vulkan\ImplicitLayers
/// (the machine's and the user's; a value of 0 means the layer is on), read once per process.
/// </summary>
public static class VulkanLayers
{
    private const string Key = @"SOFTWARE\Khronos\Vulkan\ImplicitLayers";
    private static IReadOnlyList<VulkanLayer>? _implicit;

    public static IReadOnlyList<VulkanLayer> Implicit() => _implicit ??= Read();

    private static List<VulkanLayer> Read()
    {
        var list = new List<VulkanLayer>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(Key);
                if (key == null) continue;
                foreach (var manifest in key.GetValueNames())
                {
                    if (key.GetValue(manifest) is not int on || on != 0) continue;
                    try
                    {
                        if (File.Exists(manifest)) list.AddRange(VulkanLayer.Parse(File.ReadAllText(manifest)));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return list;
    }
}
