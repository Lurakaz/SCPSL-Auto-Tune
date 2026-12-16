using System.Globalization;
using SLAutoTune.Core.Search;

namespace SLAutoTune.Core.Util;

/// <summary>The words for a run that failed before or while the benchmark ran: where the game got stuck, and the hooks in it.</summary>
public static class FailureText
{
    /// <summary>
    /// Why a client did not join in time, in words: where it was (its log, and whether the benchmark server saw it
    /// connect at all), whether it froze, and the --join-timeout hint only when it may just have been slow.
    /// </summary>
    public static string Join(JoinStage stage, bool reachedServer, bool frozen, bool stalled, TimeSpan quiet, TimeSpan waited)
    {
        var (doing, detail) = stage switch
        {
            JoinStage.Starting => ("starting", "it had not begun to connect to the benchmark server"),
            JoinStage.LoadingMap when !reachedServer => ("connecting", "it had begun, but the benchmark server never saw it arrive"),
            JoinStage.LoadingMap => ("loading the map", (string?)null),
            JoinStage.LoggingIn => ("logging in", "the server checks the login with SCP:SL's central servers"),
            _ => ("joining", "the server let it in, but the benchmark plugin did not see it"),
        };
        var ci = CultureInfo.InvariantCulture;
        if (frozen)
            return string.Create(ci, $"the game froze while {doing}{(detail != null ? $" ({detail})" : "")}: its window stopped responding and its log ") +
                   string.Create(ci, $"had not changed for {quiet.TotalSeconds:0} s");
        string still = stalled ? string.Create(ci, $", and its log had not changed for {quiet.TotalSeconds:0} s") : "";
        // A client still getting somewhere (or waiting for the login servers) may just be slow; one stuck at one point is not.
        string hint = !stalled || stage == JoinStage.LoggingIn ? "; raise the limit with --join-timeout if this PC is just slow" : "";
        return string.Create(ci, $"benchmark did not start: the client did not join within {waited.TotalSeconds:0} s ") +
               $"(it was still {doing}{(detail != null ? ": " + detail : "")}{still}{hint})";
    }

    /// <summary>
    /// What a failed run says about the overlay and capture hooks in the game: the ones the crash went through, else the
    /// ones loaded (those on most PCs of their kind, NVIDIA's overlay, only when the crash went through them). "" when none.
    /// </summary>
    public static string Hooks(RunOutcome o, bool crashed)
    {
        if (o.CrashHooks is { Count: > 0 } inStack)
        {
            string them = inStack.Count == 1 ? "it" : "them";
            string through = string.Join(" and ", inStack.Select(PlayerLogParser.Possessive));
            if (o.CrashOnlyInLayers)
            {
                // Implicit Vulkan layers: in every Vulkan game whether their program runs or not.
                bool one = inStack.Count == 1;
                string off = o.LayersOff is { Count: > 0 } vars && vars.Count >= inStack.Count
                    ? $"set the environment variable{(vars.Count == 1 ? "" : "s")} {string.Join(" and ", vars)} (Windows: \"Edit environment variables for " +
                      "your account\") or uninstall " + them
                    : "uninstall " + them;
                return $" (the crash went through {through}: on Vulkan {(one ? "it loads" : "they load")} into every game as {(one ? "a layer" : "layers")}, " +
                       $"with {(one ? "its program" : "their programs")} closed too; to play SCP:SL on Vulkan, {off})";
            }
            return $" (the crash went through {through}: close {them} or turn {them} off for SCP:SL)";
        }
        var hooks = o.Hooks?.Where(h => !PlayerLogParser.IsCommonHook(h)).ToList();
        if (hooks is not { Count: > 0 }) return "";
        string what = o.Frozen ? "freezes" : crashed ? "crashes" : "failed launches";
        return $" (loaded into the game: {string.Join(", ", hooks)}; overlay and capture hooks are a common cause of {what}: close them if it happens again)";
    }
}
