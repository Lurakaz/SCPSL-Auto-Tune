using System.Text;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Follows a log file another program writes (the game's Player.log). Once the file belongs to the attached run of
/// the program (written at or after its start: SCP:SL moves the previous log to Player-prev.log when it starts), the
/// lines already in it come back once as replay, then new lines as they are written. A line still being written is
/// held back until its line break arrives; a file that got shorter is read again from its start, as replay.
/// </summary>
public sealed class LogFollower
{
    private readonly string _path;
    private readonly StringBuilder _partial = new();
    private Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _offset;
    private DateTime _startUtc = DateTime.MinValue;
    private bool _attached;

    public LogFollower(string path) => _path = path;

    public string FilePath => _path;

    /// <summary>The file existed at the last read.</summary>
    public bool Found { get; private set; }

    /// <summary>The lines the file had at the first read have been returned (as replay).</summary>
    public bool Replayed { get; private set; }

    /// <summary>Follows the file for a program run that started at <paramref name="programStart"/> (MinValue: any file).</summary>
    public void Attach(DateTime programStart)
    {
        _startUtc = programStart == DateTime.MinValue ? DateTime.MinValue : programStart.ToUniversalTime();
        _attached = true;
        Restart();
    }

    public void Detach()
    {
        _attached = false;
        Replayed = false;
    }

    private void Restart()
    {
        Replayed = false;
        _offset = 0;
        _partial.Clear();
        _decoder = Encoding.UTF8.GetDecoder();
    }

    /// <summary>New complete lines, each marked as replay (written before the first read) or not.</summary>
    public List<(string Line, bool Replay)> ReadNew()
    {
        var result = new List<(string, bool)>();
        if (!_attached) return result;
        try
        {
            var fi = new FileInfo(_path);
            Found = fi.Exists;
            if (!fi.Exists || (_startUtc != DateTime.MinValue && fi.LastWriteTimeUtc < _startUtc.AddSeconds(-2))) return result;
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _offset) Restart();
            bool replay = !Replayed;
            Replayed = true;
            if (fs.Length == _offset) return result;
            fs.Position = _offset;
            var buf = new byte[fs.Length - _offset];
            int n = 0, r;
            while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
            _offset += n;
            var chars = new char[_decoder.GetCharCount(buf, 0, n)];
            _decoder.GetChars(buf, 0, n, chars, 0);
            _partial.Append(chars);
            string text = _partial.ToString();
            int lastNl = text.LastIndexOf('\n');
            if (lastNl < 0) return result;
            _partial.Clear();
            _partial.Append(text, lastNl + 1, text.Length - lastNl - 1);
            foreach (var raw in text[..lastNl].Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length > 0) result.Add((line, replay));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }
}
