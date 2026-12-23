using System.Diagnostics;
using System.Globalization;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.UI;

/// <summary>
/// Console output: banner, step headers, live run lines (with a running timer), result cards and prompts.
/// Colours and the live timer are only used on a real console; redirected output is plain text, one line per event.
/// Consoles that take 24-bit colour (Windows 10 1703 and later, Windows Terminal) get the <see cref="Theme"/> palette
/// and gradients; others get the 16 console colours. In --json mode human-readable text goes to stderr so stdout
/// carries only the JSON summary.
/// </summary>
public sealed class ConsoleUi : ITunerUi, IDisposable
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    // ---- palette --------------------------------------------------------------------------------------
    public const ConsoleColor Accent = ConsoleColor.Cyan;
    public const ConsoleColor AccentDim = ConsoleColor.DarkCyan;
    public const ConsoleColor Strong = ConsoleColor.White;
    public const ConsoleColor Text = ConsoleColor.Gray;
    public const ConsoleColor Dim = ConsoleColor.DarkGray;
    public const ConsoleColor Good = ConsoleColor.Green;
    public const ConsoleColor Bad = ConsoleColor.Red;
    public const ConsoleColor Neutral = ConsoleColor.Yellow;
    public const ConsoleColor Prompt = ConsoleColor.Magenta;

    private readonly object _lock = new();
    private int _step;
    private Timer? _ticker;
    private string? _inline;          // text of the live run line (no newline written yet)
    private int _inlineLen;
    private DateTime _inlineStart;
    private string _inlineTail = "";
    private string _inlineTailShort = "";   // without the bar, for narrow consoles
    private double? _inlineFrac;            // bar fill of the live line (drawn in colour)
    private string _inlineAfter = "";       // what follows the bar: percentage and time left
    private int _inlineMark;                // length of the marker ("    ► ") at the start of the line
    private string _stage = "";             // what the run is doing (RunStage), before the timer
    private Func<(long Count, double LastSec)>? _stageFrames;   // while it measures: its frames, for a live frame rate
    private LiveRate _rate = new();
    private bool _inlineStatus;             // a Status line: no timer, the text in normal colour
    private string? _statusText;            // the last Status text written as its own line (no live console)

    public bool AssumeYes { get; set; }
    public bool JsonMode { get; set; }
    public bool Verbose { get; set; }
    /// <summary>--no-color or NO_COLOR.</summary>
    public bool NoColor { get; set; }
    /// <summary>--ascii: plain ASCII drawing characters.</summary>
    public bool Ascii { get; set; }
    /// <summary>--basic-color: only the 16 console colours, no 24-bit colour.</summary>
    public bool BasicColor { get; set; }

    private bool? _trueColor;

    /// <summary>24-bit colour escape sequences work here (checked once).</summary>
    public bool TrueColor => _trueColor ??= DetectTrueColor();

    private bool DetectTrueColor()
    {
        if (!UseColor || BasicColor) return false;
        if (ForceTrueColor) return true;
        if (!OperatingSystem.IsWindows())
            return Environment.GetEnvironmentVariable("COLORTERM") is "truecolor" or "24bit";
        // The console must process escape sequences; 24-bit colour arrived in Windows 10 1703 (build 15063).
        if (Environment.GetEnvironmentVariable("WT_SESSION") == null && Environment.OSVersion.Version.Build < 15063) return false;
        return VtWorks;
    }

    private bool? _vt;

    /// <summary>
    /// The console processes escape sequences: turning them on worked, and a harmless one (a colour reset) did not move
    /// the cursor. Consoles that accept the switch but print sequences as text (some emulated or very old ones) get
    /// the 16 colours instead, and the probe is wiped.
    /// </summary>
    private bool VtWorks => _vt ??= ProbeVt();

    private bool ProbeVt()
    {
        if (Redirected || !OperatingSystem.IsWindows()) return false;
        if (!Platform.Native.EnableVirtualTerminal(JsonMode)) return false;
        try
        {
            int before = Console.CursorLeft;
            Out.Write("\u001b[0m");
            Out.Flush();
            int moved = Console.CursorLeft - before;
            if (moved == 0) return true;
            if (moved > 0) Out.Write(new string('\b', moved) + new string(' ', moved) + new string('\b', moved));
            return false;
        }
        catch (Exception) { return false; }
    }

    public Glyphs G => Ascii ? Glyphs.Plain : Glyphs.Fancy;

    private TextWriter Out => JsonMode ? Console.Error : Console.Out;
    private bool Redirected => JsonMode ? Console.IsErrorRedirected : Console.IsOutputRedirected;
    private bool UseColor => !NoColor && (!Redirected || ForceTrueColor);

    /// <summary>FORCE_COLOR=3: 24-bit colour escape sequences even into a file or pipe (for "less -R" and tests).</summary>
    private static bool ForceTrueColor => Environment.GetEnvironmentVariable("FORCE_COLOR") == "3";
    private bool Live => !Redirected;

    /// <summary>Usable line width: the console width (60...110), or 100 when redirected.</summary>
    public int Width
    {
        get
        {
            if (Redirected) return 100;
            try { return Math.Clamp(Console.WindowWidth - 1, 60, 110); } catch { return 100; }
        }
    }

    /// <summary>Last error printed (recorded as the abort reason of a session).</summary>
    public string? LastError { get; private set; }

    // ---- low-level writing ----------------------------------------------------------------------------

    /// <summary>
    /// A piece of text and its look. <see cref="Color"/> is the semantic colour (also what 16-colour consoles show);
    /// <see cref="Fg"/> and <see cref="Bg"/> override it with 24-bit colours where the console has them.
    /// </summary>
    public readonly record struct Span(string Text, ConsoleColor? Color = null, Rgb? Fg = null, Rgb? Bg = null, bool Bold = false, bool Italic = false);

    public static Span S(string text, ConsoleColor? color = null) => new(text, color);

    /// <summary>Text in a 24-bit colour; <paramref name="fallback"/> (or the nearest console colour) elsewhere.</summary>
    public static Span C(string text, Rgb fg, ConsoleColor? fallback = null, bool bold = false, bool italic = false)
        => new(text, fallback ?? fg.Nearest(), fg, null, bold, italic);

    /// <summary>A chip: dark bold text on a coloured background.</summary>
    public static Span Chip(string text, Rgb background) => new(text, ConsoleColor.Black, Theme.Ink, background, true);

    /// <summary>A colour sample ("██").</summary>
    public static Span Swatch(Rgb color, int width = 2) => new(new string('█', width), color.Nearest(), color);

    /// <summary>
    /// <paramref name="text"/> coloured letter by letter along the brand gradient, from <paramref name="t0"/> to
    /// <paramref name="t1"/> (0 = cyan, 1 = violet), darkened by <paramref name="shade"/>.
    /// </summary>
    public static Span[] Gradient(string text, double t0 = 0, double t1 = 1, ConsoleColor fallback = Accent, bool bold = false, double shade = 1)
    {
        var spans = new Span[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            double t = text.Length == 1 ? t0 : t0 + (t1 - t0) * i / (text.Length - 1);
            var c = Theme.BrandAt(t);
            if (shade < 1) c = Theme.Shade(c, shade);
            spans[i] = new Span(text[i].ToString(), fallback, c, null, bold);
        }
        return spans;
    }

    /// <summary>A horizontal rule of <paramref name="count"/> characters fading from <paramref name="from"/> to <paramref name="to"/>.</summary>
    private Span[] Fade(int count, Rgb from, Rgb to, ConsoleColor fallback)
    {
        var spans = new Span[Math.Max(0, count)];
        for (int i = 0; i < spans.Length; i++)
            spans[i] = new Span(G.H, fallback, from.Lerp(to, spans.Length == 1 ? 0 : (double)i / (spans.Length - 1)));
        return spans;
    }

    /// <summary>Writes coloured spans as one line (ends a live run line first).</summary>
    public void Line(params Span[] spans)
    {
        lock (_lock)
        {
            EndInline();
            _progressLabel = null;
            WriteSpans(spans);
            Out.WriteLine();
        }
    }

    private void WriteSpans(IEnumerable<Span> spans)
    {
        bool color = UseColor;
        if (color && TrueColor)
        {
            // One write per line: escape sequences for 24-bit colour, reset after each span.
            var sb = new StringBuilder();
            foreach (var s in spans)
            {
                if (s.Text.Length == 0) continue;
                Rgb? fg = s.Fg ?? (s.Color is ConsoleColor cc ? Theme.Of(cc) : null);
                if (fg == null && s.Bg == null && !s.Bold && !s.Italic)
                {
                    sb.Append(s.Text);
                    continue;
                }
                if (s.Bold) sb.Append("\u001b[1m");
                if (s.Italic) sb.Append("\u001b[3m");
                if (fg is Rgb f) sb.Append("\u001b[38;2;").Append(f.R).Append(';').Append(f.G).Append(';').Append(f.B).Append('m');
                if (s.Bg is Rgb b) sb.Append("\u001b[48;2;").Append(b.R).Append(';').Append(b.G).Append(';').Append(b.B).Append('m');
                sb.Append(s.Text).Append("\u001b[0m");
            }
            Out.Write(sb.ToString());
            return;
        }
        foreach (var s in spans)
        {
            if (s.Text.Length == 0) continue;
            ConsoleColor? fg16 = s.Color ?? s.Fg?.Nearest();
            ConsoleColor? bg16 = s.Bg?.Nearest();
            if (!color || (fg16 == null && bg16 == null))
            {
                Out.Write(s.Text);
                continue;
            }
            var prevF = Console.ForegroundColor;
            var prevB = Console.BackgroundColor;
            if (fg16 is ConsoleColor f16) Console.ForegroundColor = f16;
            if (bg16 is ConsoleColor b16) Console.BackgroundColor = b16;
            Out.Write(s.Text);
            Console.ForegroundColor = prevF;
            Console.BackgroundColor = prevB;
        }
    }

    private void Write(string text, ConsoleColor? color = null) => Line(S(text, color));

    private void EndInline()
    {
        if (_promptOpen)
        {
            // Output from another thread (Ctrl+C) while a question waits: start it on a new line.
            Out.WriteLine();
            _promptOpen = false;
        }
        if (_inline == null) return;
        Out.WriteLine();
        _inline = null;
        _inlineStatus = false;
        StopTicker();
    }

    /// <summary>A question is on screen and waits for input: its line is not finished yet.</summary>
    private bool _promptOpen;

    /// <summary>Cancelled by Ctrl+C: a question that returns afterwards stops the command instead of answering.</summary>
    public CancellationToken Cancellation { get; set; }

    /// <summary>Reads the answer to the question on screen.</summary>
    private string? ReadAnswer()
    {
        lock (_lock) _promptOpen = true;
        string? line = Console.ReadLine();
        lock (_lock) _promptOpen = false;
        Cancellation.ThrowIfCancellationRequested();
        return line;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            EndInline();
        }
    }

    /// <summary>
    /// Flashes the taskbar button, without a sound: a long task is done or needs an answer, and nobody may be watching.
    /// (The tool never makes a sound: nothing here writes the bell character either.)
    /// </summary>
    public void Attention()
    {
        if (!Live || JsonMode) return;
        Platform.Native.FlashConsole();
    }

    // ---- basic messages --------------------------------------------------------------------------------

    public void Plain(string message) => Write(message);

    /// <summary>A plain message, indented by two spaces unless it brings its own indent.</summary>
    public void Info(string message) => Write(message.Length > 0 && !char.IsWhiteSpace(message[0]) ? "  " + message : message, Text);

    /// <summary>Clears the console window and its scrollback; does nothing when the output is redirected.</summary>
    public void ClearScreen()
    {
        if (!Live) return;
        lock (_lock)
        {
            EndInline();
            try
            {
                Console.Clear();
                // Windows Terminal keeps the scrollback after Console.Clear: erase it too.
                if (VtWorks) Out.Write("\u001b[3J");
                Out.Flush();
            }
            catch (IOException) { }
        }
    }

    /// <summary>A note inside a step: "    · message", dim, wrapped.</summary>
    public void Note(string message) => Wrapped("    " + G.Dot + " ", "      ", UiText.Cap(message), Dim);

    /// <summary>The conclusion of a step: "    ► message".</summary>
    public void Outcome(string message)
    {
        var lines = ReportBuilder.Wrap(UiText.Cap(message), Math.Max(20, Width - 6));
        for (int i = 0; i < lines.Count; i++)
            Line(S(i == 0 ? "    " + G.Arrow + " " : "      ", Accent), S(lines[i], Strong));
    }
    public void Detail(string message) { if (Verbose) Write("     " + message, Dim); }
    public void Ok(string message) => Marked(G.Ok, message, Good);
    public void Warn(string message) => Marked("!", message, Neutral);

    public void Error(string message)
    {
        LastError = message;
        Marked(G.Fail, message, Bad);
    }

    /// <summary>"  × message" with the message wrapped under itself.</summary>
    private void Marked(string mark, string message, ConsoleColor color)
    {
        string head = "  " + mark + " ";
        var lines = ReportBuilder.Wrap(UiText.Cap(message), Math.Max(20, Width - head.Length));
        for (int i = 0; i < lines.Count; i++)
            Line(S(i == 0 ? head : new string(' ', head.Length), color), S(lines[i], color));
    }

    public void Blank() => Line();

    /// <summary>"  key          value", the value wrapped under itself when it is long.</summary>
    public void KeyValue(string key, string value, ConsoleColor? valueColor = null, int width = 24)
    {
        string head = "  " + UiText.Cap(key).PadRight(Math.Max(width, key.Length + 2));
        var lines = ReportBuilder.Wrap(UiText.Cap(value), Math.Max(20, Width - head.Length));
        for (int i = 0; i < Math.Max(1, lines.Count); i++)
            Line(S(i == 0 ? head : new string(' ', head.Length), Dim), S(lines.Count == 0 ? "" : lines[i], valueColor ?? Text));
    }

    // ---- headers -----------------------------------------------------------------------------------------

    /// <summary>The logo (brand gradient, the bottom row a shade darker), credits beside it, and the tagline.</summary>
    public void Banner(string subtitle, string? creditsLabel = null, IReadOnlyList<string>? credits = null, string? tagline = null)
    {
        Line();
        var logo = G.Logo;
        int w = logo.Max(r => r.Length);
        for (int i = 0; i < logo.Length; i++)
        {
            var row = logo[i];
            bool last = i == logo.Length - 1 && logo.Length > 1;
            var spans = new List<Span> { S("  ") };
            for (int k = 0; k < row.Length; k++)
            {
                var c = Theme.BrandAt(w <= 1 ? 0 : (double)k / (w - 1));
                // 16 colours: "SCPSL" (its letters end in column 19, "AUTO" starts in 22) white, "AUTO-TUNE" in the accent colour.
                var fallback = Ascii ? Accent : k < 22 ? Strong : last ? AccentDim : Accent;
                spans.Add(new Span(row[k].ToString(), fallback, last ? Theme.Shade(c, 0.62) : c, null, Ascii));
            }
            // Credits in plain text beside the big letters: the label, then one name per row
            // (all on one row with the one-line plain logo). Left out when the console is too narrow.
            if (credits is { Count: > 0 })
            {
                var (text, style, name) = logo.Length == 1
                    ? ($"{creditsLabel}: {string.Join(", ", credits)}", Dim, false)
                    : i == 0 ? (creditsLabel ?? "", Dim, false)
                    : i - 1 < credits.Count ? (credits[i - 1], Text, true) : ("", Text, false);
                if (text.Length > 0 && 2 + row.Length + 5 + text.Length <= Width)
                    spans.Add(name ? C("     " + text, Theme.Shade(Theme.Violet, 0.92), Text) : S("     " + text, style));
            }
            Line(spans.ToArray());
        }
        Line(S("  " + subtitle, Dim));
        if (!string.IsNullOrEmpty(tagline)) Line(S("  " + G.Ok + " ", Good), S(tagline, Accent));
    }

    /// <summary>A thin rule across the console in the brand gradient, darkened.</summary>
    public void Rule(double shade = 0.45)
    {
        var spans = new List<Span> { S("  ") };
        spans.AddRange(Gradient(new string(G.H[0], Math.Max(10, Width - 4)), 0, 1, AccentDim, shade: shade));
        Line(spans.ToArray());
    }

    /// <summary>A double-line box with a title (and an optional right-aligned note), its frame in the brand gradient.</summary>
    public void Title(string text, string? note = null)
    {
        int w = Width - 2;
        string inner = " " + text.ToUpperInvariant() + " ";
        string right = note == null ? "" : " " + note + " ";
        int fill = Math.Max(0, w - 2 - inner.Length - right.Length);
        Line();
        var top = new List<Span> { S("  ") };
        top.AddRange(Gradient(G.DTL + new string(G.DH[0], w - 2) + G.DTR, 0, 1, AccentDim, shade: 0.8));
        Line(top.ToArray());
        Line(S("  "), new Span(G.DV, AccentDim, Theme.Shade(Theme.BrandAt(0), 0.8)), new Span(inner, Strong, null, null, true),
             S(new string(' ', fill)), S(right, Dim), new Span(G.DV, AccentDim, Theme.Shade(Theme.BrandAt(1), 0.8)));
        var bottom = new List<Span> { S("  ") };
        bottom.AddRange(Gradient(G.DBL + new string(G.DH[0], w - 2) + G.DBR, 0, 1, AccentDim, shade: 0.8));
        Line(bottom.ToArray());
        _step = 0;
    }

    /// <summary>A new command in the menu: steps count from 1 again, and its first result says what the strip shows.</summary>
    public void ResetSteps()
    {
        _step = 0;
        _stripExplained = false;
    }

    /// <summary>A main step: "STEP 3 · THREADING MODE ────" with a detail line.</summary>
    public void Phase(string title, string detail)
    {
        _step++;
        string step = $" STEP {_step} ";
        string head = $" {title.ToUpperInvariant()} ";
        int fill = Math.Max(3, Width - 4 - step.Length - head.Length);
        Line();
        var spans = new List<Span> { S("  "), Chip(step, Theme.Cyan), new Span(head, Strong, null, null, true) };
        spans.AddRange(Fade(fill, Theme.Shade(Theme.Periwinkle, 0.75), Theme.Track, AccentDim));
        Line(spans.ToArray());
        if (detail.Length > 0) Wrapped("    ", UiText.Cap(detail), Text);
    }

    /// <summary>A smaller step inside a main step.</summary>
    public void Section(string title, string detail)
    {
        Line();
        Line(S("    " + G.Arrow + " ", Accent), S(title, Strong));
        if (detail.Length > 0) Wrapped("      ", UiText.Cap(detail), Dim);
    }

    /// <summary>A plain heading for result sections ("WHAT WAS TESTED").</summary>
    public void Heading(string text)
    {
        Line();
        var spans = new List<Span> { C("  " + text.ToUpperInvariant() + " ", Theme.Cyan, Accent, bold: true) };
        spans.AddRange(Fade(Math.Max(3, Width - 5 - text.Length), Theme.Shade(Theme.Periwinkle, 0.7), Theme.Track, AccentDim));
        Line(spans.ToArray());
    }

    public void Wrapped(string indent, string text, ConsoleColor? color = null) => Wrapped(indent, null, text, color);

    /// <summary>Word-wrapped text: <paramref name="first"/> before the first line, <paramref name="rest"/> (default: as many spaces) before the others.</summary>
    public void Wrapped(string first, string? rest, string text, ConsoleColor? color = null)
    {
        rest ??= new string(' ', first.Length);
        var lines = ReportBuilder.Wrap(text, Math.Max(20, Width - first.Length));
        for (int i = 0; i < lines.Count; i++)
            Line(S((i == 0 ? first : rest) + lines[i], color));
    }

    /// <summary>
    /// "    Term              its text, wrapped beside it": a labelled line of an explanation, the term in bold and the
    /// text beginning with a capital.
    /// </summary>
    public void Term(string term, string text, ConsoleColor? textColor = null, int width = 18, int indent = 4)
    {
        int w = Math.Max(width, term.Length + 2);
        var lines = ReportBuilder.Wrap(UiText.Cap(text), Math.Max(20, Width - indent - w));
        string pad = new(' ', indent);
        for (int i = 0; i < lines.Count; i++)
            Line(S(pad + (i == 0 ? term : "").PadRight(w), Strong), S(lines[i], textColor ?? Text));
    }

    /// <summary>A bullet point with wrapped continuation lines.</summary>
    public void Bullet(string text, ConsoleColor? color = null) => Wrapped("    " + G.Bullet + " ", "      ", UiText.Cap(text), color ?? Text);

    // ---- cards -------------------------------------------------------------------------------------------

    public static ConsoleColor ToneColor(Tone t) => t switch
    {
        Tone.Good => Good,
        Tone.Bad => Bad,
        Tone.Neutral => Neutral,
        _ => Dim,
    };

    public string ToneMark(Tone t) => t switch
    {
        Tone.Good => G.Up,
        Tone.Bad => G.Fail,
        Tone.Neutral => G.Same,
        _ => G.Dot,
    };

    /// <summary>A boxed card: a coloured title row, then lines of spans (wrapped plain text is fine too).</summary>
    public void Card(string title, Tone tone, IEnumerable<Span[]> rows)
    {
        int w = Width - 2;
        var color = ToneColor(tone);
        var frame = Theme.Shade(Theme.Of(color), 0.62);
        Span B(string t) => new(t, color, frame);
        string chip = " " + title.ToUpperInvariant() + " ";
        Line();
        Line(S("  "), B(G.TL + G.H), Chip(chip, Theme.Of(color)), B(new string(G.H[0], Math.Max(1, w - 3 - chip.Length)) + G.TR));
        foreach (var row in rows)
        {
            var r = CapRow(row);
            int len = r.Sum(x => x.Text.Length);
            var spans = new List<Span> { S("  "), B(G.V + " ") };
            if (len > w - 4)
            {
                // Too long for one row: keep a leading label, wrap the rest under it.
                var label = r.Length > 1 ? r[0] : S("");
                var restSpans = r.Length > 1 ? r.Skip(1).ToArray() : r;
                string text = string.Concat(restSpans.Select(x => x.Text)).Trim();
                var c0 = restSpans.FirstOrDefault(x => x.Color != null).Color ?? Text;
                int avail = Math.Max(10, w - 4 - label.Text.Length);
                var parts = ReportBuilder.Wrap(text, avail);
                for (int i = 0; i < parts.Count; i++)
                {
                    var head = i == 0 ? label : S(new string(' ', label.Text.Length));
                    Line(S("  "), B(G.V + " "), head, S(parts[i].PadRight(avail), c0), B(" " + G.V));
                }
                continue;
            }
            spans.AddRange(r);
            spans.Add(S(new string(' ', w - 4 - len)));
            spans.Add(B(" " + G.V));
            Line(spans.ToArray());
        }
        Line(S("  "), B(G.BL + new string(G.H[0], w - 2) + G.BR));
    }

    /// <summary>
    /// A card row with its text beginning in a capital: a sentence on its own, or the text after a label ("Config   "
    /// then "vulkan w4 m6" stays: a config's name; "Applied  " then "no" becomes "No").
    /// </summary>
    private static Span[] CapRow(Span[] r)
    {
        if (r.Length == 1) return new[] { r[0] with { Text = UiText.Cap(r[0].Text) } };
        if (r.Length >= 2 && r[0].Text.EndsWith(' ') && r[0].Text.Trim().Length > 0)
        {
            var c = (Span[])r.Clone();
            c[1] = c[1] with { Text = UiText.Cap(c[1].Text) };
            return c;
        }
        return r;
    }

    /// <summary>A table with a header row and box lines. Cells wider than the space left are cut with "…".</summary>
    public void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<Span>> rows, IReadOnlyList<bool>? rightAlign = null)
    {
        // Headers and cells begin with a capital ("verdict" → "Verdict"; a config's name like "vulkan w4 m6" stays).
        headers = headers.Select(UiText.Cap).ToList();
        rows = rows.Select(r => (IReadOnlyList<Span>)r.Select(c => c with { Text = UiText.Cap(c.Text) }).ToList()).ToList();
        int n = headers.Count;
        var widths = new int[n];
        for (int i = 0; i < n; i++)
            widths[i] = Math.Max(headers[i].Length, rows.Count == 0 ? 0 : rows.Max(r => i < r.Count ? r[i].Text.Length : 0));
        int total = widths.Sum() + 3 * n + 1;
        int max = Width - 2;
        while (total > max)
        {
            int widest = Array.IndexOf(widths, widths.Max());
            if (widths[widest] <= 8) break;
            widths[widest]--;
            total--;
        }
        string Fit(string s, int w) => s.Length <= w ? s : s[..Math.Max(0, w - G.Ellipsis.Length)] + G.Ellipsis;
        string Pad(string s, int w, bool right) => right ? s.PadLeft(w) : s.PadRight(w);
        bool R(int i) => rightAlign != null && i < rightAlign.Count && rightAlign[i];

        var gridColor = Theme.Shade(Theme.Of(Dim), 0.72);
        Span Grid(string t) => new(t, Dim, gridColor);
        Line(S("  "), Grid(G.TL + string.Join(G.TT, widths.Select(w => new string(G.H[0], w + 2))) + G.TR));
        var head = new List<Span> { S("  "), Grid(G.V) };
        for (int i = 0; i < n; i++) { head.Add(C(" " + Pad(Fit(headers[i], widths[i]), widths[i], R(i)) + " ", Theme.Cyan, Dim)); head.Add(Grid(G.V)); }
        Line(head.ToArray());
        Line(S("  "), Grid(G.LT + string.Join(G.X, widths.Select(w => new string(G.H[0], w + 2))) + G.RT));
        foreach (var r in rows)
        {
            var spans = new List<Span> { S("  "), Grid(G.V) };
            for (int i = 0; i < n; i++)
            {
                var cell = i < r.Count ? r[i] : S("");
                spans.Add(cell with { Text = " " + Pad(Fit(cell.Text, widths[i]), widths[i], R(i)) + " ", Color = cell.Color ?? Text });
                spans.Add(Grid(G.V));
            }
            Line(spans.ToArray());
        }
        Line(S("  "), Grid(G.BL + string.Join(G.BT, widths.Select(w => new string(G.H[0], w + 2))) + G.BR));
    }

    /// <summary>A table of plain strings.</summary>
    public void Table(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
        => Table(headers, rows.Select(r => (IReadOnlyList<Span>)r.Select(c => S(c)).ToList()).ToList());

    /// <summary>A progress bar as coloured spans: the filled part in the brand gradient, the rest a dim track.</summary>
    public Span[] BarSpans(double fraction, int width)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        int full = (int)Math.Round(fraction * width);
        var spans = new List<Span>();
        for (int i = 0; i < full; i++) spans.Add(new Span(G.BarFull, Accent, Theme.BrandAt(width <= 1 ? 0 : (double)i / (width - 1))));
        if (width > full) spans.Add(new Span(string.Concat(Enumerable.Repeat(G.BarEmpty, width - full)), Dim, Theme.Track));
        return spans.ToArray();
    }

    public string Bar(double fraction, int width)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        int full = (int)Math.Round(fraction * width);
        return string.Concat(Enumerable.Repeat(G.BarFull, full)) + string.Concat(Enumerable.Repeat(G.BarEmpty, width - full));
    }

    public static string Eta(TimeSpan? t)
    {
        if (t is not TimeSpan e) return "";
        if (e.TotalMinutes >= 60) return $"~{(int)e.TotalHours} h {e.Minutes:00} min left";
        return $"~{Math.Max(1, (int)Math.Round(e.TotalMinutes))} min left";
    }

    public static ConsoleColor DeltaColor(double pct) => pct >= 1.5 ? Good : pct <= -1.5 ? Bad : Neutral;

    /// <summary>A measured difference's colour: better or worse only beyond its margin of error (<see cref="DeltaColor(double)"/> without one).</summary>
    public static ConsoleColor DeltaColor(double pct, double? margin, ConsoleColor within = Neutral)
        => margin is not double m || m <= 0 ? DeltaColor(pct) : pct > m ? Good : pct < -m ? Bad : within;

    public string DeltaText(double pct) => (pct >= 0.05 ? G.Up : pct <= -0.05 ? G.Down : G.Same) + " " + DecisionRule.Fmt(pct);

    /// <summary>
    /// A difference with its 95% margin drawn around zero, half a percent a cell: "········│··──●──·····" (right of
    /// zero is faster). An arrow stands at an end the difference is beyond; a margin that crosses zero crosses its mark.
    /// </summary>
    public Span[] Strip(double pct, double? margin, ConsoleColor color, int cells)
    {
        const double PerCell = 0.5;
        int zero = cells / 2;
        int Cell(double p) => zero + (int)Math.Round(p / PerCell, MidpointRounding.AwayFromZero);
        int at = Cell(pct), from = Cell(pct - (margin ?? 0)), to = Cell(pct + (margin ?? 0));
        var c24 = Theme.Of(color);
        var track = new Span(G.Track, Dim, Theme.Shade(Theme.Of(Dim), 0.6));
        var spans = new Span[cells];
        for (int i = 0; i < cells; i++)
            spans[i] = i == at ? new Span(G.Filled, color, c24)
                : i == cells - 1 && at >= cells ? new Span(G.Arrow, color, c24)
                : i == 0 && at < 0 ? new Span(G.Left, color, c24)
                : i >= from && i <= to ? new Span(i == zero ? G.X : G.H, color, Theme.Shade(c24, 0.72))
                : i == zero ? new Span(G.V, Text, Theme.Of(Dim))
                : track;
        return spans;
    }

    // ---- runs (ITunerUi) ----------------------------------------------------------------------------------

    /// <summary>What a run line says the run is: "current settings", "5 job workers · round 1/2", "warm-up launch on Vulkan"...</summary>
    private string What(RunProgress p)
    {
        if (p.Role == "warmup") return $"warm-up launch on {p.Config.Api.DisplayName()} (not measured)";
        if (p.Role == "control") return $"check launch: {p.Config.ShortName} (not measured)";
        string what;
        if (p.Role == "baseline" || p.Baseline == null)
        {
            what = p.Phase switch
            {
                "api" or "apitest" => p.Config.Api.DisplayName() + " (baseline)",
                "confirm" => "tuned config",
                "extras-check" => "with the fine-tuning settings",
                "affinity" or "affinity-screen" => "result, every CPU",
                "affinity-test" or "affinity-confirm" or "affinity-test-screen" => "your settings, every CPU",
                "priority" or "priority-screen" => "result, normal priority",
                "priority-test" => "your settings, normal priority",
                "bench" => "A (baseline)",
                Tuner.ScreenPhase => ConfigText.ScreenWords(p.Config),
                _ => "current settings",
            };
            return what;
        }
        what = p.Phase switch
        {
            "confirm" when p.Config.IsStock => "Northwood's stock config",
            "confirm" when p.Config.IsCurrent => "your settings before the tune",
            "confirm" => "rule-based starting config",
            "extras-check" => "without the fine-tuning settings",
            "bench" => "B: " + ConfigText.Change(p.Baseline, p.Config, brief: true),
            _ => ConfigText.Change(p.Baseline, p.Config, brief: true),
        };
        // Round 0: the run before the first round (the screen mode step begins with the candidate).
        return p.Rounds > 1 && p.Round > 0 ? $"{what} {G.Dot} round {p.Round}/{Math.Max(p.Rounds, p.Round)}" : what;
    }

    /// <summary>"    ● " and " 7/9   5 job workers · round 1/2      " of a run line.</summary>
    private (string Mark, string Tail) RunParts(string mark, RunProgress p)
    {
        int w = WhatWidth;
        string what = UiText.Cap(What(p));
        if (p.Attempt > 1) what += " (retry)";
        if (what.Length > w) what = what[..Math.Max(0, w - G.Ellipsis.Length)] + G.Ellipsis;
        string index = p.Role is "warmup" or "control" ? new string(' ', 5) : $"{p.IndexInBlock,2}/{p.BlockTotal,-2}";
        return ($"    {mark} ", $"{index}  {what.PadRight(w)}");
    }

    /// <summary>Room for the run description: the line is 50 characters plus this.</summary>
    private int WhatWidth => Math.Clamp(Width - 50, 24, 44);

    // ---- the window: title and taskbar progress ------------------------------------------------------------

    /// <summary>What the window title names while a task runs ("Quick tune"); null for none. Setting it starts the progress over.</summary>
    public string? TaskTitle
    {
        get => _taskTitle;
        set { _taskTitle = value; _shownFrac = 0; }
    }
    private string? _taskTitle;

    /// <summary>
    /// The furthest the task's progress has shown: when a promising quick round adds a full comparison the estimate of
    /// the runs left grows, and the bar then waits for the runs to catch up instead of going back (the time left still
    /// says the new estimate).
    /// </summary>
    private double _shownFrac;

    /// <summary>
    /// Windows Terminal shows a task's progress in its tab and on the taskbar button (the "ESC ] 9 ; 4" sequence, ended with
    /// "ESC \" rather than the bell character); the classic console has no such thing, so it gets only the title.
    /// </summary>
    private bool TaskbarProgress => Live && !JsonMode && VtWorks && Environment.GetEnvironmentVariable("WT_SESSION") != null;

    /// <summary>The window title (and the taskbar progress) follow the runs: "SCPSL Auto-Tune · Quick tune · 33% · ~32 min left".</summary>
    private void WindowProgress(double frac, TimeSpan? eta)
    {
        if (!Live || JsonMode) return;
        int pct = (int)Math.Round(Math.Clamp(frac, 0, 1) * 100);
        string left = Eta(eta);
        SetTitle($"{App.Name} {G.Dot} {TaskTitle ?? "running"} {G.Dot} {pct}%" + (left.Length > 0 ? $" {G.Dot} {left}" : ""));
        if (TaskbarProgress) Out.Write(string.Create(Ci, $"\u001b]9;4;1;{pct}\u001b\\"));
    }

    /// <summary>The window title back to the program's name and version, and the taskbar progress gone.</summary>
    public void WindowIdle()
    {
        if (!Live || JsonMode) return;
        lock (_lock)
        {
            _shownFrac = 0;
            SetTitle($"{App.Name} {App.Version}");
            if (TaskbarProgress) Out.Write("\u001b]9;4;0;0\u001b\\");
        }
    }

    private static void SetTitle(string title)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Console.Title = title; }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or ArgumentException) { }
    }

    public void RunStarted(RunProgress p)
    {
        lock (_lock)
        {
            EndInline();
            _shownFrac = Math.Max(_shownFrac, p.OverallTotal > 0 ? (double)p.OverallDone / p.OverallTotal : 0);
            _windowShown = "";
            RunProgressText(_shownFrac, p.Eta);
            var (mark, rest) = RunParts(G.Arrow, p);
            string prefix = mark + rest;
            if (!Live)
            {
                Out.WriteLine(prefix + "  Running" + _inlineTail);
                return;
            }
            _inline = prefix;
            _inlineMark = mark.Length;
            // An unmeasured launch is not one of the runs that are counted: nothing advances during it.
            _inlineRun = p.Role is not ("warmup" or "control") && p.Eta is { } eta && p.OverallTotal > p.OverallDone ? (p.OverallDone, p.OverallTotal, eta) : null;
            _inlineStart = DateTime.UtcNow;
            _inlineLen = 0;
            (_stage, _stageFrames) = ("Launch", null);
            DrawInline();
            _ticker = new Timer(_ => { lock (_lock) { if (_inline != null) DrawInline(); } }, null, 1000, 1000);
        }
    }

    /// <summary>The live run's place in the whole session (runs done, runs in all, time left when it started), or null.</summary>
    private (int Done, int Total, TimeSpan Eta)? _inlineRun;
    private string _windowShown = "";

    /// <summary>The bar, the percentage and the time left of the live run line, and the window's title when they changed.</summary>
    private void RunProgressText(double frac, TimeSpan? eta)
    {
        string pct = string.Create(Ci, $"{Math.Min(99, frac * 100),3:0}%"), left = Eta(eta);
        _inlineFrac = frac;
        _inlineTail = $"  {Bar(frac, 10)} {pct}  {left}";
        _inlineTailShort = $"  {pct.Trim()}  {left}";
        _inlineAfter = $" {pct}  {left}";
        if (_windowShown == _inlineAfter) return;
        _windowShown = _inlineAfter;
        WindowProgress(Math.Min(0.99, frac), eta);
    }

    /// <summary>
    /// The bar fills and the time left goes down while a run goes on, by the time a run takes here; the run counts as
    /// done only when it is.
    /// </summary>
    private void AdvanceRun(TimeSpan elapsed)
    {
        if (_inlineRun is not { } r) return;
        double runSec = r.Eta.TotalSeconds / (r.Total - r.Done);
        double part = runSec > 0 ? Math.Min(0.95, elapsed.TotalSeconds / runSec) : 0;
        _shownFrac = Math.Max(_shownFrac, (r.Done + part) / r.Total);
        RunProgressText(_shownFrac, r.Eta - TimeSpan.FromSeconds(runSec * part));
    }

    /// <summary>
    /// What the run on the live line is doing, in one short word ("Joining"); with <paramref name="frames"/> (how many so
    /// far, and when the last one was) its frame rate takes the word's place, a new figure every second.
    /// </summary>
    public void RunStage(string word, Func<(long Count, double LastSec)>? frames = null)
    {
        lock (_lock)
        {
            (_stage, _stageFrames, _rate) = (word, frames, new LiveRate());
            if (_inline != null && !_inlineStatus) DrawInline();
        }
    }

    /// <summary>The live line's stage, as wide as the longest ("Joining", "142 FPS").</summary>
    private Span StageSpan()
    {
        const int Room = 7;
        if (_stageFrames is { } read)
        {
            var (count, last) = read();
            if (_rate.Add(count, last, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency) is double fps)
                return S(string.Create(Ci, $"{fps:0} FPS").PadLeft(Room), Strong);
        }
        return S(_stage.PadRight(Room), Dim);
    }

    private void DrawInline()
    {
        if (_inline == null) return;
        if (_inlineStatus)
        {
            string body = _inlineTailShort;
            int room = Math.Max(0, Width - 1 - _inline.Length);
            if (body.Length > room) body = body[..room];
            Out.Write("\r");
            WriteSpans(new[] { C(_inline, Theme.Cyan, Accent), S(body, Text) });
            int n = _inline.Length + body.Length;
            if (n < _inlineLen) Out.Write(new string(' ', _inlineLen - n));
            _inlineLen = n;
            return;
        }
        var el = DateTime.UtcNow - _inlineStart;
        AdvanceRun(el);
        var stage = StageSpan();
        string clock = string.Create(Ci, $" {(int)el.TotalMinutes}:{el.Seconds:00}");
        string head = _inline + "  " + stage.Text + clock;
        int max = Width;
        int mark = Math.Min(_inlineMark, _inline.Length);
        var spans = new List<Span> { C(_inline[..mark], Theme.Cyan, Accent), S(_inline[mark..], Text), S("  "), stage, S(clock, Dim) };
        int len;
        if (head.Length + _inlineTail.Length <= max && _inlineFrac is double f)
        {
            spans.Add(S("  "));
            spans.AddRange(BarSpans(f, 10));
            spans.Add(S(_inlineAfter, Dim));
            len = head.Length + _inlineTail.Length;
        }
        else
        {
            string text = head + _inlineTailShort;
            if (text.Length > max) text = text[..max];
            spans = new List<Span> { S(text, Dim) };
            len = text.Length;
        }
        Out.Write("\r");
        WriteSpans(spans);
        if (len < _inlineLen) Out.Write(new string(' ', _inlineLen - len));
        _inlineLen = len;
    }

    private void StopTicker()
    {
        _ticker?.Dispose();
        _ticker = null;
        _stageFrames = null;
        _inlineRun = null;
    }

    public void RunFinished(RunProgress p, RunOutcome o, double? provisionalDeltaPct)
    {
        lock (_lock)
        {
            bool replace = _inline != null && Live;
            StopTicker();
            _inline = null;
            if (replace) Out.Write("\r");
            int pad = replace ? _inlineLen : 0;
            var spans = new List<Span>();
            if (!o.Ok && o.Disturbed && o.Stats != null)
            {
                // Measured fine, but slowed down by something outside the game: shown, not counted.
                var (dm, dr) = RunParts(G.Hollow, p);
                spans.Add(S(dm + dr, Neutral));
                spans.Add(S(string.Create(Ci, $"  {o.Stats.AvgFps,6:0.0} FPS  Not counted"), Neutral));
            }
            else if (!o.Ok && (o.FocusLost || o.Disturbed))
            {
                // Not the setting's doing (someone used the PC, another program): measured again, never held against it.
                // (The tuner says it in full under the line.)
                var (dm, dr) = RunParts(G.Hollow, p);
                spans.Add(S(dm + dr, Neutral));
                string why = "  Not counted: " + (o.FocusLost ? "lost focus" + (o.FocusLostTo is string to ? " to " + to : "") : o.FailReason);
                int space = Math.Max(20, Width - dm.Length - dr.Length);
                spans.Add(S(why.Length <= space ? why : why[..(space - G.Ellipsis.Length)] + G.Ellipsis, Neutral));
            }
            else if (!o.Ok)
            {
                var (fm, fr) = RunParts(G.Fail, p);
                spans.Add(S(fm + fr, Bad));
                spans.Add(S("  FAILED: " + o.FailReason, Bad));
            }
            else if (p.Role is "warmup" or "control")
            {
                var st = o.Stats;
                var (mark, rest) = RunParts(G.Hollow, p);
                spans.Add(S(mark + rest, Dim));
                if (st != null) spans.Add(S(string.Create(Ci, $"  {st.AvgFps,6:0.0} FPS  Not counted"), Dim));
            }
            else
            {
                var st = o.Stats!;
                var (mark, rest) = RunParts(G.Filled, p);
                spans.Add(S(mark, provisionalDeltaPct is double d0 ? DeltaColor(d0) : Dim));
                spans.Add(S(rest, Text));
                spans.Add(S(string.Create(Ci, $"  {st.AvgFps,6:0.0} FPS"), Strong));
                spans.Add(provisionalDeltaPct is double d
                    ? S($"  {DeltaText(d),-9}", DeltaColor(d))
                    : S(new string(' ', 11)));
                spans.Add(S(string.Create(Ci, $"  1% low {st.Low1Fps,5:0.0}"), Text));
                if (o.FocusPct < 99.5) spans.Add(S(string.Create(Ci, $"  focus {o.FocusPct:0}%"), Neutral));
                if (Verbose)
                {
                    spans.Add(S(string.Create(Ci, $"  0.1% {st.Low01Fps:0.0}  >50ms {st.Over50Ms}"), Dim));
                    if (o.MainThreadCpuPct is double m) spans.Add(S(string.Create(Ci, $"  main {m:0}%"), Dim));
                    if (o.GpuBusyPct is double g) spans.Add(S(string.Create(Ci, $"  GPU {g:0}%"), Dim));
                }
            }
            int len = spans.Sum(x => x.Text.Length);
            if (pad > len) spans.Add(S(new string(' ', pad - len)));
            WriteSpans(spans);
            Out.WriteLine();
            foreach (var n in o.Notes) { WriteSpans(new[] { S("          " + n, ConsoleColor.DarkYellow) }); Out.WriteLine(); }
        }
    }

    public void ComparisonDone(ComparisonRecord c)
    {
        if (c.Candidates.Count == 0) return;
        // What a row needs besides its label: the marks, the numbers and the widest verdict.
        int others = 8 + (8 + G.PlusMinus.Length + 4 + 4 + 15) + 2 + c.Candidates.Max(x => ConfigText.Verdict(c, x).Word.Length);
        int labelWidth = Math.Clamp(c.Candidates.Max(x => Label(c, x).Length), 12, Math.Clamp(Width - others, 12, 34));
        // The strip where it fits beside the numbers (the widest row decides, so a comparison's strips line up).
        int room = Width - others - labelWidth - 2;
        int cells = c.Candidates.All(x => x.FailReason != null || x.Rounds.Count == 0) ? 0 : room >= 25 ? 25 : room >= 17 ? 17 : 0;
        // What the strip shows, once a session.
        string legend = cells == 0 || _stripExplained ? "" : $"   {G.V} no difference   {G.Filled} measured difference   {G.H} its margin of error   right is faster";
        if (13 + legend.Length > Width) legend = $"   {G.V} none   {G.Filled} measured   {G.H} margin   right is faster";
        Line(S("    " + G.BL + G.H + " ", Dim), S("Result", Dim), S(legend, Dim));
        _stripExplained |= cells > 0;
        foreach (var cand in c.Candidates)
        {
            var (word, tone) = ConfigText.Verdict(c, cand);
            var color = ToneColor(tone);
            string label = UiText.Cap(Label(c, cand));
            if (label.Length > labelWidth) label = label[..(labelWidth - G.Ellipsis.Length)] + G.Ellipsis;
            var spans = new List<Span> { S("      " + ToneMark(tone) + " ", color), S(label.PadRight(labelWidth), Strong) };
            if (cand.FailReason == null && cand.Rounds.Count > 0)
            {
                double low = cand.Decision.MeanLow1Pct;
                var avgColor = DeltaColor(cand.Decision.MeanAvgPct, cand.MarginAvgPct);
                var lowColor = cand.MarginLow1Pct is > 0 ? DeltaColor(low, cand.MarginLow1Pct, Text) : low >= 4 ? Good : low <= -2 ? Bad : Text;
                if (cells > 0)
                {
                    spans.Add(S("  "));
                    spans.AddRange(Strip(cand.Decision.MeanAvgPct, cand.MarginAvgPct, avgColor, cells));
                }
                spans.Add(S($"  {DecisionRule.Fmt(cand.Decision.MeanAvgPct),6}", avgColor));
                // The 95% margin from the session's noise: a difference inside it can be chance.
                spans.Add(S(cand.MarginAvgPct is double m && m > 0 ? (" " + G.PlusMinus + m.ToString("0.0", Ci)).PadRight(G.PlusMinus.Length + 4) : new string(' ', G.PlusMinus.Length + 4), Dim));
                spans.Add(S(" avg", avgColor));
                spans.Add(S($"  {DecisionRule.Fmt(low),6} 1% low", lowColor));
            }
            spans.Add(S("  " + word, color));
            Line(spans.ToArray());
            Wrapped("          ", UiText.Cap(ConfigText.Reason(c, cand)), Dim);
        }
        string outcome = c.Phase switch
        {
            "bench" or "apitest" => "",
            "confirm" or "extras-check" => "",   // the tuner prints the conclusion once it is known
            _ when ConfigText.IsScreen(c.Phase) && c.Candidates.Any(x => ConfigText.Verdict(c, x).Word == "PROMISING") => "a full comparison follows",
            "affinity-screen" or "priority-screen" or "bg-screen" or "spin-screen" or "affinity-test-screen" => "",
            _ when ConfigText.IsInformational(c.Phase) => "",   // informational: the tuner or the command says what it means
            _ when c.Winner != null => "switches to " + ConfigText.Change(c.Baseline, c.Winner),
            Tuner.GameSettingsPhase => "keeps your game settings",
            _ => "keeps " + (c.Candidates.Select(x => ConfigText.Kept(c.Baseline, x.Config)).FirstOrDefault(k => k != null) ?? "the current setting"),
        };
        if (outcome.Length > 0)
        {
            bool changed = c.Winner != null && c.Winner.Hash != c.Baseline.Hash && c.Phase is not ("confirm" or "extras-check");
            Line(S("      " + G.Arrow + " ", Accent), S(UiText.Cap(outcome), changed ? Good : Strong));
        }
    }

    /// <summary>The first result of a session said what its strip shows (see <see cref="Strip"/>).</summary>
    private bool _stripExplained;

    private static string Label(ComparisonRecord c, CandidateResult cand)
    {
        if (!cand.DecisionIsInverted) return ConfigText.Change(c.Baseline, cand.Config, brief: true);
        if (cand.Config.IsStock) return "Tuned vs Northwood stock";
        if (cand.Config.IsCurrent) return "Tuned vs your settings";
        return c.Phase == "extras-check" ? "With vs without fine-tuning" : "Tuned vs rule-based config";
    }

    // ---- progress without runs (shader warm-up) -------------------------------------------------------------

    private string? _progressLabel;
    private int _progressStep = -1;

    /// <summary>
    /// A live progress line for a long step without measured runs (the shader warm-up): redrawn in place with a timer
    /// on a console, one line per 10% when redirected. Any other output ends the line.
    /// </summary>
    public void Progress(string label, double fraction, string detail)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        string prefix = $"    {G.Arrow} {label}";
        string pct = string.Create(Ci, $"{fraction * 100,3:0}%");
        string tail = $"  {Bar(fraction, 10)} {pct}" + (detail.Length > 0 ? "  " + detail : "");
        string tailShort = $"  {pct.Trim()}" + (detail.Length > 0 ? "  " + detail : "");
        string after = $" {pct}" + (detail.Length > 0 ? "  " + detail : "");
        lock (_lock)
        {
            if (!Live)
            {
                int step = (int)(fraction * 10);
                if (label == _progressLabel && step == _progressStep) return;
                _progressLabel = label;
                _progressStep = step;
                Out.WriteLine(prefix + tail);
                return;
            }
            if (_inline != prefix)
            {
                EndInline();
                _inline = prefix;
                _inlineMark = 6;
                _inlineStart = DateTime.UtcNow;
                _inlineLen = 0;
                (_stage, _stageFrames) = ("Running", null);
                _ticker = new Timer(_ => { lock (_lock) { if (_inline != null) DrawInline(); } }, null, 1000, 1000);
            }
            _inlineTail = tail;
            _inlineTailShort = tailShort;
            _inlineFrac = fraction;
            _inlineAfter = after;
            DrawInline();
        }
    }

    /// <summary>
    /// A one-line live status without bar or timer (the match recorder): redrawn in place on a console; without one,
    /// written as a new line only when <paramref name="changeKey"/> (default: the text) changes, so a running clock in
    /// the text doesn't add a line every second. Any other output ends the line.
    /// </summary>
    public void Status(string text, string? changeKey = null)
    {
        lock (_lock)
        {
            string prefix = $"    {G.Arrow} ";
            if (!Live)
            {
                string key = changeKey ?? text;
                if (key == _statusText) return;
                _statusText = key;
                Out.WriteLine(prefix + text);
                return;
            }
            if (_inline == null || !_inlineStatus)
            {
                EndInline();
                _inline = prefix;
                _inlineMark = prefix.Length;
                _inlineStatus = true;
                _inlineLen = 0;
                _inlineFrac = null;
            }
            _inlineTailShort = text;
            DrawInline();
        }
    }

    // ---- prompts -----------------------------------------------------------------------------------------

    /// <summary>
    /// A yes/no question. With --yes the answer is yes, unless <paramref name="ignoreAssumeYes"/> (consent that must be
    /// given by hand); without console input it is the default.
    /// </summary>
    /// <summary>
    /// A yes/no question. With <paramref name="allowBack"/> (only for questions asked before a task changes anything)
    /// and when running from the menu, 0 goes back to the menu (<see cref="BackToMenuException"/>).
    /// </summary>
    public bool AskYesNo(string question, bool defaultYes, bool ignoreAssumeYes = false, bool allowBack = false)
    {
        bool back = CanGoBack(allowBack);
        string hint = (defaultYes ? "[Y/n" : "[y/N") + (back ? ", 0 = back to the menu]" : "]");
        if (AssumeYes && !ignoreAssumeYes)
        {
            QuestionLines(question, S(hint, Dim), S(" yes (--yes)", Prompt));
            return true;
        }
        if (Console.IsInputRedirected)
        {
            QuestionLines(question, S(hint, Dim), S($" {(defaultYes ? "yes" : "no")} (no console input)", Prompt));
            return defaultYes;
        }
        while (true)
        {
            lock (_lock)
            {
                EndInline();
                Out.WriteLine();
                // Wrapped at the console width; the answer goes after the hint on the last line.
                var lines = ReportBuilder.Wrap(question, Math.Max(20, Width - 4 - hint.Length - 2));
                for (int i = 0; i < lines.Count - 1; i++)
                {
                    WriteSpans(new[] { S(i == 0 ? "  ? " : "    ", Prompt), S(lines[i], Strong) });
                    Out.WriteLine();
                }
                WriteSpans(new[] { S(lines.Count == 1 ? "  ? " : "    ", Prompt), S(lines[^1] + " ", Strong), S(hint + " ", Dim) });
            }
            string? line = ReadAnswer();
            if (line == null) return defaultYes;
            line = line.Trim().ToLowerInvariant();
            if (line.Length == 0) return defaultYes;
            if (back && IsBack(line)) throw new BackToMenuException();
            if (line is "y" or "yes" or "j" or "ja" or "e" or "evet") return true;
            if (line is "n" or "no" or "nein" or "h" or "hayir" or "hayır") return false;
        }
    }

    /// <summary>
    /// A yes/no question in the middle of a session, answered with one key (y or n; Enter takes the default). Nobody may
    /// be at the PC, so after <paramref name="wait"/> the default is taken and the session goes on. With --yes the
    /// answer is yes; without console input it is the default.
    /// </summary>
    public bool AskYesNoTimed(string question, bool defaultYes, TimeSpan wait)
    {
        string hint = defaultYes ? "[Y/n]" : "[y/N]";
        if (AssumeYes)
        {
            QuestionLines(question, S(hint, Dim), S(" yes (--yes)", Prompt));
            return true;
        }
        if (Console.IsInputRedirected)
        {
            QuestionLines(question, S(hint, Dim), S($" {(defaultYes ? "yes" : "no")} (no console input)", Prompt));
            return defaultYes;
        }
        string after = $"{hint} ({(defaultYes ? "yes" : "no")} in {(int)Math.Round(wait.TotalSeconds)} s) ";
        lock (_lock)
        {
            EndInline();
            Out.WriteLine();
            var lines = ReportBuilder.Wrap(question, Math.Max(20, Width - 4));
            for (int i = 0; i < lines.Count; i++)
            {
                WriteSpans(new[] { S(i == 0 ? "  ? " : "    ", Prompt), S(lines[i], Strong) });
                Out.WriteLine();
            }
            WriteSpans(new[] { S("    ", Prompt), S(after, Dim) });
            _promptOpen = true;
        }
        Attention();
        bool? answer = null;
        try
        {
            var until = DateTime.UtcNow + wait;
            while (answer == null && DateTime.UtcNow < until)
            {
                Cancellation.ThrowIfCancellationRequested();
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    char c = char.ToLowerInvariant(key.KeyChar);
                    if (key.Key == ConsoleKey.Enter) answer = defaultYes;
                    else if (c is 'y' or 'j' or 'e') answer = true;
                    else if (c is 'n' or 'h') answer = false;
                }
                else
                {
                    Thread.Sleep(50);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // No console to read keys from after all.
        }
        finally
        {
            lock (_lock)
            {
                _promptOpen = false;
                WriteSpans(new[] { S(answer == null ? $"{(defaultYes ? "yes" : "no")} (no answer)" : answer.Value ? "yes" : "no", Prompt) });
                Out.WriteLine();
            }
        }
        return answer ?? defaultYes;
    }

    /// <summary>A question answered without input (--yes, no console): wrapped, with the hint and answer at the end.</summary>
    private void QuestionLines(string question, Span hint, Span answer)
    {
        var lines = ReportBuilder.Wrap(question, Math.Max(20, Width - 4));
        for (int i = 0; i < lines.Count - 1; i++)
            Line(S(i == 0 ? "  ? " : "    ", Prompt), S(lines[i], Strong));
        Line(S(lines.Count == 1 ? "  ? " : "    ", Prompt), S(lines[^1] + " ", Strong), hint, answer);
    }

    /// <summary>
    /// A numbered choice; Enter takes the default (also with --yes or without a console). <paramref name="detail"/> is
    /// a dim line under the question.
    /// </summary>
    public int Choose(string question, IReadOnlyList<(string Label, string Note)> options, int defaultIndex, string? detail = null,
        bool allowBack = false)
    {
        bool back = CanGoBack(allowBack);
        Line();
        Line(S("  ? ", Prompt), S(question, Strong));
        if (detail != null) Wrapped("    ", detail, Dim);
        int lw = options.Max(o => o.Label.Length);
        int kw = options.Count >= 9 ? 2 : 1;
        for (int i = 0; i < options.Count; i++)
        {
            bool d = i == defaultIndex;
            string key = " " + (i + 1).ToString(Ci).PadLeft(kw) + " ";
            Line(S("     "), d ? Chip(key, Theme.Cyan) : S(key, Dim), S("  " + options[i].Label.PadRight(lw + 2), d ? Strong : Text), S(UiText.Cap(options[i].Note), Dim));
        }
        if (back) Line(S("     "), S(" " + "0".PadLeft(kw) + " ", Dim), S("  Back to the menu", Text));
        if (AssumeYes || Console.IsInputRedirected)
        {
            Line(S($"    choice: {defaultIndex + 1} ({options[defaultIndex].Label}){(AssumeYes ? " (--yes)" : " (no console input)")}", Prompt));
            return defaultIndex;
        }
        while (true)
        {
            lock (_lock) { EndInline(); WriteSpans(new[] { S($"    Choice [{defaultIndex + 1}]: ", Prompt) }); }
            string? line = ReadAnswer()?.Trim();
            if (string.IsNullOrEmpty(line)) return defaultIndex;
            if (back && IsBack(line.ToLowerInvariant())) throw new BackToMenuException();
            if (int.TryParse(line, NumberStyles.Integer, Ci, out var k) && k >= 1 && k <= options.Count) return k - 1;
            var byName = options.Select((o, i) => (o, i)).FirstOrDefault(x => x.o.Label.StartsWith(line, StringComparison.OrdinalIgnoreCase));
            if (byName.o.Label != null) return byName.i;
        }
    }

    public string? AskLine(string prompt)
    {
        if (Console.IsInputRedirected) return Console.ReadLine();
        lock (_lock)
        {
            EndInline();
            WriteSpans(new[] { S(prompt, Prompt) });
        }
        return ReadAnswer();
    }

    /// <summary>Running from the menu: questions asked before a task changes anything offer "0 = back to the menu".</summary>
    public bool InMenu { get; set; }

    private bool CanGoBack(bool allowBack) => allowBack && InMenu && !AssumeYes && !Console.IsInputRedirected;

    private static bool IsBack(string answer) => answer is "0" or "b" or "back";

    /// <summary>
    /// The last stop before a task that launches the game, after its plan: Enter starts it, 0 goes back to the menu
    /// (<see cref="BackToMenuException"/>). Only from the menu: the command line runs what was typed, and --yes or
    /// redirected input never stop here.
    /// </summary>
    public void ConfirmStart(string action)
    {
        if (!InMenu || AssumeYes || Console.IsInputRedirected) return;
        while (true)
        {
            lock (_lock)
            {
                EndInline();
                Out.WriteLine();
                WriteSpans(new[] { S($"  {G.Arrow} ", Accent), S($"Press Enter to {action}", Strong), S(", or 0 to go back to the menu: ", Dim) });
            }
            string? line = ReadAnswer();
            // End of input: don't start a long task nobody confirmed.
            if (line == null) throw new BackToMenuException();
            line = line.Trim().ToLowerInvariant();
            if (line.Length == 0 || line is "y" or "yes" or "s" or "start") return;
            if (IsBack(line) || line is "n" or "no" or "q") throw new BackToMenuException();
        }
    }
}

/// <summary>
/// The user chose "back to the menu" at a question asked before a task changed anything. The menu shows itself
/// again; nothing needs undoing.
/// </summary>
public sealed class BackToMenuException : Exception
{
    public BackToMenuException() : base("back to the menu") { }
}
