using System.Text;

namespace SLAutoTune.Core.Config;

/// <summary>
/// A text file held as lines with their original line endings, so that an unedited document
/// serializes back to exactly the bytes it was read from.
/// </summary>
public sealed class TextLines
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public sealed class Line
    {
        public Line(string text, string eol) { Text = text; Eol = eol; }
        public string Text { get; set; }
        /// <summary>"\r\n", "\n", "\r" or "" (last line without newline).</summary>
        public string Eol { get; set; }
    }

    public List<Line> Lines { get; } = new();
    public bool HasBom { get; private set; }

    /// <summary>The line ending used for new lines (most common one in the file, LF if none).</summary>
    public string PreferredEol { get; private set; } = "\n";

    public static TextLines Parse(byte[] bytes)
    {
        var doc = new TextLines();
        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            doc.HasBom = true;
            offset = 3;
        }

        string text;
        try
        {
            text = Utf8NoBom.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("File is not valid UTF-8; refusing to edit it.", ex);
        }

        int crlf = 0, lf = 0, cr = 0;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    doc.Lines.Add(new Line(text[start..i], "\r\n"));
                    crlf++;
                    i++;
                }
                else
                {
                    doc.Lines.Add(new Line(text[start..i], "\r"));
                    cr++;
                }
                start = i + 1;
            }
            else if (c == '\n')
            {
                doc.Lines.Add(new Line(text[start..i], "\n"));
                lf++;
                start = i + 1;
            }
        }
        if (start < text.Length)
            doc.Lines.Add(new Line(text[start..], ""));

        doc.PreferredEol = crlf >= lf && crlf >= cr && crlf > 0 ? "\r\n" : cr > lf ? "\r" : "\n";

        // Guarantee lossless round trip before anyone edits the file.
        var back = doc.ToBytes();
        if (!back.AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("File does not round-trip losslessly; refusing to edit it.");
        return doc;
    }

    public byte[] ToBytes(bool? withBom = null)
    {
        var sb = new StringBuilder();
        foreach (var l in Lines)
        {
            sb.Append(l.Text);
            sb.Append(l.Eol);
        }
        var body = Utf8NoBom.GetBytes(sb.ToString());
        if (!(withBom ?? HasBom))
            return body;
        var result = new byte[body.Length + 3];
        result[0] = 0xEF; result[1] = 0xBB; result[2] = 0xBF;
        body.CopyTo(result, 3);
        return result;
    }

    /// <summary>Appends a line, keeping the file's convention about a trailing newline.</summary>
    public void AppendLine(string text)
    {
        if (Lines.Count == 0)
        {
            Lines.Add(new Line(text, PreferredEol));
            return;
        }
        var last = Lines[^1];
        bool hadTrailingNewline = last.Eol.Length > 0;
        if (last.Eol.Length == 0)
        {
            if (last.Text.Length == 0)
            {
                // A dangling empty "line" cannot exist after parsing, but be defensive.
                last.Text = text;
                return;
            }
            last.Eol = PreferredEol;
        }
        Lines.Add(new Line(text, hadTrailingNewline ? PreferredEol : ""));
    }
}
