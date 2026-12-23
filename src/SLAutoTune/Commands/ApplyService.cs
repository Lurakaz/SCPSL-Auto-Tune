using SLAutoTune.Core.Config;
using SLAutoTune.Game;
using SLAutoTune.UI;

namespace SLAutoTune.Commands;

/// <summary>
/// Writes a config's managed keys in place and the API (with borderless full screen and the game settings it sets) into
/// registry.txt, with a timestamped backup.
/// </summary>
public static class ApplyService
{
    public sealed record ApplyResult(List<string> Changes, string BackupDir);

    public static ApplyResult Apply(GameInstall game, TuneConfig cfg, ConsoleUi ui, IReadOnlySet<string>? supported, bool removeHarmful, ToolState tool)
    {
        if (GameProcesses.Clients(game, new[] { AppPaths.ServerRoot, tool.ServerDir }).Count > 0)
            throw new InvalidOperationException("SCP:SL is running. Close the game before applying (it rewrites registry.txt on exit).");
        var files = new GameFiles(game);
        files.EnsureOriginalBackup();
        string backup = files.CreateBackup("apply");

        var bootBefore = files.ReadBoot();
        var docBefore = BootConfigDocument.Parse(bootBefore);
        var doc = BootConfigDocument.Parse(bootBefore);
        var changes = new List<string>();
        if (removeHarmful)
            foreach (var k in doc.RemoveWhere(k => ManagedKeys.IsHarmful(k, out _)))
                changes.Add($"boot.config {k}: removed ({(ManagedKeys.IsHarmful(k, out var why) ? why : "")})");
        // Extra keys an earlier apply wrote and this config does not set go back to the user's own value.
        var revert = ExtraLedger.RevertMap(docBefore, tool.ExtraKeys);
        changes.AddRange(cfg.ApplyTo(doc, supported, revert).Select(c => "boot.config " + c));
        if (doc.HasBom) changes.Add("boot.config: byte order mark removed (the game read it as part of the first key and missed that setting)");
        var bootAfter = doc.ToBytesForGame();
        if (UnityBootReader.Problem(bootAfter) is string problem) throw new InvalidDataException(problem + " Nothing was changed.");
        // Keep boot.config (when on) keeps this file from now on: told first, so it never sets the old lines over it.
        if (Priority.GamePriorityService.KeepNewBootConfig(doc)) changes.Add("Keep boot.config: keeps this result from now on");
        files.WriteBoot(bootAfter);
        ExtraLedger.Update(tool.ExtraKeys, docBefore, doc, DateTime.UtcNow);
        tool.Save();
        bool pipelinesChanged = ExtraKeys.PipelineKey(docBefore) != ExtraKeys.PipelineKey(doc);

        var regBefore = files.ReadRegistry();
        string? oldApi = null;
        if (regBefore != null)
        {
            var rd = RegistryTxtDocument.Parse(regBefore);
            oldApi = rd.Get(GameSettingsKeys.GraphicsApi) ?? rd.Get(GameSettingsKeys.GraphicsApiLegacy);
        }
        var regAfter = GameFiles.WithApi(regBefore, cfg.Api);
        bool apiChanged = regBefore == null || !regBefore.AsSpan().SequenceEqual(regAfter);
        string? screenBefore = null, screen = null;
        if (cfg.Borderless)
        {
            var rd = RegistryTxtDocument.Parse(regAfter);
            screen = SetBorderless(rd, out screenBefore);
            if (screen != null) regAfter = rd.ToBytes();
        }
        var tweaked = new List<string>();
        if (cfg.Tweaks != GameTweak.None)
        {
            var rd = RegistryTxtDocument.Parse(regAfter);
            tweaked = GameTweaks.Apply(rd, cfg.Tweaks);
            if (tweaked.Count > 0) regAfter = rd.ToBytes();
        }
        if (apiChanged || screen != null || tweaked.Count > 0) files.WriteRegistry(regAfter);
        if (screen != null) RememberScreenMode(tool, screenBefore);
        if (apiChanged)
        {
            string target = ((int)cfg.Api).ToString(System.Globalization.CultureInfo.InvariantCulture);
            // The API was already this one (in one of its two keys): only the other key changed, nothing the game sees.
            changes.Add(oldApi?.Trim() == target
                ? $"registry.txt graphics API: both of its keys now say {target} ({cfg.Api.DisplayName()}, as before)"
                : $"registry.txt graphics API: {oldApi ?? "(unset)"} -> {target} ({cfg.Api.DisplayName()})");
        }
        if (screen != null) changes.Add(screen);
        changes.AddRange(tweaked);

        if (changes.Count == 0) ui.Info("Nothing to change: the game already uses this config.");
        else
        {
            ui.Ok($"Applied {cfg.ShortName}:");
            foreach (var c in changes) ui.Bullet(c.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal));
        }
        if (pipelinesChanged && cfg.Api == GraphicsApi.Vulkan)
            ui.Warn("This changes which Vulkan pipelines the game builds: run 'scpsl-auto-tune warmup' once (~8 min) before playing, " +
                    "or the first matches will have shader-compile stutters.");
        ui.Info($"Backup of the previous files: {backup}");
        ui.Info(Priority.GamePriorityService.Read(checkTask: false).Settings is { KeepsBootConfig: true }
            ? "Undo: scpsl-auto-tune restore (menu 13). Steam's Verify integrity alone does not undo it while Keep boot.config is on."
            : "Undo: scpsl-auto-tune restore   (or Steam -> Verify integrity of game files)");
        return new ApplyResult(changes, backup);
    }

    /// <summary>
    /// Sets borderless full screen in <paramref name="doc"/>. Returns the change in words, or null when the game had it
    /// already; <paramref name="before"/> is the setting's value until then (null: none).
    /// </summary>
    private static string? SetBorderless(RegistryTxtDocument doc, out string? before)
    {
        before = doc.Get(ScreenModes.Key);
        string was = ScreenModes.Words(ScreenModes.Of(before));
        return ScreenModes.SetBorderless(doc) ? $"registry.txt display mode: {was} -> {ScreenModes.Words(ScreenMode.Borderless)}" : null;
    }

    /// <summary>What "restore" puts back: the display mode from before the tool first set it.</summary>
    private static void RememberScreenMode(ToolState tool, string? before)
    {
        tool.ScreenModeBefore = before ?? "";
        tool.Save();
    }

    /// <summary>
    /// Sets borderless full screen alone (the graphics API test found DirectX 11 faster in it), with a backup first. Returns the
    /// changes made (none when the game had it already).
    /// </summary>
    public static List<string> ApplyBorderless(GameInstall game, ConsoleUi ui, ToolState tool)
    {
        if (GameProcesses.Clients(game, new[] { AppPaths.ServerRoot, tool.ServerDir }).Count > 0)
            throw new InvalidOperationException("SCP:SL is running. Close the game before applying (it rewrites registry.txt on exit).");
        var files = new GameFiles(game);
        if (files.ReadRegistry() is not { } reg) throw new InvalidOperationException("registry.txt not found; start the game once first.");
        files.EnsureOriginalBackup();
        var doc = RegistryTxtDocument.Parse(reg);
        if (SetBorderless(doc, out string? before) is not { } change) return new List<string>();
        string backup = files.CreateBackup("screen-mode");
        files.WriteRegistry(doc.ToBytes());
        RememberScreenMode(tool, before);
        ui.Bullet(change.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal));
        ui.Info($"Backup of the previous files: {backup}");
        ui.Info("Undo: scpsl-auto-tune restore (menu 13), or the game's own display mode setting");
        return new List<string> { change };
    }

    /// <summary>
    /// Sets job-worker-count in boot.config to <paramref name="value"/> (null: removes the line), with a backup first:
    /// the job workers of a set of CPUs measured with a count of its own, and putting the count before back. Returns
    /// the change (null when the file already had it) and the value before (null when the line was absent).
    /// </summary>
    public static (string? Change, string? Before) SetWorkers(GameInstall game, string? value)
    {
        var files = new GameFiles(game);
        files.EnsureOriginalBackup();
        var doc = BootConfigDocument.Parse(files.ReadBoot());
        string key = ManagedKeys.JobWorkerCount;
        string? before = doc.Get(key);
        bool changed = value == null ? before != null && doc.Remove(key) : doc.Set(key, value);
        if (!changed) return (null, before);
        files.CreateBackup("workers");
        var after = doc.ToBytesForGame();
        if (UnityBootReader.Problem(after) is string problem) throw new InvalidDataException(problem + " Nothing was changed.");
        Priority.GamePriorityService.KeepLine(key, value);
        files.WriteBoot(after);
        return ($"boot.config {key}: {before ?? "(absent)"} -> {value ?? "(removed)"}", before);
    }

    /// <summary>The settings of <see cref="GameTweaks"/> as registry.txt has them (null: no file yet, the game was never started).</summary>
    public static GameTweakState? ReadTweaks(GameInstall game)
        => new GameFiles(game).ReadRegistry() is { } reg ? GameTweaks.Read(RegistryTxtDocument.Parse(reg)) : null;

    /// <summary>Sets game settings alone, without a tune, with a backup first. Returns the changes made.</summary>
    public static List<string> ApplyTweaks(GameInstall game, GameTweak tweaks, ConsoleUi ui)
    {
        var files = new GameFiles(game);
        if (files.ReadRegistry() is not { } reg)
        {
            ui.Warn("registry.txt not found; start the game once first.");
            return new List<string>();
        }
        var doc = RegistryTxtDocument.Parse(reg);
        var changes = GameTweaks.Apply(doc, tweaks);
        if (changes.Count == 0) return changes;
        files.EnsureOriginalBackup();
        files.CreateBackup("game-settings");
        files.WriteRegistry(doc.ToBytes());
        foreach (var c in changes) ui.Bullet(c.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal));
        return changes;
    }
}
