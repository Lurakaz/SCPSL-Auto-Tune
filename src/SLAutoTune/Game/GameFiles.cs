using System.Security.Cryptography;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Game;

/// <summary>
/// Reads and writes boot.config and registry.txt.
/// Hard rules: never create any file in SCPSL_Data (anti-cheat), edit boot.config in place, keep backups
/// outside the game folder, edit registry.txt only while the client is closed, write it as UTF-8 without BOM.
/// </summary>
public sealed class GameFiles
{
    public GameFiles(GameInstall game, string? registryPath = null)
    {
        Game = game;
        RegistryPath = registryPath ?? AppPaths.RegistryTxt;
    }

    public GameInstall Game { get; }
    public string RegistryPath { get; }

    public byte[] ReadBoot() => File.ReadAllBytes(Game.BootConfigPath);

    public byte[]? ReadRegistry() => File.Exists(RegistryPath) ? File.ReadAllBytes(RegistryPath) : null;

    public static string Sha256(byte[]? b) => b == null ? "" : Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    /// <summary>Writes boot.config in place. Refuses to create it and refuses any other path.</summary>
    public void WriteBoot(byte[] bytes)
    {
        string target = Path.GetFullPath(Game.BootConfigPath);
        if (!File.Exists(target))
            throw new InvalidOperationException("boot.config is missing; refusing to create files in SCPSL_Data. Verify the game files in Steam.");
        WriteInPlace(target, bytes, mustExist: true);
    }

    public void WriteRegistry(byte[] bytes)
    {
        string full = Path.GetFullPath(RegistryPath);
        if (full.StartsWith(Path.GetFullPath(Game.Dir), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("registry.txt path points into the game folder; refusing.");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        WriteInPlace(full, bytes, mustExist: false);
    }

    /// <summary>
    /// Overwrites a file's content in place (same file, same ACL, no temp file next to it). A crash in the middle
    /// is covered by the pending-restore marker and the backups.
    /// </summary>
    private static void WriteInPlace(string path, byte[] bytes, bool mustExist)
    {
        if (File.Exists(path))
        {
            var current = File.ReadAllBytes(path);
            if (current.AsSpan().SequenceEqual(bytes)) return;
        }
        var attrs = File.Exists(path) ? File.GetAttributes(path) : FileAttributes.Normal;
        bool readOnly = (attrs & FileAttributes.ReadOnly) != 0;
        if (readOnly) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        try
        {
            using (var fs = OpenForWrite(path, mustExist))
            {
                fs.Position = 0;
                fs.Write(bytes, 0, bytes.Length);
                fs.SetLength(bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            var back = File.ReadAllBytes(path);
            if (!back.AsSpan().SequenceEqual(bytes))
                throw new IOException($"Verification failed after writing {path}.");
        }
        finally
        {
            if (readOnly) File.SetAttributes(path, attrs);
        }
    }

    /// <summary>
    /// Opens a file to rewrite it; a moment's sharing violation (Game priority's task checking boot.config, an antivirus
    /// scan) is waited out.
    /// </summary>
    private static FileStream OpenForWrite(string path, bool mustExist)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, mustExist ? FileMode.Open : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException ex) when (attempt < 20 && (ex.HResult & 0xFFFF) is 32 or 33)
            {
                Thread.Sleep(50);
            }
        }
    }

    // ---- backups ----------------------------------------------------------------------------------

    public sealed class BackupMeta
    {
        public DateTime CreatedUtc { get; set; }
        public string GameDir { get; set; } = "";
        public string BuildId { get; set; } = "";
        public string BuildGuid { get; set; } = "";
        public string BootSha256 { get; set; } = "";
        public string RegistrySha256 { get; set; } = "";
        public bool RegistryExisted { get; set; }
        public string Label { get; set; } = "";
    }

    /// <summary>Backs up the untouched original once (first use).</summary>
    public bool EnsureOriginalBackup()
    {
        string dir = AppPaths.OriginalBackup;
        if (File.Exists(Path.Combine(dir, "boot.config")) && File.Exists(Path.Combine(dir, "meta.json")))
            return false;
        WriteBackup(dir, "original");
        return true;
    }

    public string CreateBackup(string label)
    {
        string dir = Path.Combine(AppPaths.Backups, $"{DateTime.Now:yyyyMMdd-HHmmss}-{label}");
        WriteBackup(dir, label);
        return dir;
    }

    private void WriteBackup(string dir, string label)
    {
        Directory.CreateDirectory(dir);
        var boot = ReadBoot();
        var reg = ReadRegistry();
        File.WriteAllBytes(Path.Combine(dir, "boot.config"), boot);
        if (reg != null) File.WriteAllBytes(Path.Combine(dir, "registry.txt"), reg);
        var meta = new BackupMeta
        {
            CreatedUtc = DateTime.UtcNow,
            GameDir = Game.Dir,
            BuildId = Game.BuildId,
            BuildGuid = BootConfigDocument.Parse(boot).BuildGuid ?? "",
            BootSha256 = Sha256(boot),
            RegistrySha256 = Sha256(reg),
            RegistryExisted = reg != null,
            Label = label,
        };
        Json.WriteFileAtomic(Path.Combine(dir, "meta.json"), Json.Serialize(meta));
    }

    public static BackupMeta? ReadMeta(string dir)
    {
        var p = Path.Combine(dir, "meta.json");
        return File.Exists(p) ? Json.Deserialize<BackupMeta>(File.ReadAllText(p)) : null;
    }

    // ---- registry.txt helpers ----------------------------------------------------------------------

    public GraphicsApi? CurrentApi() => ApiOf(ReadRegistry());

    /// <summary>The graphics API a registry.txt's bytes set (null: not set, the game's default DirectX 11).</summary>
    public static GraphicsApi? ApiOf(byte[]? reg)
    {
        if (reg == null) return null;
        try
        {
            var doc = RegistryTxtDocument.Parse(reg);
            var v = doc.Get(GameSettingsKeys.GraphicsApi) ?? doc.Get(GameSettingsKeys.GraphicsApiLegacy);
            return GraphicsApiExtensions.TryParse(v, out var api) ? api : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>registry.txt bytes with the graphics API set (both keys), starting from <paramref name="baseBytes"/>.</summary>
    public static byte[] WithApi(byte[]? baseBytes, GraphicsApi api)
    {
        var doc = baseBytes == null ? RegistryTxtDocument.Empty() : RegistryTxtDocument.Parse(baseBytes);
        string v = ((int)api).ToString(System.Globalization.CultureInfo.InvariantCulture);
        doc.Set(GameSettingsKeys.GraphicsApiLegacy, v);
        doc.Set(GameSettingsKeys.GraphicsApi, v);
        return doc.ToBytes();
    }
}
