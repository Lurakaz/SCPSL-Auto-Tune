using System.Globalization;

namespace SLAutoTune.Core.Util;

/// <summary>
/// One line of the plugin's status.log: <c>&lt;event&gt; [args] | utc=&lt;ISO-8601&gt; qpc=&lt;ticks&gt; qpf=&lt;freq&gt; t=&lt;seconds&gt;</c>.
/// Events: plugin-ok, waiting, joined, scene-spots, scene, scene-error, stand, guard, ready, station, measure-start,
/// physics, measure-end, left, restart, warmup-progress, warmup-end, warn.
/// </summary>
public sealed record StatusLine(string Event, string Args, DateTime? Utc, long? Qpc, long? Qpf, double? ScenarioTime, string Raw)
{
    public const string Separator = " | ";

    public static StatusLine Parse(string raw)
    {
        string line = raw.TrimEnd('\r', '\n');
        string head = line, meta = "";
        int sep = line.LastIndexOf(Separator, StringComparison.Ordinal);
        if (sep >= 0)
        {
            head = line[..sep];
            meta = line[(sep + Separator.Length)..];
        }
        head = head.Trim();
        int sp = head.IndexOf(' ');
        string ev = sp < 0 ? head : head[..sp];
        string args = sp < 0 ? "" : head[(sp + 1)..].Trim();

        DateTime? utc = null;
        long? qpc = null, qpf = null;
        double? t = null;
        foreach (var part in meta.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq], v = part[(eq + 1)..];
            switch (k)
            {
                case "utc":
                    if (DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d))
                        utc = DateTime.SpecifyKind(d, DateTimeKind.Utc);
                    break;
                case "qpc":
                    if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q) && q > 0) qpc = q;
                    break;
                case "qpf":
                    if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) && f > 0) qpf = f;
                    break;
                case "t":
                    if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var ts)) t = ts;
                    break;
            }
        }
        return new StatusLine(ev, args, utc, qpc, qpf, t, line);
    }

    /// <summary>The value of a <c>key=value</c> word in <see cref="Args"/> ("ready bots=20 failed=0 hcz=HczMicroHID scene=..."), or null.</summary>
    public string? Arg(string key)
    {
        foreach (var word in Args.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (word.Length > key.Length && word[key.Length] == '=' && word.StartsWith(key, StringComparison.Ordinal))
                return word[(key.Length + 1)..];
        return null;
    }

    /// <summary><see cref="Arg"/> as a whole number, or null.</summary>
    public int? IntArg(string key)
        => int.TryParse(Arg(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Seconds on the QPC clock (shared by all processes on the machine), if present.</summary>
    public double? QpcSeconds => Qpc is long q && Qpf is long f && f > 0 ? (double)q / f : null;

    public static string Format(string ev, string args, DateTime utc, long qpc, long qpf, double scenarioTime)
    {
        string head = args.Length > 0 ? $"{ev} {args}" : ev;
        return string.Create(CultureInfo.InvariantCulture,
            $"{head}{Separator}utc={utc:O} qpc={qpc} qpf={qpf} t={scenarioTime:0.000}");
    }
}
