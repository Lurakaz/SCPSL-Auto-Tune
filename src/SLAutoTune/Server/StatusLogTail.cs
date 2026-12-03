using System.Diagnostics;
using System.Text;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Server;

/// <summary>Follows the plugin's status.log (append-only) and waits for events.</summary>
public sealed class StatusLogTail
{
    private readonly string _path;
    private long _offset;
    private readonly StringBuilder _partial = new();
    private readonly List<(StatusLine Line, long ToolQpc)> _seen = new();
    /// <summary>Lines read by <see cref="WaitForAsync"/> after the one it returned: the next wait sees them first.</summary>
    private readonly Queue<StatusLine> _unhandled = new();

    /// <param name="fromStart">Read the whole file (true) or only lines appended from now on (false).</param>
    public StatusLogTail(string path, bool fromStart = false)
    {
        _path = path;
        _offset = fromStart || !File.Exists(path) ? 0 : new FileInfo(path).Length;
    }

    public string Path => _path;

    /// <summary>Lines read since construction or the last <see cref="Mark"/>, with the tool's QPC at read time.</summary>
    public IReadOnlyList<(StatusLine Line, long ToolQpc)> Seen => _seen;

    public void Mark() => _seen.Clear();

    public List<StatusLine> ReadNew()
    {
        var result = new List<StatusLine>();
        if (!File.Exists(_path)) return result;
        try
        {
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _offset) _offset = 0; // truncated (new server start)
            if (fs.Length == _offset) return result;
            fs.Position = _offset;
            var buf = new byte[fs.Length - _offset];
            int read = fs.Read(buf, 0, buf.Length);
            _offset += read;
            _partial.Append(Encoding.UTF8.GetString(buf, 0, read));
        }
        catch (IOException)
        {
            return result;
        }
        long now = Stopwatch.GetTimestamp();
        string text = _partial.ToString();
        int lastNl = text.LastIndexOf('\n');
        if (lastNl < 0) return result;
        _partial.Clear();
        _partial.Append(text[(lastNl + 1)..]);
        foreach (var raw in text[..lastNl].Split('\n'))
        {
            var t = raw.TrimEnd('\r');
            if (t.Length == 0) continue;
            var line = StatusLine.Parse(t);
            result.Add(line);
            _seen.Add((line, now));
        }
        return result;
    }

    /// <summary>
    /// Polls until a line matches. Returns null on timeout. <paramref name="onLine"/> sees every line (warnings etc.),
    /// each once: lines that arrived together with the matching one are kept for the next wait, not dropped.
    /// <paramref name="abort"/> lets the caller stop early (e.g. the client process exited).
    /// </summary>
    public async Task<StatusLine?> WaitForAsync(Func<StatusLine, bool> match, TimeSpan timeout, CancellationToken ct,
        Action<StatusLine>? onLine = null, Func<string?>? abort = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var l in ReadNew()) _unhandled.Enqueue(l);
            while (_unhandled.Count > 0)
            {
                var l = _unhandled.Dequeue();
                onLine?.Invoke(l);
                if (match(l)) return l;
            }
            var reason = abort?.Invoke();
            if (reason != null) throw new RunAbortedException(reason);
            await Task.Delay(50, ct);
        }
        return null;
    }
}

public sealed class RunAbortedException : Exception
{
    public RunAbortedException(string message) : base(message) { }
}
