using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>The game's boot.config reading, Unity rich text for build names, colours, comparison margins.</summary>
public static class BuildNameTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private const string Real = "gfx-enable-gfx-jobs=1\ngfx-threading-mode=3\nwait-for-native-debugger=0\nhdr-display-enabled=0\nbuild-guid=ac0f95fd8a44465eaefbe62740a33b6f\njob-worker-count=3\n";

    public static void All()
    {
        T.Section("boot.config as the game reads it (UnityPlayer parser)");
        T.Run("plain file: every key, first occurrence wins, keys case-insensitive", () =>
        {
            var m = UnityBootReader.Read(B(Real + "JOB-WORKER-COUNT=9\n"));
            T.Eq("3", m["job-worker-count"], "first wins");
            T.Eq("ac0f95fd8a44465eaefbe62740a33b6f", m["BUILD-GUID"], "case-insensitive lookup");
            T.Eq(6, m.Count, "six keys");
        });
        T.Run("value: rest of the line after the first '=', spaces and tabs trimmed, '#' and '<' kept", () =>
        {
            var m = UnityBootReader.Read(B("build-guid = \t<color=#ff0000>Lu=nar</color> # x \t\nk=\n"));
            T.Eq("<color=#ff0000>Lu=nar</color> # x", m["build-guid"], "value");
            T.Eq("", m["k"], "empty value");
        });
        T.Run("a line without '=' (LF) hides the next line from the game", () =>
        {
            var bytes = B("# my tweaks\njob-worker-count=4\nbuild-guid=x\n");
            var m = UnityBootReader.Read(bytes);
            T.True(!m.ContainsKey("job-worker-count"), "job-worker-count is not seen");
            T.Eq("job-worker-count=4", m["# my tweaks"], "it became the comment's value");
            T.Eq("x", m["build-guid"], "the line after is read normally");
            var sw = UnityBootReader.Swallowing(bytes);
            T.Eq(1, sw.Count, "one hiding line");
            T.Eq(1, sw[0].Line, "line 1");
            T.Eq(2, sw[0].HiddenLine, "hides line 2");
            // The tool's own reader sees the key: that is why writes are checked with the game's reader.
            T.Eq("4", BootConfigDocument.Parse(bytes).Get("job-worker-count"), "BootConfigDocument reads it");
            T.Eq(1, UnityBootReader.Mismatches(bytes, new[] { new KeyValuePair<string, string>("job-worker-count", "4") }).Count, "mismatch found");
        });
        T.Run("with CRLF a line without '=' only gets an empty value", () =>
        {
            var bytes = B("# my tweaks\r\njob-worker-count=4\r\n");
            T.Eq("4", UnityBootReader.Read(bytes)["job-worker-count"], "still read");
            T.Eq(0, UnityBootReader.Swallowing(bytes).Count, "nothing hidden");
        });
        T.Run("blank lines, leading spaces, no trailing newline", () =>
        {
            var m = UnityBootReader.Read(B("\n\n   a=1\n\n\tb = 2"));
            T.Eq("1", m["a"], "a");
            T.Eq("2", m["b"], "b");
        });
        T.Run("a byte order mark hides the first key; the tool writes the file without it", () =>
        {
            var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(B(Real)).ToArray();
            T.True(UnityBootReader.HasBom(bom), "detected");
            T.True(!UnityBootReader.Read(bom).ContainsKey("gfx-enable-gfx-jobs"), "the game misses the first key");
            var doc = BootConfigDocument.Parse(bom);
            T.True(doc.HasBom, "document knows");
            T.BytesEq(bom, doc.ToBytes(), "ToBytes keeps the file as it was");
            var fixedBytes = doc.ToBytesForGame();
            T.True(!UnityBootReader.HasBom(fixedBytes), "no mark");
            T.Eq("1", UnityBootReader.Read(fixedBytes)["gfx-enable-gfx-jobs"], "now read");
            T.Eq(null, UnityBootReader.Problem(B(Real)), "Northwood-style file: no problem");
            T.True(UnityBootReader.Problem(B("x\njob-worker-count=4\n")) is string pr && pr.Contains("line 1"), "hiding line reported");
        });
        T.Run("UTF-8 values survive", () =>
        {
            T.Eq("Лунар ✓", UnityBootReader.Get(B("build-guid=Лунар ✓\n"), "build-guid"), "utf-8");
        });

        T.Section("build name (Unity rich text)");
        T.Run("colour names and hex", () =>
        {
            T.True(UnityRichText.TryColor("red", out var r) && r.Hex == "#ff0000", "red");
            T.True(UnityRichText.TryColor("Gray", out var g) && g.Hex == "#808080", "gray = grey");
            T.True(UnityRichText.TryColor("#F80", out var o) && o.Hex == "#ff8800", "#rgb");
            T.True(UnityRichText.TryColor("ff880080", out var a) && a.Hex == "#ff8800", "rrggbbaa, alpha ignored");
            T.True(UnityRichText.TryColor("\"orange\"", out var q) && q.Hex == "#ffa500", "quoted name, Unity UI value");
            T.True(!UnityRichText.TryColor("reddish", out _) && !UnityRichText.TryColor("#12345", out _), "invalid");
            T.Eq(22, UnityRichText.NamedColors.Count, "the 22 Unity rich-text names");
        });
        T.Run("names: allowed and refused", () =>
        {
            T.Eq(null, UnityRichText.NameError("Lunar"), "plain");
            T.Eq(null, UnityRichText.NameError("sudarik007 = #1"), "= and # are fine");
            T.True(UnityRichText.NameError("") != null, "empty");
            T.True(UnityRichText.NameError("a<b") != null && UnityRichText.NameError("a>b") != null, "tag characters");
            T.True(UnityRichText.NameError("a\tb") != null, "tab");
            T.True(UnityRichText.NameError(" a") != null, "leading space");
            T.True(UnityRichText.NameError(new string('x', 49)) != null, "too long");
            T.True(UnityRichText.NameError("hi 😀") != null, "emoji");
        });
        T.Run("compose: solid, plain, bold and italic nest and close in order", () =>
        {
            var solid = new BuildNameDesign { Name = "Lunar", Style = BuildNameStyle.Solid, Color1 = "#ff0000" };
            T.Eq("<color=#ff0000>Lunar</color>", UnityRichText.Compose(solid), "solid");
            T.Eq("Lunar", UnityRichText.Compose(solid with { Style = BuildNameStyle.Plain }), "plain");
            T.Eq("<b><i><color=#ff0000>Lunar</color></i></b>", UnityRichText.Compose(solid with { Bold = true, Italic = true }), "bold italic");
            T.Eq("<b>Lunar</b>", UnityRichText.Compose(solid with { Style = BuildNameStyle.Plain, Bold = true }), "bold plain");
        });
        T.Run("compose: gradient runs per letter, ends exactly on both colours", () =>
        {
            var d = new BuildNameDesign { Name = "ab c", Style = BuildNameStyle.Gradient, Color1 = "#000000", Color2 = "#ffffff" };
            string v = UnityRichText.Compose(d);
            T.Eq("<color=#000000>a</color><color=#808080>b</color><color=#ffffff> c</color>", v, "gradient");
            var segs = UnityRichText.Parse(v);
            T.Eq("ab c", string.Concat(segs.Select(s => s.Text)), "text intact");
            T.Eq(Rgb.Of(0xFFFFFF), segs[^1].Color!.Value, "last colour");
        });
        T.Run("compose: rainbow and one-letter names", () =>
        {
            var d = new BuildNameDesign { Name = "RGB", Style = BuildNameStyle.Rainbow };
            string v = UnityRichText.Compose(d);
            T.True(v.StartsWith("<color=#ff4040>R</color>", StringComparison.Ordinal), "starts red: " + v);
            T.Eq(3, UnityRichText.Parse(v).Count, "three colours");
            T.Eq("<color=#00ff00>x</color>", UnityRichText.Compose(new BuildNameDesign { Name = "x", Style = BuildNameStyle.Gradient, Color1 = "lime", Color2 = "red" }), "one letter");
        });
        T.Run("every composed value is balanced and reads back as the name", () =>
        {
            var rng = new Random(7);
            const string chars = "abcXYZ 0129=#_-.Яж";
            foreach (var style in Enum.GetValues<BuildNameStyle>())
                for (int k = 0; k < 40; k++)
                {
                    int len = rng.Next(1, 20);
                    var name = new string(Enumerable.Range(0, len).Select(_ => chars[rng.Next(chars.Length)]).ToArray()).Trim();
                    if (name.Length == 0) continue;
                    var d = new BuildNameDesign { Name = name, Style = style, Color1 = "#123456", Color2 = "#abcdef", Bold = k % 2 == 0, Italic = k % 3 == 0 };
                    string v = UnityRichText.Compose(d);
                    T.Eq(name, UnityRichText.PlainText(v), $"{style} '{name}'");
                    T.Eq(v.Split("<color=").Length - 1, v.Split("</color>").Length - 1, "color tags balanced");
                    // Written to boot.config, the game reads exactly this value.
                    var doc = BootConfigDocument.Parse(B(Real));
                    doc.Set("build-guid", v);
                    T.Eq(v, UnityBootReader.Get(doc.ToBytes(), "build-guid"), "game reads it");
                }
        });
        T.Run("preview parse: unknown or unclosed tags stay visible", () =>
        {
            var segs = UnityRichText.Parse("<color=red>A</color><foo>B<color=blue>C");
            T.Eq("A<foo>B<color=blue>C", string.Concat(segs.Select(s => s.Text)), "text");
            T.Eq(Rgb.Of(0xFF0000), segs[0].Color!.Value, "A red");
            T.Eq(null, segs[^1].Color, "unclosed colour not applied");
            T.True(UnityRichText.LooksLikeGuid("ac0f95fd8a44465eaefbe62740a33b6f") && !UnityRichText.LooksLikeGuid("Lunar"), "guid check");
        });

        T.Section("colours");
        T.Run("hex, lerp, HSV, nearest console colour", () =>
        {
            T.Eq("#38d9f5", Rgb.Of(0x38D9F5).Hex, "hex");
            T.Eq(Rgb.Of(0x808080), Rgb.Of(0x000000).Lerp(Rgb.Of(0xFFFFFF), 0.5), "lerp");
            T.Eq(Rgb.Of(0xFF0000), Rgb.FromHsv(0, 1, 1), "hsv red");
            T.Eq(Rgb.Of(0x0000FF), Rgb.FromHsv(240, 1, 1), "hsv blue");
            T.Eq(ConsoleColor.Red, Rgb.Of(0xF0484F).Nearest(), "nearest red");
            T.Eq(ConsoleColor.Black, Rgb.Of(0x0B1016).Nearest(), "nearest black");
            T.Eq(Rgb.Of(0x00FF00), Rgb.Along(new[] { Rgb.Of(0xFF0000), Rgb.Of(0x00FF00), Rgb.Of(0x0000FF) }, 0.5), "middle stop");
        });

        T.Section("comparison margins");
        T.Run("A B A B A at 1% noise: about +/-1.8%; more rounds, smaller margin", () =>
        {
            var basePts = new[] { new BaselinePoint(0, 100, 50, 30), new BaselinePoint(200, 100, 50, 30), new BaselinePoint(400, 100, 50, 30) };
            var deltas = new[] { 100.0, 300.0 }.Select((t, i) => Interpolation.Delta(i + 2, t, 102, 51, 30, basePts)).ToList();
            T.Near(1.96 * Math.Sqrt(0.875), SessionNoise.Margin95(deltas, basePts, 1.0), 1e-9, "2 rounds");
            var base4 = Enumerable.Range(0, 5).Select(k => new BaselinePoint(200 * k, 100, 50, 30)).ToList();
            var d4 = Enumerable.Range(0, 4).Select(k => Interpolation.Delta(k, 200 * k + 100, 102, 51, 30, base4)).ToList();
            T.True(SessionNoise.Margin95(d4, base4, 1.0) < SessionNoise.Margin95(deltas, basePts, 1.0), "4 rounds tighter");
            T.True(double.IsNaN(SessionNoise.Margin95(new List<RoundDelta>(), basePts, 1.0)), "no rounds: no margin");
        });
    }
}
