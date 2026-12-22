namespace SLAutoTune.Core.Metrics;

/// <summary>
/// A frame rate to show while frames are still coming in, from readings of how many there were and when the last one was.
/// Windows hands frame events over in bursts, up to about a second late: counted per second of the clock the rate would jump by
/// a third, counted against the frames' own times it is exact.
/// </summary>
public sealed class LiveRate
{
    /// <summary>Without a new frame for this long the game is not drawing (longer than Windows takes to hand events over).</summary>
    public const double StalledSec = 3;

    private readonly double _windowSec;
    private readonly Queue<(long Count, double At)> _readings = new();
    private (long Count, double At) _last;

    /// <param name="windowSec">The rate is over about this many seconds of frames.</param>
    public LiveRate(double windowSec = 3) => _windowSec = windowSec;

    /// <summary>
    /// Adds a reading: <paramref name="count"/> frames so far, the last at <paramref name="lastFrameSec"/>, read at
    /// <paramref name="nowSec"/> (the same clock). Returns the frame rate, 0 when the game stopped drawing, or null until
    /// there is half a second of frames.
    /// </summary>
    public double? Add(long count, double lastFrameSec, double nowSec)
    {
        if (count <= 0) return null;
        // Fewer frames than before: another counter (a new game, another kind of event). Start over.
        if (_readings.Count > 0 && (count < _last.Count || lastFrameSec < _last.At)) _readings.Clear();
        if (_readings.Count == 0 || count > _last.Count)
        {
            _last = (count, lastFrameSec);
            _readings.Enqueue(_last);
            // Keep one reading at or before the window's start.
            while (_readings.Count > 2 && _readings.ElementAt(1).At <= lastFrameSec - _windowSec) _readings.Dequeue();
        }
        if (nowSec - _last.At > StalledSec) return 0;
        var (n0, t0) = _readings.Peek();
        double sec = _last.At - t0;
        return sec < 0.5 ? null : (_last.Count - n0) / sec;
    }
}
