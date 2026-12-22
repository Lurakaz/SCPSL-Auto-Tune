using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
using SLAutoTune.Platform;

namespace SLAutoTune.WindowsModule;

public enum FixKind { Gain, Hygiene, Guidance }

public sealed record FixStatus(bool Applicable, string State, string Detail = "");

/// <summary>One saved registry value (or its absence) so a fix can be undone exactly.</summary>
public sealed class SavedValue
{
    public string Hive { get; set; } = "HKLM";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Existed { get; set; }
    public string Kind { get; set; } = "";
    public string Data { get; set; } = "";

    private RegistryKey Root => Hive == "HKCU" ? Registry.CurrentUser : Registry.LocalMachine;

    public static SavedValue Read(string hive, string key, string name)
    {
        var sv = new SavedValue { Hive = hive, Key = key, Name = name };
        using var k = sv.Root.OpenSubKey(key);
        var v = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (v != null)
        {
            sv.Existed = true;
            sv.Kind = k!.GetValueKind(name).ToString();
            sv.Data = v is int i ? i.ToString(CultureInfo.InvariantCulture)
                    : v is long l ? l.ToString(CultureInfo.InvariantCulture)
                    : v is string s ? s
                    : v is byte[] b ? Convert.ToHexString(b) : v.ToString() ?? "";
        }
        return sv;
    }

    public void Restore()
    {
        using var k = Root.CreateSubKey(Key, writable: true);
        if (!Existed)
        {
            k.DeleteValue(Name, throwOnMissingValue: false);
            return;
        }
        var kind = Enum.Parse<RegistryValueKind>(Kind);
        object value = kind switch
        {
            RegistryValueKind.DWord => int.Parse(Data, CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => long.Parse(Data, CultureInfo.InvariantCulture),
            RegistryValueKind.Binary => Convert.FromHexString(Data),
            _ => Data,
        };
        k.SetValue(Name, value, kind);
    }

    public static void SetDword(string hive, string key, string name, int value)
    {
        var root = hive == "HKCU" ? Registry.CurrentUser : Registry.LocalMachine;
        using var k = root.CreateSubKey(key, writable: true);
        k.SetValue(name, value, RegistryValueKind.DWord);
    }
}

public sealed class UndoRecord
{
    public string FixId { get; set; } = "";
    public DateTime AppliedUtc { get; set; }
    public List<SavedValue> Registry { get; set; } = new();
    public Dictionary<string, string> Extra { get; set; } = new();
    public bool RebootPending { get; set; }
    public bool Undone { get; set; }
}

public abstract class Fix
{
    public abstract string Id { get; }
    public abstract string Title { get; }
    /// <summary>Effect measured on one PC (not in users' tunes): shown as that, never as a promise.</summary>
    public abstract string Effect { get; }
    public abstract string Explain { get; }
    public abstract FixKind Kind { get; }
    public virtual bool NeedsReboot => false;
    public virtual bool SecurityTradeoff => false;
    public abstract FixStatus Detect(SystemProfile p);
    /// <summary>Applies and returns what is needed to undo.</summary>
    public virtual UndoRecord Apply(SystemProfile p) => throw new InvalidOperationException($"{Id} is guidance only.");
    public virtual bool Verify(SystemProfile p) => !Detect(p).Applicable;
    public virtual void Undo(UndoRecord r)
    {
        foreach (var v in r.Registry) v.Restore();
    }
}

public sealed class RamExpoFix : Fix
{
    public override string Id => "ram-expo";
    public override string Title => "RAM at its rated EXPO/XMP speed";
    public override string Effect => "+12.7% FPS (DDR5-4800 -> 6000), +5.3% more for 6000 -> 6200 1:1";
    public override string Explain => "Set in the BIOS: enable EXPO (AMD) or XMP (Intel) profile 1. The tool never writes BIOS settings (scripted writes can cause boot hangs and failed memory training).";
    public override FixKind Kind => FixKind.Guidance;

    public override FixStatus Detect(SystemProfile p)
    {
        var r = p.Ram;
        if (r.Modules.Count == 0) return new FixStatus(false, "unknown");
        if (r.IsDdr5 && r.ConfiguredSpeed <= 4800)
            return new FixStatus(true, $"DDR5-{r.ConfiguredSpeed}", "likely EXPO/XMP off or failed memory training");
        if (r.PartNumberSpeed > 0 && r.ConfiguredSpeed < r.PartNumberSpeed - 100)
            return new FixStatus(true, $"{r.ConfiguredSpeed} MT/s", $"part number suggests {r.PartNumberSpeed}");
        return new FixStatus(false, $"{r.Type}-{r.ConfiguredSpeed}", "at rated speed");
    }
}

public sealed class HvciFix : Fix
{
    private const string Key = @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";
    public override string Id => "hvci-off";
    public override string Title => "Memory Integrity (HVCI) off";
    public override string Effect => "+4.5% FPS, +9% 1% low";
    public override string Explain =>
        "SECURITY TRADE-OFF: Memory Integrity stops malicious or vulnerable drivers from injecting code into the Windows kernel. " +
        "Turning it off makes that kind of attack possible again and Windows Security will show a warning. " +
        "Some anti-cheats require it. You can turn it back on any time with 'scpsl-auto-tune windows undo hvci-off' or in Windows Security > Device security > Core isolation.";
    public override FixKind Kind => FixKind.Gain;
    public override bool NeedsReboot => true;
    public override bool SecurityTradeoff => true;

    public override FixStatus Detect(SystemProfile p) => p.Os.HvciRunning switch
    {
        true => new FixStatus(true, "on"),
        false => new FixStatus(false, "off"),
        _ => new FixStatus(false, "unknown"),
    };

    public override UndoRecord Apply(SystemProfile p)
    {
        var r = new UndoRecord { FixId = Id, AppliedUtc = DateTime.UtcNow, RebootPending = true };
        r.Registry.Add(SavedValue.Read("HKLM", Key, "Enabled"));
        SavedValue.SetDword("HKLM", Key, "Enabled", 0);
        using var k = Registry.LocalMachine.OpenSubKey(Key);
        if (k?.GetValue("Locked") is int locked && locked != 0)
            r.Extra["warning"] = "Memory Integrity is locked by policy (UEFI lock or Group Policy); the change may not take effect.";
        return r;
    }

    public override void Undo(UndoRecord r)
    {
        foreach (var v in r.Registry)
        {
            if (!v.Existed) SavedValue.SetDword("HKLM", Key, "Enabled", 1);
            else v.Restore();
        }
    }
}

public sealed class PrioritySeparationFix : Fix
{
    private const string Key = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
    public override string Id => "priority-separation";
    public override string Title => "Win32PrioritySeparation = 0x26";
    public override string Effect => "+1.4% FPS";
    public override string Explain => "Short, variable foreground quanta with a 3x foreground boost. The old value is saved for undo. Takes effect after a reboot.";
    public override FixKind Kind => FixKind.Gain;
    public override bool NeedsReboot => true;

    public override FixStatus Detect(SystemProfile p) => p.Os.Win32PrioritySeparation == 0x26
        ? new FixStatus(false, "0x26")
        : new FixStatus(true, p.Os.Win32PrioritySeparation is int v ? $"0x{v:X2}" : "default");

    public override UndoRecord Apply(SystemProfile p)
    {
        var r = new UndoRecord { FixId = Id, AppliedUtc = DateTime.UtcNow, RebootPending = true };
        r.Registry.Add(SavedValue.Read("HKLM", Key, "Win32PrioritySeparation"));
        SavedValue.SetDword("HKLM", Key, "Win32PrioritySeparation", 0x26);
        return r;
    }

    public override bool Verify(SystemProfile p)
    {
        using var k = Registry.LocalMachine.OpenSubKey(Key);
        return k?.GetValue("Win32PrioritySeparation") is int v && v == 0x26;
    }
}

public sealed class NvShaderCacheFix : Fix
{
    public override string Id => "nv-shader-cache";
    public override string Title => "NVIDIA Shader Cache Size = Unlimited";
    public override string Effect => "protects the Vulkan pipeline cache (no stutter regressions after the cache fills)";
    public override string Explain => "Sets the driver's global 'Shader Cache Size' (DRS base profile, setting 0x00AC8497) to Unlimited via NVAPI. Undo restores the previous value or the driver default.";
    public override FixKind Kind => FixKind.Hygiene;

    public override FixStatus Detect(SystemProfile p)
    {
        if (p.Gpu.Vendor != GpuVendor.Nvidia) return new FixStatus(false, "not NVIDIA");
        return p.Os.NvShaderCacheSize == NvApi.Unlimited ? new FixStatus(false, "Unlimited") : new FixStatus(true, p.Os.NvShaderCacheText);
    }

    public override UndoRecord Apply(SystemProfile p)
    {
        var before = NvApi.Read(NvApi.ShaderCacheSizeSetting, out var err) ?? throw new InvalidOperationException(err);
        if (!NvApi.WriteDword(NvApi.ShaderCacheSizeSetting, NvApi.Unlimited, out err)) throw new InvalidOperationException(err);
        var r = new UndoRecord { FixId = Id, AppliedUtc = DateTime.UtcNow };
        r.Extra["found"] = before.Found ? "1" : "0";
        r.Extra["value"] = before.Current.ToString(CultureInfo.InvariantCulture);
        return r;
    }

    public override bool Verify(SystemProfile p) => NvApi.Read(NvApi.ShaderCacheSizeSetting, out _) is { Found: true, Current: NvApi.Unlimited };

    public override void Undo(UndoRecord r)
    {
        string err;
        bool ok = r.Extra.GetValueOrDefault("found") == "1"
            ? NvApi.WriteDword(NvApi.ShaderCacheSizeSetting, uint.Parse(r.Extra["value"], CultureInfo.InvariantCulture), out err)
            : NvApi.DeleteSetting(NvApi.ShaderCacheSizeSetting, out err);
        if (!ok) throw new InvalidOperationException(err);
    }
}

public sealed class ShaderWarmupFix : Fix
{
    private readonly ToolState _tool;
    private readonly string _build;
    private readonly string _pipelineKey;
    public ShaderWarmupFix(ToolState tool, string gameBuild, string pipelineKey)
    {
        _tool = tool;
        _build = gameBuild;
        _pipelineKey = pipelineKey;
    }
    public override string Id => "shader-warmup";
    public override string Title => "Vulkan shader cache warm-up + backup";
    public override string Effect => "0 mid-match compile stutters (was ~9); >100 ms stutters per 10 min 1.03 -> 0.30; 1% low +38%";
    public override string Explain => "Run 'scpsl-auto-tune warmup' (about 8 minutes) after every NVIDIA driver or game update. 'scpsl-auto-tune warmup --restore-cache' puts a backed-up cache back for the same driver.";
    public override FixKind Kind => FixKind.Guidance;

    public override FixStatus Detect(SystemProfile p)
    {
        if (p.Gpu.Vendor != GpuVendor.Nvidia) return new FixStatus(false, "not NVIDIA");
        var w = _tool.WarmFor(p.Gpu.DriverDisplay, _build, "vulkan", _pipelineKey);
        return w == null ? new FixStatus(true, "not warmed for this driver/build") : new FixStatus(false, $"warmed {w.Utc.ToLocalTime():d}");
    }
}

public sealed class GameDvrFix : Fix
{
    public override string Id => "game-dvr-off";
    public override string Title => "Game DVR / background recording off";
    public override string Effect => "Housekeeping: no FPS gain measured, nothing records in the background";
    public override string Explain => "Turns off Xbox Game Bar capture and background recording for the current user (HKCU). Undo restores the previous values.";
    public override FixKind Kind => FixKind.Hygiene;

    public override FixStatus Detect(SystemProfile p)
    {
        bool on = p.Os.GameDvrEnabled != false || p.Os.BackgroundRecording == true;
        return new FixStatus(on, $"capture {(p.Os.GameDvrEnabled == false ? "off" : "on/default")}, background recording {(p.Os.BackgroundRecording == true ? "on" : "off")}");
    }

    public override UndoRecord Apply(SystemProfile p)
    {
        var r = new UndoRecord { FixId = Id, AppliedUtc = DateTime.UtcNow };
        r.Registry.Add(SavedValue.Read("HKCU", @"System\GameConfigStore", "GameDVR_Enabled"));
        r.Registry.Add(SavedValue.Read("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled"));
        r.Registry.Add(SavedValue.Read("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled"));
        SavedValue.SetDword("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0);
        SavedValue.SetDword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
        SavedValue.SetDword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled", 0);
        return r;
    }

    public override bool Verify(SystemProfile p)
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore");
        return k?.GetValue("GameDVR_Enabled") is int v && v == 0;
    }
}

public sealed class PowerPlanFix : Fix
{
    private static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid Ultimate = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
    private static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid CpMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");

    public override string Id => "power-plan";
    public override string Title => "High-performance power plan";
    public override string Effect => "Housekeeping: no FPS gain measured, the CPU stays ready";
    public override string Explain => "Switches from Balanced/Power saver to High performance and sets minimum unparked cores to 100%. Vendor or custom plans (AMD, Bitsum, OEM tools) are left alone. Undo restores the previous plan and value.";
    public override FixKind Kind => FixKind.Hygiene;

    public override FixStatus Detect(SystemProfile p)
    {
        if (!Guid.TryParse(p.Os.PowerPlanGuid, out var g)) return new FixStatus(false, "unknown");
        if (g == HighPerformance || g == Ultimate) return new FixStatus(false, p.Os.PowerPlanName);
        if (g != Balanced && g != PowerSaver) return new FixStatus(false, $"{p.Os.PowerPlanName} (vendor/custom plan: left alone)");
        return new FixStatus(true, p.Os.PowerPlanName);
    }

    public override UndoRecord Apply(SystemProfile p)
    {
        var r = new UndoRecord { FixId = Id, AppliedUtc = DateTime.UtcNow };
        var prev = Native.ActivePowerScheme() ?? throw new InvalidOperationException("cannot read the active power plan");
        r.Extra["previousScheme"] = prev.ToString();
        Guid target = HighPerformance;
        if (Native.PowerSetActiveScheme(IntPtr.Zero, ref target) != 0)
        {
            // Some systems hide the plan: duplicate it from its template.
            var psi = new ProcessStartInfo("powercfg", $"-duplicatescheme {HighPerformance}") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(10000);
            var m = System.Text.RegularExpressions.Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (!m.Success || !Guid.TryParse(m.Value, out target) || Native.PowerSetActiveScheme(IntPtr.Zero, ref target) != 0)
                throw new InvalidOperationException("could not activate the High performance plan");
            r.Extra["createdScheme"] = target.ToString();
        }
        r.Extra["scheme"] = target.ToString();
        Guid sub = SubProcessor, setting = CpMinCores;
        if (Native.PowerReadACValueIndex(IntPtr.Zero, ref target, ref sub, ref setting, out uint old) == 0)
        {
            r.Extra["cpMinCores"] = old.ToString(CultureInfo.InvariantCulture);
            Native.PowerWriteACValueIndex(IntPtr.Zero, ref target, ref sub, ref setting, 100);
            Native.PowerSetActiveScheme(IntPtr.Zero, ref target);
        }
        return r;
    }

    public override bool Verify(SystemProfile p) => Native.ActivePowerScheme() is Guid g && (g == HighPerformance || g != Balanced && g != PowerSaver);

    public override void Undo(UndoRecord r)
    {
        if (r.Extra.TryGetValue("scheme", out var s) && r.Extra.TryGetValue("cpMinCores", out var v))
        {
            var scheme = Guid.Parse(s);
            Guid sub = SubProcessor, setting = CpMinCores;
            Native.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, uint.Parse(v, CultureInfo.InvariantCulture));
        }
        if (r.Extra.TryGetValue("previousScheme", out var prev))
        {
            var g = Guid.Parse(prev);
            Native.PowerSetActiveScheme(IntPtr.Zero, ref g);
        }
    }
}

/// <summary>
/// Windows' per-program GPU setting for SCPSL.exe ("High performance", as Settings, System, Display, Graphics sets it),
/// on PCs with more than one GPU: a game Windows puts on the integrated GPU runs several times slower.
/// </summary>
public sealed class GpuPreferenceFix : Fix
{
    private readonly string _gameExe;

    public GpuPreferenceFix(string? gameExe) => _gameExe = string.IsNullOrEmpty(gameExe) ? "" : Path.GetFullPath(gameExe);

    public override string Id => "gpu-preference";
    public override string Title => "SCP:SL on the fast GPU";
    public override string Effect => "on PCs with two GPUs: the game on the dedicated GPU instead of the integrated one (often several times the FPS)";
    public override string Explain => "Sets SCPSL.exe to 'High performance' in Windows' graphics settings (Settings, System, Display, Graphics): " +
                                      "Windows then starts it on the faster GPU. Only for your Windows account; undo puts the setting back as it was.";
    public override FixKind Kind => FixKind.Gain;

    /// <summary>What Windows has set for SCPSL.exe now (null: nothing, Windows decides).</summary>
    public static string? Current(string gameExe)
    {
        if (gameExe.Length == 0) return null;
        using var k = Registry.CurrentUser.OpenSubKey(GpuChoice.PreferencesKey);
        return k?.GetValue(gameExe) as string;
    }

    public override FixStatus Detect(SystemProfile p)
    {
        if (_gameExe.Length == 0) return new FixStatus(false, "unknown (SCP:SL not found)");
        int gpus = p.Gpus.Count;
        if (gpus < 2) return new FixStatus(false, gpus == 1 ? $"one GPU ({p.Gpu.Name})" : "unknown");
        string? now = Current(_gameExe);
        if (GpuChoice.IsHighPerformance(now)) return new FixStatus(false, "High performance", $"{gpus} GPUs");
        string renderer = p.Game?.LastLogRenderer ?? "";
        if (GpuChoice.OtherGpuUsed(p, renderer) is string other)
            return new FixStatus(true, now == null ? "Windows decides" : now.TrimEnd(';'), other);
        if (renderer.Length > 0 && GpuChoice.Same(renderer, p.Gpu.Name))
            return new FixStatus(false, now == null ? "Windows decides" : now.TrimEnd(';'), $"SCP:SL ran on {p.Gpu.Name} last time");
        // Not known which GPU the game used: setting it is still worth it (and changes nothing when Windows already picks the fast one).
        return new FixStatus(true, now == null ? "Windows decides" : now.TrimEnd(';'), $"{gpus} GPUs; which one the game used last is not known");
    }

    public override UndoRecord Apply(SystemProfile p)
    {
        if (_gameExe.Length == 0) throw new InvalidOperationException("SCP:SL was not found");
        var r = new UndoRecord { FixId = Id, AppliedUtc = DateTime.UtcNow };
        var saved = SavedValue.Read("HKCU", GpuChoice.PreferencesKey, _gameExe);
        r.Registry.Add(saved);
        using var k = Registry.CurrentUser.CreateSubKey(GpuChoice.PreferencesKey, writable: true);
        k.SetValue(_gameExe, GpuChoice.WithHighPerformance(saved.Existed ? saved.Data : null), RegistryValueKind.String);
        r.Extra["warning"] = "Takes effect the next time the game starts.";
        return r;
    }

    public override bool Verify(SystemProfile p) => GpuChoice.IsHighPerformance(Current(_gameExe));
}

/// <summary>A monitor that runs below the refresh rate it can do: Windows changes it, not the tool.</summary>
public sealed class RefreshRateFix : Fix
{
    public override string Id => "refresh-rate";
    public override string Title => "Monitor at its full refresh rate";
    public override string Effect => "what you see: a 144 Hz monitor left at 60 Hz shows 60 frames a second, however fast the game runs";
    public override string Explain => $"In Windows: {MonitorInfo.Where}, then choose the highest refresh rate.";
    public override FixKind Kind => FixKind.Guidance;

    public override FixStatus Detect(SystemProfile p) => p.Monitor is not { } m ? new FixStatus(false, "unknown")
        : m.BelowMax ? new FixStatus(true, $"{m.Hz} Hz", $"it can do {m.MaxHz} Hz")
        : new FixStatus(false, $"{m.Hz} Hz", "its highest at this resolution");
}

public static class FixCatalog
{
    public static List<Fix> All(ToolState tool, string gameBuild, string pipelineKey = "", string? gameExe = null) => new()
    {
        new RamExpoFix(),
        new GpuPreferenceFix(gameExe),
        new RefreshRateFix(),
        new HvciFix(),
        new PrioritySeparationFix(),
        new NvShaderCacheFix(),
        new ShaderWarmupFix(tool, gameBuild, pipelineKey),
        new GameDvrFix(),
        new PowerPlanFix(),
    };
}
