using System.Globalization;
using SLAutoTune.Commands;
using SLAutoTune.Core.Config;
using SLAutoTune.Game;

namespace SLAutoTune.Priority;

/// <summary>
/// The job worker count that goes with a set of only a few cores (the CPU affinity test measures such a set with a count
/// of its own): set in boot.config when Game priority keeps the game on that set, put back when it no longer does.
/// </summary>
public static class CpuWorkers
{
    /// <summary>
    /// Sets job-worker-count to <paramref name="workers"/> for the CPUs of <paramref name="wanted"/> and notes in it the
    /// count to put back (kept from <paramref name="was"/> when it had a count of its own already). The change, or null.
    /// </summary>
    public static string? Set(GameInstall game, GamePrioritySettings wanted, int workers, GamePrioritySettings? was)
    {
        var (change, before) = ApplyService.SetWorkers(game, workers.ToString(CultureInfo.InvariantCulture));
        wanted.CpusWorkers = workers;
        wanted.WorkersBefore = was?.CpusWorkers != null ? was.WorkersBefore ?? "" : before ?? "";
        return change;
    }

    /// <summary>
    /// The game is no longer kept on the CPUs of <paramref name="was"/>: when boot.config still has their job worker
    /// count, puts back the count from before. The change, or null (nothing to put back, or the user changed it since).
    /// </summary>
    public static string? Restore(GameInstall game, GamePrioritySettings was)
    {
        if (was.CpusWorkers is not int w) return null;
        try
        {
            var doc = BootConfigDocument.Parse(File.ReadAllBytes(game.BootConfigPath));
            if (doc.Get(ManagedKeys.JobWorkerCount) != w.ToString(CultureInfo.InvariantCulture)) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        string? before = string.IsNullOrEmpty(was.WorkersBefore) ? null : was.WorkersBefore;
        return ApplyService.SetWorkers(game, before).Change;
    }

    /// <summary>Whether <paramref name="wanted"/> keeps the same CPUs (and so their job worker count) as <paramref name="was"/>.</summary>
    public static bool SameCpus(GamePrioritySettings? was, GamePrioritySettings wanted)
        => was != null && was.CpuMask == wanted.CpuMask;
}
