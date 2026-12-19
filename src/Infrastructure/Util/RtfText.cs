using System.Text;

namespace fuseraft.Infrastructure.Util;

/// <summary>
/// Turns RTF into plain text: paragraphs, tabs, table cells and characters, without fonts, colours, pictures or
/// other destinations. RTF that Outlook made from HTML (<c>\fromhtml</c>) gives back that HTML's text.
/// </summary>
public static class RtfText
{
    private static readonly HashSet<string> SkippedDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "themedata", "colorschememapping", "datastore",
        "latentstyles", "listtable", "listoverridetable", "rsidtbl", "generator", "xmlnstbl", "mmathPr", "fldinst",
        "header", "headerl", "headerr", "headerf", "footer", "footerl", "footerr", "footerf", "footnote", "bkmkstart",
        "bkmkend", "filetbl", "revtbl", "pgdsctbl", "wgrffmtfilter", "nonshppict", "blipuid", "fontemb", "fontfile",
    };

    private sealed class State
    {
        public bool Skip;
        public bool HtmlTag;
        public int UnicodeSkip = 1;
        public State Copy() => (State)MemberwiseClone();
    }

    /// <summary>The text of <paramref name="rtf"/>.</summary>
    public static string Convert(string rtf)
    {
        var (text, fromHtml) = Decode(rtf);
        return fromHtml ? fuseraft.Infrastructure.Plugins.HtmlText.Convert(text).Text : Tidy(text);
    }

    private static (string Text, bool FromHtml) Decode(string rtf)
    {
        var output = new StringBuilder(rtf.Length / 2);
        var stack = new Stack<State>();
        var state = new State();
        var fromHtml = false;
        var inHtmlRtf = false;
        var encoding = Ansi(1252);
        var pendingSkip = 0;
        var bytes = new List<byte>();

        void FlushBytes()
        {
            if (bytes.Count == 0) return;
            if (Emitting()) output.Append(encoding.GetString(bytes.ToArray()));
            bytes.Clear();
        }
        bool Emitting() => !state.Skip && (!fromHtml || state.HtmlTag || !inHtmlRtf);
        void Emit(string s) { FlushBytes(); if (Emitting()) output.Append(s); }

        for (var i = 0; i < rtf.Length; i++)
        {
            var c = rtf[i];
            if (c == '{')
            {
                FlushBytes();
                stack.Push(state);
                state = state.Copy();
                if (i + 2 < rtf.Length && rtf[i + 1] == '\\' && rtf[i + 2] == '*')
                {
                    // An ignorable destination: dropped unless it's HTML that Outlook wrapped in RTF.
                    var j = i + 3;
                    while (j < rtf.Length && rtf[j] == ' ') j++;
                    var word = ReadWord(rtf, j + 1, out _, out _);
                    if (rtf.Length > j && rtf[j] == '\\' && fromHtml && word == "htmltag") state.HtmlTag = true;
                    else state.Skip = true;
                }
                continue;
            }
            if (c == '}')
            {
                FlushBytes();
                if (stack.Count > 0) state = stack.Pop();
                continue;
            }
            if (c == '\r' || c == '\n') continue;
            if (c != '\\')
            {
                if (pendingSkip > 0) { pendingSkip--; continue; }
                FlushBytes();
                if (Emitting()) output.Append(c);
                continue;
            }

            if (i + 1 >= rtf.Length) break;
            var next = rtf[i + 1];
            if (next == '\'' && i + 3 < rtf.Length)
            {
                i += 3;
                if (pendingSkip > 0) { pendingSkip--; continue; }
                if (byte.TryParse(rtf.AsSpan(i - 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) bytes.Add(b);
                continue;
            }
            if (!char.IsAsciiLetter(next))
            {
                i++;
                if (pendingSkip > 0) { pendingSkip--; continue; }
                switch (next)
                {
                    case '\\' or '{' or '}': Emit(next.ToString()); break;
                    case '~': Emit("\u00A0"); break;
                    case '_': Emit("-"); break;
                    case '\r' or '\n': Emit("\n"); break;
                }
                continue;
            }

            var name = ReadWord(rtf, i + 1, out var param, out var end);
            i = end - 1;
            if (pendingSkip > 0 && name != "u") { pendingSkip = 0; }
            if (SkippedDestinations.Contains(name))
            {
                if (name == "pict") Emit(" [image] ");
                FlushBytes();
                state.Skip = true;
                continue;
            }
            switch (name)
            {
                case "fromhtml": fromHtml = true; break;
                case "htmlrtf": FlushBytes(); inHtmlRtf = param != 0; break;
                case "ansicpg" when param is > 0: FlushBytes(); encoding = Ansi(param.Value); break;
                case "uc": state.UnicodeSkip = param ?? 1; break;
                case "u" when param is not null:
                    var code = param.Value < 0 ? param.Value + 65536 : param.Value;
                    Emit(((char)code).ToString());
                    pendingSkip = state.UnicodeSkip;
                    break;
                case "par" or "line" or "sect" or "page": Emit("\n"); break;
                case "row" when !fromHtml: Emit("\n"); break;
                case "tab": Emit("\t"); break;
                case "cell" when !fromHtml: Emit(" | "); break;
                case "emdash": Emit("—"); break;
                case "endash": Emit("–"); break;
                case "bullet": Emit("•"); break;
                case "lquote": Emit("‘"); break;
                case "rquote": Emit("’"); break;
                case "ldblquote": Emit("“"); break;
                case "rdblquote": Emit("”"); break;
            }
        }
        FlushBytes();
        return (output.ToString(), fromHtml);
    }

    // Reads a control word's letters and optional signed number, and the space that may end it.
    private static string ReadWord(string rtf, int start, out int? param, out int end)
    {
        var i = start;
        while (i < rtf.Length && char.IsAsciiLetter(rtf[i])) i++;
        var name = rtf[start..i];
        var numberStart = i;
        if (i < rtf.Length && rtf[i] == '-') i++;
        while (i < rtf.Length && char.IsAsciiDigit(rtf[i])) i++;
        param = i > numberStart && int.TryParse(rtf.AsSpan(numberStart, i - numberStart), out var p) ? p : null;
        if (i < rtf.Length && rtf[i] == ' ') i++;
        end = i;
        return name;
    }

    private static Encoding Ansi(int codePage)
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Encoding.GetEncoding(codePage); }
        catch (ArgumentException) { return CodePagesEncodingProvider.Instance.GetEncoding(1252)!; }
        catch (NotSupportedException) { return CodePagesEncodingProvider.Instance.GetEncoding(1252)!; }
    }

    /// <summary>Lines trimmed, blank runs cut to one blank line.</summary>
    internal static string Tidy(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).ToList();
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0) { if (++blank > 1) continue; }
            else blank = 0;
            sb.Append(line).Append('\n');
        }
        return sb.ToString().Trim();
    }

    private const string Prebuffer =
        "{\\rtf1\\ansi\\mac\\deff0\\deftab720{\\fonttbl;}{\\f0\\fnil \\froman \\fswiss \\fmodern \\fscript \\fdecor MS Sans SerifSymbolArialTimes New RomanCourier" +
        "{\\colortbl\\red0\\green0\\blue0\r\n\\par \\pard\\plain\\f0\\fs20\\b\\i\\u\\tab\\tx";

    /// <summary>Decompresses Outlook's compressed RTF (MS-OXRTFCP: <c>LZFu</c>, or <c>MELA</c> when stored as is).</summary>
    public static byte[] Decompress(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16) throw new InvalidDataException("Compressed RTF is shorter than its header.");
        var compressedSize = BitConverter.ToInt32(data[..4]);
        var rawSize = BitConverter.ToInt32(data[4..8]);
        var kind = BitConverter.ToUInt32(data[8..12]);
        if (rawSize < 0 || rawSize > 64 * 1024 * 1024) throw new InvalidDataException("Compressed RTF has an unlikely size.");
        var end = Math.Min(data.Length, compressedSize + 4);

        if (kind == 0x414C454D) return data[16..Math.Min(data.Length, 16 + rawSize)].ToArray();
        if (kind != 0x75465A4C) throw new InvalidDataException("Compressed RTF has an unknown type.");

        var dictionary = new byte[4096];
        Encoding.ASCII.GetBytes(Prebuffer, dictionary);
        var write = Prebuffer.Length;
        var output = new List<byte>(rawSize);
        var pos = 16;
        while (pos < end)
        {
            var control = data[pos++];
            for (var bit = 0; bit < 8 && pos < end; bit++)
            {
                if ((control & (1 << bit)) == 0)
                {
                    var b = data[pos++];
                    output.Add(b);
                    dictionary[write] = b;
                    write = (write + 1) % 4096;
                    continue;
                }
                if (pos + 1 >= end) return [.. output];
                var reference = (data[pos] << 8) | data[pos + 1];
                pos += 2;
                var offset = reference >> 4;
                var length = (reference & 0xF) + 2;
                if (offset == write) return [.. output];
                for (var k = 0; k < length; k++)
                {
                    var b = dictionary[(offset + k) % 4096];
                    output.Add(b);
                    dictionary[write] = b;
                    write = (write + 1) % 4096;
                }
            }
        }
        return [.. output];
    }
}
