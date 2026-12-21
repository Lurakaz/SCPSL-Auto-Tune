using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using SLAutoTune.Core.Util;
using SLAutoTune.UI;

namespace SLAutoTune.Server;

/// <summary>
/// SteamCMD, Valve's command-line installer, for the tool's own copy of the dedicated server: a SteamCMD already on
/// this PC (SLPerf Bench's) is copied, never shared; else it is downloaded from Valve, from several of Valve's
/// addresses, with what went wrong explained. Its output goes to steamcmd.log next to the server.
/// </summary>
public static class SteamCmd
{
    /// <summary>Valve's SteamCMD download (the address its documentation gives first), then other Valve hosts that serve it.</summary>
    private static readonly string[] Urls =
    {
        "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip",
        "https://media.steampowered.com/client/installer/steamcmd.zip",
        "https://cdn.cloudflare.steamstatic.com/client/installer/steamcmd.zip",
    };

    public static string LogPath => Path.Combine(AppPaths.SteamCmdDir, "steamcmd-output.log");

    /// <summary>
    /// Installs or updates app 996560 into <paramref name="serverDir"/> from <paramref name="branch"/> ("" = public).
    /// True when the server is there afterwards and the last try succeeded.
    /// </summary>
    public static async Task<bool> InstallServerAsync(string serverDir, string branch, Func<bool> installed, ConsoleUi ui, CancellationToken ct)
    {
        string? exe = await ExeAsync(ui, ct);
        if (exe == null) return false;
        Directory.CreateDirectory(serverDir);
        var all = new List<string>();
        bool was = installed();
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            // Checking every file takes long: only for a first install, or when a try failed.
            bool validate = !installed() || attempt > 1;
            ui.Info($"SteamCMD: {(installed() ? "updating" : "installing")} the dedicated server{(branch.Length > 0 ? $" (branch {branch})" : "")}" +
                    (attempt > 1 ? $", try {attempt} of 4" : "") + ". This can take several minutes...");
            var (code, lines) = await RunAsync(exe, serverDir, branch, validate, ui, ct);
            all.AddRange(lines);
            // Its "Success!" line, or exit code 0 without an error line (its output can be cut short when redirected).
            if (installed() && (SteamCmdLog.Succeeded(lines, Game.GameInstall.ServerAppId) || (code == 0 && !SteamCmdLog.HasError(lines))))
            {
                ui.Ok(was ? "Dedicated server updated." : "Dedicated server installed.");
                return true;
            }
            var problem = SteamCmdLog.Problem(lines, branch);
            ui.Detail($"steamcmd exit code {code}" + (problem != null ? ": " + problem : ""));
            if (SteamCmdLog.Final(lines)) break;
            if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
        }
        var why = SteamCmdLog.Problem(all, branch);
        ui.Error($"SteamCMD could not {(installed() ? "update" : "install")} the dedicated server." + (why != null ? " " + why : ""));
        ui.Note("Its full output: " + LogPath);
        ui.Note("Easier: install 'SCP: Secret Laboratory Dedicated Server' in Steam (Library, Tools) on the same branch as your game: the tool then uses Steam's copy and downloads nothing.");
        return false;
    }

    private static async Task<(int Code, List<string> Lines)> RunAsync(string exe, string serverDir, string branch, bool validate, ConsoleUi ui, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var args = new List<string> { "+force_install_dir", serverDir, "+login", "anonymous", "+app_update", Game.GameInstall.ServerAppId.ToString(CultureInfo.InvariantCulture) };
        if (branch.Length > 0) { args.Add("-beta"); args.Add(branch); }
        if (validate) args.Add("validate");
        args.Add("+quit");
        foreach (var a in args) psi.ArgumentList.Add(a);
        var lines = new List<string>();
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        using var log = new StreamWriter(new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        // The log keeps no personal details: the install folder's path names the Windows user, for one.
        log.WriteLine(PersonalData.Clean($"==== {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} steamcmd {string.Join(" ", args)}"));
        using var p = new Process { StartInfo = psi };
        void OnLine(string? line)
        {
            if (line == null) return;
            lock (lines)
            {
                lines.Add(line);
                try { log.WriteLine(PersonalData.Clean(line)); } catch { }
            }
            if (SteamCmdLog.Progress(line) is double frac)
                ui.Progress("SteamCMD: " + (SteamCmdLog.Stage(line) ?? "working"), frac, "");
            else if (SteamCmdLog.SelfUpdate(line) is double self)
                ui.Progress("SteamCMD: updating itself", self, "");
            else if (line.Contains("Success!", StringComparison.OrdinalIgnoreCase) || line.Contains("ERROR", StringComparison.Ordinal))
                ui.Detail("steamcmd: " + line.Trim());
        }
        p.OutputDataReceived += (_, e) => OnLine(e.Data);
        p.ErrorDataReceived += (_, e) => OnLine(e.Data);
        try
        {
            p.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            // An antivirus that quarantined steamcmd.exe, for example.
            lines.Add("could not start steamcmd.exe: " + e.Message);
            log.WriteLine(PersonalData.Clean(lines[^1]));
            return (-1, lines);
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(60));
        try
        {
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            lines.Add("steamcmd did not finish within 60 minutes");
        }
        p.WaitForExit();   // the last output lines
        lock (lines) return (p.HasExited ? p.ExitCode : -1, lines.ToList());
    }

    /// <summary>steamcmd.exe in the tool's folder: there already, else copied from a SteamCMD on this PC, else downloaded.</summary>
    private static async Task<string?> ExeAsync(ConsoleUi ui, CancellationToken ct)
    {
        string dir = AppPaths.SteamCmdDir, exe = Path.Combine(dir, "steamcmd.exe");
        if (IsExe(exe)) return exe;
        Directory.CreateDirectory(dir);
        foreach (var other in OtherCopies())
        {
            if (string.Equals(Path.GetFullPath(other).TrimEnd('\\'), Path.GetFullPath(dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsExe(Path.Combine(other, "steamcmd.exe"))) continue;
            try
            {
                CopyFrom(other, dir);
                if (IsExe(exe))
                {
                    ui.Ok($"Using a copy of the SteamCMD already on this PC ({other}): nothing to download.");
                    return exe;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ui.Detail($"copying SteamCMD from {other}: {e.Message}");
            }
        }
        var errors = new List<string>();
        using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20), AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(4) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"SCPSL-Auto-Tune/{App.Version}");
        ui.Info("Downloading SteamCMD, Valve's tool that installs dedicated servers (about 4 MB)...");
        foreach (var url in Urls)
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"the server answered {(int)resp.StatusCode} {resp.ReasonPhrase}", null, resp.StatusCode);
                    byte[] zip = await resp.Content.ReadAsByteArrayAsync(ct);
                    Extract(zip, dir);
                    if (IsExe(exe))
                    {
                        ui.Ok("SteamCMD downloaded" + (url != Urls[0] ? $" (from {new Uri(url).Host})" : "") + ".");
                        return exe;
                    }
                    errors.Add($"{url}: steamcmd.exe was not there after unpacking (an antivirus may have removed it)");
                }
                catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException || (e is TaskCanceledException && !ct.IsCancellationRequested))
                {
                    errors.Add($"{url}: {Explain(e)}");
                    ui.Detail(errors[^1]);
                }
                if (attempt == 1) await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        try
        {
            File.AppendAllLines(LogPath, new[] { $"==== {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} SteamCMD download failed" }
                .Concat(errors).Select(PersonalData.Clean));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        ui.Error("SteamCMD could not be downloaded. " + errors.Last());
        ui.Note("Every try is in " + LogPath + ".");
        ui.Note("Easiest fix: install 'SCP: Secret Laboratory Dedicated Server' in Steam (Library, Tools) on the same branch as your game: " +
                "the tool then uses Steam's copy and needs no SteamCMD. Or download steamcmd.zip yourself (developer.valvesoftware.com/wiki/SteamCMD) " +
                $"and unpack it into {dir}.");
        return null;
    }

    /// <summary>A SteamCMD another tool has (SLPerf Bench's), or Valve's usual folder.</summary>
    private static IEnumerable<string> OtherCopies()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0) yield return Path.Combine(local, "SLPerfBench", "steamcmd");
        yield return @"C:\steamcmd";
    }

    /// <summary>Copies a SteamCMD (the program and its runtime files) without anything of its own: no installs, logins, logs or caches.</summary>
    private static void CopyFrom(string from, string to)
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "steamapps", "config", "userdata", "logs", "dumps", "appcache", "depotcache" };
        foreach (var f in Directory.EnumerateFiles(from, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            string rel = Path.GetRelativePath(from, f);
            int slash = rel.IndexOfAny(new[] { '\\', '/' });
            if (slash > 0 && skip.Contains(rel[..slash])) continue;
            if (rel.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
            string target = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            for (int i = 1; ; i++)
            {
                try
                {
                    File.Copy(f, target, overwrite: true);
                    break;
                }
                catch (IOException) when (i < 5) { Thread.Sleep(1000 * i); }
            }
        }
    }

    /// <summary>Unpacks steamcmd.zip (it must hold steamcmd.exe); a file an antivirus is still scanning is tried again.</summary>
    private static void Extract(byte[] zipBytes, string dir)
    {
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        if (!zip.Entries.Any(e => e.FullName.Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("the download is not SteamCMD (no steamcmd.exe in it)");
        string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            string target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            for (int i = 1; ; i++)
            {
                try
                {
                    entry.ExtractToFile(target, overwrite: true);
                    break;
                }
                catch (IOException) when (i < 6) { Thread.Sleep(1000 * i); }
            }
        }
    }

    private static bool IsExe(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < 100_000) return false;
            using var s = fi.OpenRead();
            return s.ReadByte() == 'M' && s.ReadByte() == 'Z';
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The reason a download failed, with what usually causes it.</summary>
    public static string Explain(Exception e)
    {
        var inner = e;
        while (inner.InnerException != null) inner = inner.InnerException;
        string msg = e.Message + (inner != e && !e.Message.Contains(inner.Message, StringComparison.Ordinal) ? " (" + inner.Message + ")" : "");
        if (e is TaskCanceledException) return "it took too long (timed out)";
        if (inner is System.Security.Authentication.AuthenticationException)
            return msg + ". Something between this PC and the site broke the secure connection: an antivirus that scans HTTPS, a VPN or a proxy";
        if (inner is System.Net.Sockets.SocketException se)
            return se.SocketErrorCode switch
            {
                System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData => msg + ". The site's name could not be looked up (DNS)",
                System.Net.Sockets.SocketError.AccessDenied => msg + ". A firewall blocks the tool from the internet",
                System.Net.Sockets.SocketError.TimedOut or System.Net.Sockets.SocketError.ConnectionRefused or System.Net.Sockets.SocketError.NetworkUnreachable
                    or System.Net.Sockets.SocketError.HostUnreachable => msg + ". The site could not be reached (a firewall, VPN or the network)",
                _ => msg,
            };
        return msg;
    }
}
