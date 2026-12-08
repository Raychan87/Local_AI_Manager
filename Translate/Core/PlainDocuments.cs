using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Translate;

/// <summary>Wie eine Fundstelle im Satz behandelt wird.</summary>
internal enum InlineKind
{
    /// <summary>Bleibt als Text stehen (z. B. maskierte Zeichen), wird aber nicht weiter zerlegt.</summary>
    Text,
    /// <summary>Platzhalter: wird nicht übersetzt (Code, Adressen, Bilder).</summary>
    Slot,
    /// <summary>Formatierte Stelle: der Inhalt (Gruppe „text“) wird übersetzt, davor und dahinter bleibt.</summary>
    Span,
}

internal sealed record InlineRule(Regex Pattern, InlineKind Kind)
{
    public InlineRule(string pattern, InlineKind kind) : this(new Regex(pattern, RegexOptions.Compiled), kind) { }
}

/// <summary>Ein Absatz in Markern samt dem, was die Marker im Original bedeuten.</summary>
internal sealed record InlineText(string Tagged, SegmentMarkup Markup, List<(string Open, string Close)> Spans, List<string> Slots);

/// <summary>
/// Auszeichnung im Satz (Markdown, AsciiDoc) in Marker übersetzen und zurück: <c>**fett**</c> wird
/// <c>&lt;t1&gt;fett&lt;/t1&gt;</c>, <c>`code`</c> wird <c>&lt;x1/&gt;</c>. Gesucht wird von links; an derselben Stelle
/// gewinnt die zuerst genannte Regel.
/// </summary>
internal sealed class InlineCodec
{
    private readonly InlineRule[] rules;

    public InlineCodec(params InlineRule[] rules) => this.rules = rules;

    /// <summary>Ohne Auszeichnung (reiner Text).</summary>
    public static readonly InlineCodec None = new();

    public InlineText Encode(string text)
    {
        var spans = new List<(string, string)>();
        var slots = new List<string>();
        string tagged = EncodeRange(text, spans, slots);
        var markup = new SegmentMarkup { Spans = spans.Count };
        markup.Slots.AddRange(slots);
        return new InlineText(tagged, markup, spans, slots);
    }

    private string EncodeRange(string s, List<(string, string)> spans, List<string> slots)
    {
        var sb = new StringBuilder();
        int pos = 0;
        while (pos < s.Length)
        {
            Match? best = null;
            InlineRule? rule = null;
            foreach (InlineRule r in rules)
            {
                Match m = r.Pattern.Match(s, pos);
                if (m.Success && m.Length > 0 && (best == null || m.Index < best.Index)) { best = m; rule = r; }
            }
            if (best == null || rule == null) break;
            sb.Append(s, pos, best.Index - pos);
            switch (rule.Kind)
            {
                case InlineKind.Text:
                    sb.Append(best.Value);
                    break;
                case InlineKind.Slot:
                    slots.Add(best.Value);
                    sb.Append(Tags.Slot(slots.Count));
                    break;
                case InlineKind.Span:
                    Group text = best.Groups["text"];
                    spans.Add((s[best.Index..text.Index], s[(text.Index + text.Length)..(best.Index + best.Length)]));
                    int id = spans.Count;
                    sb.Append(Tags.Open(id)).Append(EncodeRange(text.Value, spans, slots)).Append(Tags.Close(id));
                    break;
            }
            pos = best.Index + best.Length;
        }
        sb.Append(s, pos, s.Length - pos);
        return sb.ToString();
    }

    /// <summary>Baum wieder als Text mit der ursprünglichen Auszeichnung.</summary>
    public static string Decode(List<MarkupNode> nodes, InlineText inline, Func<string, string>? escape = null)
    {
        var sb = new StringBuilder();
        void Walk(List<MarkupNode> list)
        {
            foreach (MarkupNode n in list)
            {
                switch (n)
                {
                    case TextNode t: sb.Append(escape != null ? escape(t.Text) : t.Text); break;
                    case SlotNode s: sb.Append(inline.Slots[s.Id - 1]); break;
                    case SpanNode span:
                        sb.Append(inline.Spans[span.Id - 1].Open);
                        Walk(span.Children);
                        sb.Append(inline.Spans[span.Id - 1].Close);
                        break;
                }
            }
        }
        Walk(nodes);
        return sb.ToString();
    }
}

/// <summary>
/// Textdatei als Vorlage aus festen Teilen und Absätzen: Beim Speichern werden die Absätze durch ihre Übersetzung
/// ersetzt, alles andere (Leerzeilen, Code, Tabellenstriche, Listenzeichen) bleibt Zeichen für Zeichen.
/// Zeichensatz und Zeilenenden bleiben wie im Original; Dateien ohne Unicode-Kennung, die kein gültiges UTF-8 sind,
/// werden als Windows-1252 gelesen und als UTF-8 (mit Kennung) gespeichert, weil die Übersetzung Zeichen enthalten kann,
/// die es dort nicht gibt.
/// </summary>
internal abstract class TemplateDocument : TextDocument
{
    private sealed record Piece(string? Literal, TextSegment? Segment, InlineText? Inline, string Continuation, Func<string, string>? Escape);

    private readonly List<Piece> pieces = new();
    private readonly Encoding encoding;
    private readonly string newline;

    protected TemplateDocument(string path) : base(path)
    {
        (string text, encoding) = ReadText(path);
        newline = text.Contains("\r\n") ? "\r\n" : "\n";
        Parse(text.Replace("\r\n", "\n").Replace('\r', '\n'));
    }

    /// <summary>Text (Zeilenenden „\n“) in feste Teile und Absätze zerlegen.</summary>
    protected abstract void Parse(string text);

    protected void Literal(string text)
    {
        if (text.Length > 0) pieces.Add(new Piece(text, null, null, "", null));
    }

    /// <summary>
    /// Absatz anlegen. Ohne Buchstaben bleibt er fester Text. Mehrzeilige Absätze: jede weitere Zeile der Übersetzung
    /// bekommt <paramref name="continuation"/> vorangestellt (z. B. „&gt; “ im Zitat, Einrückung in Listen).
    /// </summary>
    protected void Segment(string text, InlineCodec codec, string continuation = "", Func<string, string>? escape = null)
    {
        // Leerraum am Rand bleibt fest stehen, übersetzt wird nur der Inhalt
        int start = 0, end = text.Length;
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        Literal(text[..start]);
        string content = text[start..end];
        if (HasLetters(content))
        {
            InlineText inline = codec.Encode(content);
            if (HasLetters(Tags.Strip(inline.Tagged)))
            {
                TextSegment segment = AddSegment(inline.Tagged, inline.Markup);
                pieces.Add(new Piece(null, segment, inline, continuation, escape));
            }
            else Literal(content);
        }
        else Literal(content);
        Literal(text[end..]);
    }

    protected override void Write(Stream output)
    {
        var sb = new StringBuilder();
        foreach (Piece p in pieces)
        {
            if (p.Literal != null) { sb.Append(p.Literal); continue; }
            string text = InlineCodec.Decode(p.Segment!.Result(), p.Inline!, p.Escape);
            sb.Append(text.Replace("\n", "\n" + p.Continuation));
        }
        string result = newline == "\n" ? sb.ToString() : sb.ToString().Replace("\n", newline);
        byte[] preamble = encoding.GetPreamble();
        output.Write(preamble);
        output.Write(encoding.GetBytes(result));
    }

    private static (string Text, Encoding Encoding) ReadText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) return (Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true));
        if (bytes is [0xFF, 0xFE, ..]) return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(false, true));
        if (bytes is [0xFE, 0xFF, ..]) return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), new UnicodeEncoding(true, true));
        try { return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false)); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return (Encoding.GetEncoding(1252).GetString(bytes), new UTF8Encoding(true));
        }
    }

    protected static bool Blank(string line) => line.Trim().Length == 0;

    /// <summary>Führender Leerraum einer Zeile.</summary>
    protected static string Indent(string line) => line[..(line.Length - line.TrimStart().Length)];
}

/// <summary>
/// Reiner Text: Absätze sind durch Leerzeilen getrennt; Zeilenumbrüche im Absatz bleiben. Zeilen nur aus Zeichen wie
/// „=====“ oder „-----“ (Unterstreichungen, Trennlinien) bleiben fest.
/// </summary>
internal sealed class PlainTextDocument : TemplateDocument
{
    public PlainTextDocument(string path) : base(path) { }

    private static bool Fixed(string line) => Blank(line) || !line.Any(char.IsLetterOrDigit);

    protected override void Parse(string text)
    {
        string[] lines = text.Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            string nl = i < lines.Length - 1 ? "\n" : "";
            if (Fixed(lines[i])) { Literal(lines[i] + nl); i++; continue; }
            int j = i;
            while (j + 1 < lines.Length && !Fixed(lines[j + 1])) j++;
            string continuation = j > i ? Indent(lines[i + 1]) : "";
            string content = string.Join("\n", lines[i..(j + 1)].Select((l, k) => k == 0 ? l.TrimEnd() : l.Trim()));
            Segment(content, InlineCodec.None, continuation);
            Literal(j < lines.Length - 1 ? "\n" : "");
            i = j + 1;
        }
    }
}

/// <summary>
/// Markdown: übersetzt werden Überschriften, Absätze, Listen, Zitate und Tabellenzellen. Unverändert bleiben
/// Front Matter, Codeblöcke, HTML-Blöcke, Linkverweise, Trennlinien und im Satz Code, Adressen, Bilder und HTML.
/// Hervorhebungen und Linktexte werden mit übersetzt (als Marker).
/// </summary>
internal sealed class MarkdownDocument : TemplateDocument
{
    private static readonly InlineCodec Inline = new(
        new InlineRule(@"\\[\\`*_{}\[\]()#+\-.!|<>~]", InlineKind.Text),
        new InlineRule(@"&[A-Za-z0-9#]+;", InlineKind.Text),
        new InlineRule(@"(`+).+?\1", InlineKind.Slot),
        new InlineRule(@"\[\^[^\]]+\]", InlineKind.Slot),
        new InlineRule(@"!\[[^\]]*\]\([^)]*\)|!\[[^\]]*\]\[[^\]]*\]", InlineKind.Slot),
        new InlineRule(@"<(?:https?|ftp|mailto):[^>\s]+>|<[^@\s>]+@[^@\s>]+>", InlineKind.Slot),
        new InlineRule(@"</?[A-Za-z][A-Za-z0-9-]*(?:\s[^>]*)?/?>|<!--.*?-->", InlineKind.Slot),
        new InlineRule(@"\[(?<text>[^\]]+)\](?:\([^)\s]*(?:\s+""[^""]*"")?\)|\[[^\]]*\])", InlineKind.Span),
        new InlineRule(@"\bhttps?://[^\s<>()\[\]]+[^\s<>()\[\].,;:!?""']", InlineKind.Slot),
        new InlineRule(@"\{[#.][^}]*\}", InlineKind.Slot),
        new InlineRule(@"\*\*(?<text>[^\s*](?:.*?[^\s*])?)\*\*", InlineKind.Span),
        new InlineRule(@"(?<![\w_])__(?<text>[^\s_](?:.*?[^\s_])?)__(?![\w_])", InlineKind.Span),
        new InlineRule(@"~~(?<text>[^\s~](?:.*?[^\s~])?)~~", InlineKind.Span),
        new InlineRule(@"\*(?<text>[^\s*](?:[^*]*?[^\s*])?)\*", InlineKind.Span),
        new InlineRule(@"(?<![\w_])_(?<text>[^\s_](?:[^_]*?[^\s_])?)_(?![\w_])", InlineKind.Span));

    private static readonly Regex Fence = new(@"^(\s{0,3}(?:>\s?)*\s*)(`{3,}|~{3,})");
    private static readonly Regex Heading = new(@"^(\s{0,3}(?:>\s?)*\s{0,3}#{1,6}[ \t]+)(.*?)([ \t]+#+[ \t]*)?$");
    private static readonly Regex Rule = new(@"^\s{0,3}(?:>\s?)*\s*([-*_])(?:\s*\1){2,}\s*$");
    private static readonly Regex Setext = new(@"^\s{0,3}(?:=+|-+)\s*$");
    private static readonly Regex LinkDefinition = new(@"^\s{0,3}\[[^\]^][^\]]*\]:\s*\S");
    private static readonly Regex HtmlBlock = new(@"^\s{0,3}<(?:/?[A-Za-z][\w-]*(?:\s|/?>|$)|!--)");
    private static readonly Regex Prefix = new(@"^(\s*(?:>\s?)*\s*(?:(?:[-*+]|\d{1,9}[.)])\s+(?:\[[ xX]\]\s+)?|\[\^[^\]]+\]:\s*)?)");
    private static readonly Regex ListStart = new(@"^\s*(?:>\s?)*\s*(?:[-*+]|\d{1,9}[.)])\s+");
    private static readonly Regex QuotePart = new(@"^\s*(?:>\s?)+");
    private static readonly Regex TableDelimiter = new(@"^\s*\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)*\|?\s*$");

    public MarkdownDocument(string path) : base(path) { }

    protected override void Parse(string text)
    {
        string[] lines = text.Split('\n');
        int n = lines.Length, i = 0;
        string Nl(int k) => k < n - 1 ? "\n" : "";
        void Verbatim(int from, int to) { for (int k = from; k <= to && k < n; k++) Literal(lines[k] + Nl(k)); }

        // Front Matter (YAML/TOML) am Anfang
        if (n > 0 && (lines[0].TrimEnd() is "---" or "+++"))
        {
            string marker = lines[0].TrimEnd();
            int end = Array.FindIndex(lines, 1, l => l.TrimEnd() == marker || l.TrimEnd() == "...");
            if (end > 0) { Verbatim(0, end); i = end + 1; }
        }

        bool lastWasList = false;
        while (i < n)
        {
            string line = lines[i];
            if (Blank(line)) { Literal(line + Nl(i)); i++; continue; }

            Match fence = Fence.Match(line);
            if (fence.Success)
            {
                string mark = fence.Groups[2].Value;
                int end = i + 1;
                while (end < n && !lines[end].TrimStart(' ', '>', '\t').StartsWith(mark[..3], StringComparison.Ordinal)) end++;
                Verbatim(i, end);
                i = end + 1;
                continue;
            }
            if (HtmlBlock.IsMatch(line))
            {
                int end = i;
                if (line.TrimStart().StartsWith("<!--", StringComparison.Ordinal))
                    while (end < n - 1 && !lines[end].Contains("-->")) end++;
                else
                    while (end < n - 1 && !Blank(lines[end + 1])) end++;
                Verbatim(i, end);
                i = end + 1;
                continue;
            }
            // Eingerückter Code: nach einer Leerzeile, nicht innerhalb einer Liste
            if ((line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t')) && (i == 0 || Blank(lines[i - 1])) && !lastWasList)
            {
                int end = i;
                while (end + 1 < n && (Blank(lines[end + 1]) || lines[end + 1].StartsWith("    ", StringComparison.Ordinal) || lines[end + 1].StartsWith('\t'))) end++;
                while (end > i && Blank(lines[end])) end--;
                Verbatim(i, end);
                i = end + 1;
                continue;
            }
            if (Rule.IsMatch(line) || LinkDefinition.IsMatch(line)) { Literal(line + Nl(i)); i++; continue; }
            if (line.Contains('|') && i + 1 < n && TableDelimiter.IsMatch(lines[i + 1]) && lines[i + 1].Contains('-'))
            {
                TableRow(line);
                Literal(Nl(i) + lines[i + 1] + Nl(i + 1));
                i += 2;
                while (i < n && !Blank(lines[i]) && lines[i].Contains('|'))
                {
                    TableRow(lines[i]);
                    Literal(Nl(i));
                    i++;
                }
                lastWasList = false;
                continue;
            }
            Match heading = Heading.Match(line);
            if (heading.Success)
            {
                Literal(heading.Groups[1].Value);
                Segment(heading.Groups[2].Value, Inline);
                Literal(heading.Groups[3].Value + Nl(i));
                i++;
                lastWasList = false;
                continue;
            }

            // Absatz, Listenpunkt oder Zitat: Vorspann fest, Inhalt samt Folgezeilen als ein Absatz
            string prefix = Prefix.Match(line).Groups[1].Value;
            bool isList = ListStart.IsMatch(line);
            var content = new List<string> { line[prefix.Length..].TrimEnd() };
            string? continuation = null;
            int j = i + 1;
            while (j < n && !Blank(lines[j]) && !StartsBlock(lines[j]))
            {
                string cont = lines[j];
                string contPrefix = QuotePart.Match(cont).Value;
                contPrefix += Indent(cont[contPrefix.Length..]);
                continuation ??= contPrefix;
                content.Add(cont[contPrefix.Length..].TrimEnd());
                j++;
            }
            if (continuation == null)
            {
                string quote = QuotePart.Match(prefix).Value;
                continuation = quote + (isList ? new string(' ', prefix.Length - quote.Length) : "");
            }
            Literal(prefix);
            Segment(string.Join("\n", content), Inline, continuation);
            Literal(Nl(j - 1));
            lastWasList = isList || (lastWasList && line.StartsWith(' '));
            i = j;
        }
    }

    /// <summary>Beginnt mit dieser Zeile ein neuer Block (dann endet der laufende Absatz)?</summary>
    private static bool StartsBlock(string line) =>
        ListStart.IsMatch(line) || Heading.IsMatch(line) || Fence.IsMatch(line) || Rule.IsMatch(line) || Setext.IsMatch(line)
        || HtmlBlock.IsMatch(line) || LinkDefinition.IsMatch(line) || line.TrimStart().StartsWith("[^", StringComparison.Ordinal);

    /// <summary>Tabellenzeile: jede Zelle ein Absatz, die Striche bleiben (in der Übersetzung wird „|“ maskiert).</summary>
    private void TableRow(string line)
    {
        foreach ((string part, bool cell) in SplitCells(line))
        {
            if (cell) Segment(part, Inline, "", t => t.Replace("|", "\\|"));
            else Literal(part);
        }
    }

    /// <summary>Zeile an „|“ teilen (nicht in Code und nicht maskiert): abwechselnd Strich und Zelle.</summary>
    private static IEnumerable<(string Part, bool Cell)> SplitCells(string line)
    {
        var cell = new StringBuilder();
        bool inCode = false;
        for (int k = 0; k < line.Length; k++)
        {
            char c = line[k];
            if (c == '\\' && k + 1 < line.Length) { cell.Append(c).Append(line[++k]); continue; }
            if (c == '`') inCode = !inCode;
            if (c == '|' && !inCode)
            {
                yield return (cell.ToString(), true);
                cell.Clear();
                yield return ("|", false);
                continue;
            }
            cell.Append(c);
        }
        if (cell.Length > 0) yield return (cell.ToString(), true);
    }
}

/// <summary>
/// AsciiDoc: übersetzt werden Titel, Überschriften, Absätze, Listen, Blocktitel, Hinweise und Tabellenzellen.
/// Unverändert bleiben Attribute, Kommentare, Code-, Literal- und Durchreich-Blöcke, Block-Makros (Bilder, include)
/// und im Satz Code, Attributverweise, Makros und Adressen. Hervorhebungen, Linktexte und Fußnoten werden mit übersetzt.
/// </summary>
internal sealed class AsciiDocDocument : TemplateDocument
{
    private static readonly InlineCodec Inline = new(
        new InlineRule(@"\\[*_`#{+\[<^~]", InlineKind.Text),
        new InlineRule(@"&[A-Za-z0-9#]+;", InlineKind.Text),
        new InlineRule(@"\+\+\+.*?\+\+\+|pass:[a-z,]*\[.*?\]|(?<![\w+])\+[^\s+](?:[^+]*?[^\s+])?\+(?![\w+])", InlineKind.Slot),
        new InlineRule(@"``.+?``|(?<![\w`])`[^\s`](?:[^`]*?[^\s`])?`(?![\w`])", InlineKind.Slot),
        new InlineRule(@"\{[\w-]+\}", InlineKind.Slot),
        new InlineRule(@"\[\[[^\]]+\]\]|\(\(\(.*?\)\)\)", InlineKind.Slot),
        new InlineRule(@"(?:link|xref|mailto):[^\s\[]+\[(?<text>[^\]]+)\]", InlineKind.Span),
        new InlineRule(@"\b(?:https?|ftp|irc):[^\s\[]+\[(?<text>[^\]]+)\]", InlineKind.Span),
        new InlineRule(@"footnote:[\w-]*\[(?<text>[^\]]+)\]", InlineKind.Span),
        new InlineRule(@"<<[^,>]+,\s*(?<text>[^>]+)>>", InlineKind.Span),
        new InlineRule(@"<<[^>]+>>", InlineKind.Slot),
        new InlineRule(@"\b[a-z]+:[^\s\[]*\[[^\]]*\]", InlineKind.Slot),
        new InlineRule(@"\b(?:https?|ftp|irc)://[^\s<>\[\]]+[^\s<>\[\].,;:!?""')]", InlineKind.Slot),
        new InlineRule(@"\(\((?<text>.+?)\)\)", InlineKind.Span),
        new InlineRule(@"\[[\w.#-]+\]##(?<text>.+?)##|\[[\w.#-]+\]#(?<text>[^#]+)#", InlineKind.Span),
        new InlineRule(@"\*\*(?<text>.+?)\*\*", InlineKind.Span),
        new InlineRule(@"(?<![\w*])\*(?<text>[^\s*](?:[^*]*?[^\s*])?)\*(?![\w*])", InlineKind.Span),
        new InlineRule(@"__(?<text>.+?)__", InlineKind.Span),
        new InlineRule(@"(?<![\w_])_(?<text>[^\s_](?:[^_]*?[^\s_])?)_(?![\w_])", InlineKind.Span),
        new InlineRule(@"##(?<text>.+?)##|(?<![\w#])#(?<text>[^\s#](?:[^#]*?[^\s#])?)#(?![\w#])", InlineKind.Span),
        new InlineRule(@"\^(?<text>[^\s^]+)\^", InlineKind.Span),
        new InlineRule(@"(?<!~)~(?<text>[^\s~]+)~(?!~)", InlineKind.Span));

    private static readonly Regex VerbatimDelimiter = new(@"^(-{4,}|\.{4,}|\+{4,}|/{4,}|`{3,})");
    private static readonly Regex OpenDelimiter = new(@"^(={4,}|\*{4,}|_{4,}|--)\s*$");
    private static readonly Regex Attribute = new(@"^:!?[\w-]+!?:");
    private static readonly Regex BlockAttribute = new(@"^\[.*\]\s*$");
    private static readonly Regex BlockMacro = new(@"^[a-z0-9_-]+::\S*\[.*\]\s*$");
    private static readonly Regex Break = new(@"^('{3,}|-{3}|\*{3}|<<<)\s*$");
    private static readonly Regex Heading = new(@"^((?:={1,6}|#{1,6})\s+)(.*)$");
    private static readonly Regex BlockTitle = new(@"^(\.)([^.\s].*)$");
    private static readonly Regex ListItem = new(@"^(\s*(?:\*+|-|\.+|\d+\.|[a-zA-Z]\.|[ivxIVX]+\))\s+(?:\[[ x*]\]\s+)?)(.*)$");
    private static readonly Regex Description = new(@"^(\S[^:;]*?)(:{2,4}|;;)(?:(\s+)(.+))?\s*$");
    private static readonly Regex Admonition = new(@"^((?:NOTE|TIP|IMPORTANT|WARNING|CAUTION):\s+)(.*)$");
    private static readonly Regex Table = new(@"^[|!]={3,}\s*$");
    private static readonly Regex OtherTable = new(@"^[,:]={3,}\s*$");
    private static readonly Regex CellSpec = new(@"^\s*(?:\d+\*)?(?:\d*(?:\.\d+)?\+)?[<^>]?(?:\.[<^>])?[adehlmsv]?\s*$");

    public AsciiDocDocument(string path) : base(path) { }

    protected override void Parse(string text)
    {
        string[] lines = text.Split('\n');
        int n = lines.Length, i = 0;
        string Nl(int k) => k < n - 1 ? "\n" : "";
        void Verbatim(int from, int to) { for (int k = from; k <= to && k < n; k++) Literal(lines[k] + Nl(k)); }
        int Closing(int from, string delimiter)
        {
            int k = from + 1;
            while (k < n && lines[k].TrimEnd() != delimiter) k++;
            return k;
        }

        bool header = true;   // Kopf des Dokuments: Autor- und Versionszeile direkt nach dem Titel bleiben
        while (i < n)
        {
            string line = lines[i];
            if (Blank(line)) { Literal(line + Nl(i)); i++; header = false; continue; }

            // Kommentare, Attribute, Blockattribute, Makros, Trennlinien: fest
            if (line.StartsWith("////", StringComparison.Ordinal)) { int end = Closing(i, line.TrimEnd()); Verbatim(i, end); i = end + 1; continue; }
            if (line.StartsWith("//", StringComparison.Ordinal) || Attribute.IsMatch(line) || BlockAttribute.IsMatch(line)
                || BlockMacro.IsMatch(line) || Break.IsMatch(line) || line.TrimEnd() == "+")
            {
                int end = i;
                // Attributwerte über mehrere Zeilen (Zeile endet mit „ \“)
                while (Attribute.IsMatch(line) && end + 1 < n && lines[end].TrimEnd().EndsWith(" \\", StringComparison.Ordinal)) end++;
                Verbatim(i, end);
                i = end + 1;
                continue;
            }
            Match verbatim = VerbatimDelimiter.Match(line);
            if (verbatim.Success && line.TrimEnd().Trim('-', '.', '+', '/', '`').Length == 0 || line.StartsWith("```", StringComparison.Ordinal))
            {
                string delimiter = line.StartsWith("```", StringComparison.Ordinal) ? "```" : line.TrimEnd();
                int end = Closing(i, delimiter);
                Verbatim(i, end);
                i = end + 1;
                continue;
            }
            if (OpenDelimiter.IsMatch(line)) { Literal(line + Nl(i)); i++; continue; }
            if (OtherTable.IsMatch(line)) { int end = Closing(i, line.TrimEnd()); Verbatim(i, end); i = end + 1; continue; }
            if (Table.IsMatch(line))
            {
                int end = Closing(i, line.TrimEnd());
                Literal(line + Nl(i));
                char separator = line[0];
                for (int k = i + 1; k < end; k++)
                {
                    TableLine(lines[k], separator);
                    Literal(Nl(k));
                }
                if (end < n) Literal(lines[end] + Nl(end));
                i = end + 1;
                continue;
            }
            // Wörtlicher Absatz (eingerückt): fest
            if (line.StartsWith(' ') || line.StartsWith('\t'))
            {
                int end = i;
                while (end + 1 < n && !Blank(lines[end + 1])) end++;
                Verbatim(i, end);
                i = end + 1;
                continue;
            }

            Match m;
            if ((m = Heading.Match(line)).Success)
            {
                Literal(m.Groups[1].Value);
                Segment(m.Groups[2].Value, Inline);
                Literal(Nl(i));
                i++;
                // Kopf: Autor- und Versionszeile unter dem Dokumenttitel
                if (header && m.Groups[1].Value.StartsWith("= ", StringComparison.Ordinal))
                    while (i < n && !Blank(lines[i]) && !Attribute.IsMatch(lines[i]) && !lines[i].StartsWith("//", StringComparison.Ordinal))
                    { Literal(lines[i] + Nl(i)); i++; }
                continue;
            }
            header = false;
            if ((m = BlockTitle.Match(line)).Success)
            {
                Literal(".");
                Segment(m.Groups[2].Value, Inline);
                Literal(Nl(i));
                i++;
                continue;
            }

            string prefix = "";
            string first = line;
            if ((m = ListItem.Match(line)).Success || (m = Admonition.Match(line)).Success)
            {
                prefix = m.Groups[1].Value;
                first = m.Groups[2].Value;
            }
            else if ((m = Description.Match(line)).Success && !line.Contains("://"))
            {
                Segment(m.Groups[1].Value, Inline);
                Literal(m.Groups[2].Value);
                if (!m.Groups[4].Success) { Literal(Nl(i)); i++; continue; }
                Literal(m.Groups[3].Value);
                first = m.Groups[4].Value;
            }

            // Absatz bis zur Leerzeile bzw. bis zum nächsten Block
            var content = new List<string> { first.TrimEnd() };
            int j = i + 1;
            while (j < n && !Blank(lines[j]) && !StartsBlock(lines[j])) { content.Add(lines[j].Trim()); j++; }
            Literal(prefix);
            Segment(string.Join("\n", content), Inline);
            Literal(Nl(j - 1));
            i = j;
        }
    }

    private static bool StartsBlock(string line) =>
        ListItem.IsMatch(line) || Heading.IsMatch(line) || BlockTitle.IsMatch(line) || Admonition.IsMatch(line)
        || line.StartsWith("//", StringComparison.Ordinal) || Attribute.IsMatch(line) || BlockAttribute.IsMatch(line)
        || BlockMacro.IsMatch(line) || Break.IsMatch(line) || line.TrimEnd() == "+" || OpenDelimiter.IsMatch(line)
        || VerbatimDelimiter.IsMatch(line) || Table.IsMatch(line) || (Description.IsMatch(line) && !line.Contains("://"));

    /// <summary>Tabellenzeile: Zellen beginnen mit „|“ (davor evtl. eine Zellangabe wie „2+“ oder „a“).</summary>
    private void TableLine(string line, char separator)
    {
        if (Blank(line)) { Literal(line); return; }
        var parts = new List<string>();
        var current = new StringBuilder();
        for (int k = 0; k < line.Length; k++)
        {
            if (line[k] == '\\' && k + 1 < line.Length && line[k + 1] == separator) { current.Append(line, k, 2); k++; continue; }
            if (line[k] == separator) { parts.Add(current.ToString()); current.Clear(); continue; }
            current.Append(line[k]);
        }
        parts.Add(current.ToString());
        string Escape(string t) => t.Replace(separator.ToString(), "\\" + separator);
        for (int p = 0; p < parts.Count; p++)
        {
            string part = parts[p];
            // Vor dem ersten Strich: Zellangabe wie „2+“ (fest) oder Fortsetzung der Zelle aus der Zeile davor
            if (p == 0 && parts.Count > 1 && CellSpec.IsMatch(part)) Literal(part);
            // Zelltext, an dessen Ende die Angabe der nächsten Zelle steht („Text 2+|“): die bleibt fest
            else if (p > 0 && p + 1 < parts.Count && TrailingSpec(part, out string body, out string specText))
            {
                Segment(body, Inline, "", Escape);
                Literal(specText);
            }
            else Segment(part, Inline, "", Escape);
            if (p + 1 < parts.Count) Literal(separator.ToString());
        }
    }

    /// <summary>Endet der Zelltext mit der Zellangabe der nächsten Zelle („Text 2+“)? Die bleibt dann fest.</summary>
    private static bool TrailingSpec(string part, out string body, out string spec)
    {
        Match m = Regex.Match(part, @"^(.*\s)((?:\d+\*)?(?:\d*(?:\.\d+)?\+)?[<^>]?(?:\.[<^>])?[adehlmsv]?)$");
        if (m.Success && m.Groups[2].Value.Length > 0 && m.Groups[2].Value.Any(c => c is '+' or '*' or '<' or '^' or '>' or '.'))
        {
            body = m.Groups[1].Value;
            spec = m.Groups[2].Value;
            return true;
        }
        body = part;
        spec = "";
        return false;
    }
}
