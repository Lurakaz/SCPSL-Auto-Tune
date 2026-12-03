namespace SLAutoTune.Core.Metrics;

public enum MatchStart { Join, Restart }

public enum MatchStop { Round, Manual }

/// <summary>
/// The decisions of a match recording, fed with the game's Player.log as it is read: where the player is, when the
/// recording starts (on joining a server, or at the next round restart) and when it ends (at the end of the round,
/// when the player leaves, when the game closes, or when the player stops it). Times are seconds on one clock.
/// </summary>
public sealed class MatchSession
{
    /// <summary>Left out after a map loads (as in <see cref="RecordAnalysis.Options.SettleSec"/>).</summary>
    public const double SettleSec = 10;

    private readonly List<MatchMark> _marks = new();

    public MatchSession(MatchStart start, MatchStop stop)
    {
        Start = start;
        Stop = stop;
    }

    public MatchStart Start { get; }
    public MatchStop Stop { get; }
    public MatchState State { get; private set; } = MatchState.Menu;
    /// <summary>Where the player was when the recording started.</summary>
    public MatchState StateAtStart { get; private set; } = MatchState.Menu;
    public double? T0 { get; private set; }
    public double? T1 { get; private set; }
    public string Started { get; private set; } = "";
    public string StoppedBy { get; private set; } = "";
    public bool StartedAtRestart { get; private set; }
    public bool EndedAtRestart { get; private set; }
    /// <summary>Until when the map that loaded last is still being built (left out).</summary>
    public double SettledAt { get; private set; } = double.PositiveInfinity;
    /// <summary>Log events from the start of the recording on.</summary>
    public IReadOnlyList<MatchMark> Marks => _marks;
    public bool Recording => T0 != null && T1 == null;
    public bool Done => T1 != null;

    /// <summary>A line the log already had when the game was attached: it only tells where the player is now.</summary>
    public void Replay(string line) => State = MatchLog.Next(State, MatchLog.Classify(line));

    /// <summary>
    /// The lines the log had are read. On a server already: "when you join" starts now (its first seconds are left out
    /// like after any map load); waiting for a round restart, the map is long built. Returns what to tell the player.
    /// </summary>
    public string? ReplayDone(double now)
    {
        if (State != MatchState.InGame || Done) return null;
        bool startNow = T0 == null && Start == MatchStart.Join;
        SettledAt = startNow ? now + SettleSec : now;
        if (!startNow) return null;
        T0 = now;
        StateAtStart = MatchState.InGame;
        Started = "on a server already";
        return "You are on a server: recording.";
    }

    /// <summary>A new line of the log, read at <paramref name="now"/>. Returns what to tell the player, if anything.</summary>
    public string? Line(string line, double now)
    {
        if (Done) return null;
        var e = MatchLog.Classify(line);
        if (e == MatchEvent.None) return null;
        string? say = null;
        if (T0 == null)
        {
            bool trigger = Start == MatchStart.Join ? e == MatchEvent.GameScene : e == MatchEvent.RoundRestart;
            if (trigger)
            {
                T0 = now;
                StateAtStart = State;
                StartedAtRestart = Start == MatchStart.Restart;
                Started = Start == MatchStart.Join ? "on joining a server" : "at a round restart";
                _marks.Add(new MatchMark(now, e));
                say = Start == MatchStart.Join ? "Joined a server: recording." : "Round restart: recording the next round.";
            }
        }
        else
        {
            _marks.Add(new MatchMark(now, e));
            if (Stop == MatchStop.Round && e is MatchEvent.RoundRestart or MatchEvent.MenuScene)
            {
                T1 = now;
                EndedAtRestart = e == MatchEvent.RoundRestart;
                StoppedBy = EndedAtRestart ? "the round ended" : "you left the server";
            }
        }
        var before = State;
        State = MatchLog.Next(State, e);
        if (e == MatchEvent.GameScene || (e == MatchEvent.FastRestartDone && before == MatchState.Loading)) SettledAt = now + SettleSec;
        return say;
    }

    /// <summary>The game closed (or another copy replaced it): ends a recording, else waits for the game again.</summary>
    public void GameGone(double now)
    {
        if (Recording)
        {
            T1 = now;
            StoppedBy = "the game closed";
        }
        else if (T0 == null)
        {
            State = MatchState.Menu;
            SettledAt = double.PositiveInfinity;
        }
    }

    /// <summary>The player stopped it (Enter, Ctrl+C).</summary>
    public void UserStop(double now)
    {
        if (!Recording) return;
        T1 = now;
        StoppedBy = "you stopped it";
    }

    /// <summary>Ends the recording after <paramref name="capSec"/>.</summary>
    public void CheckLimit(double now, double capSec)
    {
        if (Recording && T0 is double t0 && now - t0 >= capSec)
        {
            T1 = t0 + capSec;
            StoppedBy = "the time limit was reached";
        }
    }

    /// <summary>The recording's result.</summary>
    public RecordAnalysis.Summary Analyze(List<double> presents, IReadOnlyList<(double Sec, bool Focused)> focus, string source)
    {
        if (T0 is not double t0 || T1 is not double t1) throw new InvalidOperationException("Nothing was recorded.");
        return RecordAnalysis.Analyze(presents, focus, StateAtStart, _marks, t0, t1, source,
            startedAtRestart: StartedAtRestart, endedAtRestart: EndedAtRestart) with { Start = Started, StoppedBy = StoppedBy };
    }

    public string FramesCsv(List<double> presents, IReadOnlyList<(double Sec, bool Focused)> focus)
        => T0 is double t0 && T1 is double t1 ? RecordAnalysis.FramesCsv(presents, focus, StateAtStart, _marks, t0, t1) : "";
}
