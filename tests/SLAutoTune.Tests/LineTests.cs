using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>SCP:SL 14.x / 15.0: which plugin and server fit a game, and SteamCMD's output read for the user.</summary>
public static class LineTests
{
    public static void All()
    {
        T.Run("game line: from the engine build (both 14.x and 15.0 are IL2CPP, so the engine tells them apart)", () =>
        {
            T.Eq(14, GameLine.FromUnityVersion("6000.0.43f1 (97272b72f107)"), "14.2 client");
            T.Eq(14, GameLine.FromUnityVersion("6000.0.43.1"), "a file version form");
            T.Eq(15, GameLine.FromUnityVersion("6000.4.11f1 (abcdef123456)"), "15.0 public beta");
            T.Eq(15, GameLine.FromUnityVersion("6000.5.0b3"), "a later engine");
            T.Eq(15, GameLine.FromUnityVersion("6001.0.0f1"), "a later major");
            T.Eq(14, GameLine.FromUnityVersion("2021.3.33f1"), "13.x engine: the LabAPI 1 generation");
            T.Eq<int?>(null, GameLine.FromUnityVersion(null), "unknown");
            T.Eq<int?>(null, GameLine.FromUnityVersion("size 123456"), "unreadable version text");
            T.Eq<int?>(null, GameLine.FromUnityVersion("x.y"), "garbage");
        });

        T.Run("server line: from its LabAPI major version; a mismatch is explained, unknown is not a mismatch", () =>
        {
            T.Eq(14, GameLine.FromLabApiMajor(1), "LabAPI 1");
            T.Eq(15, GameLine.FromLabApiMajor(2), "LabAPI 2");
            T.Eq(15, GameLine.FromLabApiMajor(3), "a later LabAPI");
            T.Eq<int?>(null, GameLine.FromLabApiMajor(null), "no LabApi.dll");
            T.True(GameLine.Mismatch(15, 14) is string m && m.Contains("server is SCP:SL 14.x") && m.Contains("your game 15.0"), "15.0 game, 14.x server");
            T.True(GameLine.Mismatch(14, 14) == null && GameLine.Mismatch(null, 14) == null && GameLine.Mismatch(15, null) == null, "same or unknown");
            T.Eq("15.0", GameLine.Name(15), "name");
            T.Eq("14.x", GameLine.Name(14), "name");
        });

        T.Run("SteamCMD output: progress, its own update, success and the problems explained", () =>
        {
            T.Near(0.4512, SteamCmdLog.Progress(" Update state (0x61) downloading, progress: 45.12 (1234 / 5678)") ?? -1, 1e-9, "download progress");
            T.Eq("downloading", SteamCmdLog.Stage(" Update state (0x61) downloading, progress: 45.12 (1234 / 5678)"), "stage");
            T.Eq("verifying install", SteamCmdLog.Stage(" Update state (0x5) verifying install, progress: 3.10 (1 / 2)"), "stage");
            T.Near(0.42, SteamCmdLog.SelfUpdate("[ 42%] Downloading update (6,213 of 58,421 KB)...") ?? -1, 1e-9, "self update");
            T.Near(1.0, SteamCmdLog.SelfUpdate("[100%] Download Complete.") ?? -1, 1e-9, "self update done");
            T.True(SteamCmdLog.SelfUpdate("[----] Verifying installation...") == null && SteamCmdLog.Progress("Loading Steam API...OK") == null, "no number");
            T.True(SteamCmdLog.Succeeded(new[] { "Success! App '996560' fully installed." }, 996560), "success");
            T.True(!SteamCmdLog.Succeeded(new[] { "Success! App '700330' fully installed." }, 996560), "another app");
            var noSub = new[] { "ERROR! Failed to install app '996560' (No subscription)" };
            T.True(SteamCmdLog.Final(noSub) && SteamCmdLog.Problem(noSub, "public-beta") is string p1 && p1.Contains("'public-beta'"), "a branch Steam does not give out");
            var http = new[] { "[----] Downloading update...", "Download failed: http error 0" };
            T.True(SteamCmdLog.Problem(http, "") is string p2 && p2.Contains("Automatically detect settings"), "SteamCMD cannot update itself");
            var disk = new[] { "Error! App '996560' state is 0x202 after update job." , "Disk write failure" };
            T.True(SteamCmdLog.Final(disk) && SteamCmdLog.Problem(disk, "") is string p3 && p3.Contains("free space"), "disk");
            var other = new[] { "ERROR! Failed to install app '996560' (Something new)" };
            T.Eq("SteamCMD: ERROR! Failed to install app '996560' (Something new)", SteamCmdLog.Problem(other, ""), "an unknown error is shown as it is");
            T.True(SteamCmdLog.Problem(new[] { "Success! App '996560' fully installed." }, "") == null, "no problem");
            T.True(SteamCmdLog.HasError(new[] { "Error! App '996560' state is 0x602 after update job." }) && !SteamCmdLog.HasError(new[] { "Update state (0x3) reconfiguring" }), "error lines");
        });

        T.Run("GPU: the game's renderer from Player.log, and a PC with two GPUs where the game ran on the slow one", () =>
        {
            var log = PlayerLogParser.Parse(new[]
            {
                "Initialize engine version: 6000.4.11f1 (abcdef123456)", "Direct3D:", "    Version:  Direct3D 11.0 [level 11.1]",
                "    Renderer: Intel(R) UHD Graphics 620 (ID=0x5917)", "    Vendor:   Intel", "    VRAM:     4171 MB",
            });
            T.Eq("Intel(R) UHD Graphics 620", log.Renderer, "renderer");
            T.Eq("NVIDIA GeForce RTX 4070", PlayerLogParser.RendererOf("    Renderer: NVIDIA GeForce RTX 4070 (ID=0x2786)"), "Vulkan block alike");
            T.True(PlayerLogParser.RendererOf("Renderer:") == null && PlayerLogParser.RendererOf("The Renderer: x") == null, "not a device line");

            var laptop = new SLAutoTune.Core.Model.SystemProfile
            {
                Gpus = new() { new() { Name = "NVIDIA GeForce MX150", Vendor = SLAutoTune.Core.Model.GpuVendor.Nvidia },
                               new() { Name = "Intel(R) UHD Graphics 620", Vendor = SLAutoTune.Core.Model.GpuVendor.Intel } },
            };
            laptop.Gpu = laptop.Gpus[0];
            T.Eq("SCP:SL ran on Intel(R) UHD Graphics 620, not on NVIDIA GeForce MX150", GpuChoice.OtherGpuUsed(laptop, log.Renderer), "the slow GPU");
            T.True(GpuChoice.OtherGpuUsed(laptop, "NVIDIA GeForce MX150") == null, "the fast GPU");
            T.True(GpuChoice.OtherGpuUsed(laptop, "Intel UHD Graphics 620") != null, "names without (R) match");
            T.True(GpuChoice.OtherGpuUsed(laptop, "") == null && GpuChoice.OtherGpuUsed(laptop, "Microsoft Basic Render Driver") == null, "unknown or not this PC's");
            var desktop = new SLAutoTune.Core.Model.SystemProfile { Gpus = new() { laptop.Gpus[0] } };
            desktop.Gpu = desktop.Gpus[0];
            T.True(GpuChoice.OtherGpuUsed(desktop, "Intel(R) UHD Graphics 620") == null, "one GPU");

            T.True(GpuChoice.IsHighPerformance("GpuPreference=2;") && GpuChoice.IsHighPerformance("SwapEffectUpgradeEnable=1;GpuPreference=2;"), "set");
            T.True(!GpuChoice.IsHighPerformance("GpuPreference=1;") && !GpuChoice.IsHighPerformance(null) && !GpuChoice.IsHighPerformance("GpuPreference=0;"), "not set");
            T.Eq("GpuPreference=2;", GpuChoice.WithHighPerformance(null), "new");
            T.Eq("GpuPreference=2;SwapEffectUpgradeEnable=1;", GpuChoice.WithHighPerformance("GpuPreference=1;SwapEffectUpgradeEnable=1;"), "other settings kept");
        });
    }
}
