using SLAutoTune.Core.Config;
using SLAutoTune.Game;
using SLAutoTune.UI;

namespace SLAutoTune.Commands;

/// <summary>Writes a config's managed keys in place and the API into registry.txt, with a timestamped backup.</summary>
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
        if (regBefore == null || !regBefore.AsSpan().SequenceEqual(regAfter))
        {
            files.WriteRegistry(regAfter);
            changes.Add($"registry.txt graphics API: {oldApi ?? "(unset)"} -> {(int)cfg.Api} ({cfg.Api.DisplayName()})");
        }

        if (changes.Count == 0) ui.Info("Nothing to change: the game already uses this config.");
        else
        {
            ui.Ok($"Applied {cfg.ShortName}:");
            foreach (var c in changes) ui.Bullet(c.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal));
        }
        if (pipelinesChanged && cfg.Api == GraphicsApi.Vulkan)
            ui.Warn("This changes which Vulkan pipelines the game builds: run 'slauto-tune warmup' once (~8 min) before playing, " +
                    "or the first matches will have shader-compile stutters.");
        ui.Info($"Backup of the previous files: {backup}");
        ui.Info("Undo: slauto-tune restore   (or Steam -> Verify integrity of game files)");
        return new ApplyResult(changes, backup);
    }

    /// <summary>Spec section 8 game settings (only with explicit consent): AnimationQuality 0, hotkey HUD icons hidden.</summary>
    /// <summary>Which of the measured game settings registry.txt has now.</summary>
    public sealed record GameSettingsState(bool RegistryFound, bool AnimationQualityZero, string? AnimationQuality, int HotkeysTotal, int HotkeysVisible)
    {
        /// <summary>The player has hotkeys set up, so there are HUD icons to hide.</summary>
        public bool HotkeysApplicable => HotkeysTotal > 0;
        public bool HotkeysHidden => HotkeysTotal > 0 && HotkeysVisible == 0;
    }

    public static GameSettingsState ReadGameSettings(GameInstall game)
    {
        var reg = new GameFiles(game).ReadRegistry();
        if (reg == null) return new GameSettingsState(false, false, null, 0, 0);
        var doc = RegistryTxtDocument.Parse(reg);
        string? aq = doc.Get(GameSettingsKeys.AnimationQuality)?.Trim();
        int total = 0, visible = 0;
        if (doc.Get(GameSettingsKeys.CustomHotkeyDefinitions) is string hk)
        {
            var (_, notHidden, all) = GameSettingsKeys.SetHotkeyAppearance(hk, 2);
            total = all;
            visible = notHidden;
        }
        return new GameSettingsState(true, aq == "0", aq, total, visible);
    }

    public static List<string> ApplyGameSettings(GameInstall game, ConsoleUi ui)
    {
        var files = new GameFiles(game);
        var reg = files.ReadRegistry();
        if (reg == null)
        {
            ui.Warn("registry.txt not found; start the game once first.");
            return new List<string>();
        }
        files.CreateBackup("game-settings");
        var doc = RegistryTxtDocument.Parse(reg);
        var changes = new List<string>();
        string? aq = doc.Get(GameSettingsKeys.AnimationQuality)?.Trim();
        if (aq != "0")
        {
            doc.Set(GameSettingsKeys.AnimationQuality, "0");
            changes.Add($"AnimationQuality: {aq ?? "(default)"} -> 0 (measured +10% FPS, +7% lows)");
        }
        string? hk = doc.Get(GameSettingsKeys.CustomHotkeyDefinitions);
        if (hk != null)
        {
            var (v, changed, total) = GameSettingsKeys.SetHotkeyAppearance(hk, 2);
            if (changed > 0)
            {
                doc.Set(GameSettingsKeys.CustomHotkeyDefinitions, v);
                changes.Add($"hotkey HUD icons: {changed} of {total} hidden (measured +4.6% FPS; hotkeys keep working)");
            }
        }
        // No hotkeys set up: no icons to hide (the callers say so before asking).
        if (changes.Count > 0) files.WriteRegistry(doc.ToBytes());
        foreach (var c in changes) ui.Bullet(c.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal));
        return changes;
    }
}
