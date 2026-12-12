using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace Local_AI_Chat;

/// <summary>
/// Erzeugt Word (.docx), Excel (.xlsx) und PDF aus Markdown – für das Werkzeug files_create_document, ohne Office oder Python.
/// Word und Excel schreibt der Chat selbst (Office Open XML), PDF über MigraDoc (PDFsharp).
/// Unterstützt: Überschriften, Absätze, fett/kursiv/Code, Listen (auch eingerückt), Tabellen, Codeblöcke, Trennlinien.
/// </summary>
internal static class DocumentWriter
{
    public static bool Supports(string ext) => ext is ".docx" or ".xlsx" or ".pdf";

    public static string KindName(string ext) => ext switch { ".docx" => Lang.T("doc.kind.word"), ".xlsx" => Lang.T("doc.kind.excel"), _ => "PDF" };

    /// <summary>Datei erzeugen; Summary für die Antwort an die KI (z. B. „2 Tabellenblätter“).</summary>
    public static (byte[] Bytes, string Summary) Create(string ext, string markdown, string title)
    {
        List<Block> blocks = Md.Parse(markdown);
        return ext switch
        {
            ".docx" => (Docx.Write(blocks, title), Count(blocks)),
            ".xlsx" => Xlsx.Write(blocks),
            ".pdf" => Pdf.Write(blocks, title),
            _ => throw new FileTools.ToolException(Lang.T("doc.write.extension")),
        };
    }

    private static string Count(List<Block> blocks)
    {
        int tables = blocks.Count(b => b is TableBlock), headings = blocks.Count(b => b is HeadingBlock);
        var parts = new List<string>();
        if (headings > 0) parts.Add(Lang.T(headings == 1 ? "doc.write.heading" : "doc.write.headings", headings));
        if (tables > 0) parts.Add(Lang.T(tables == 1 ? "doc.write.table" : "doc.write.tables", tables));
        return parts.Count > 0 ? string.Join(", ", parts) : Lang.T("doc.write.paragraphs", blocks.Count);
    }

    // ================================================================== Markdown

    internal abstract record Block;
    internal sealed record HeadingBlock(int Level, string Text) : Block;
    internal sealed record ParagraphBlock(string Text) : Block;
    internal sealed record ListItem(int Level, bool Ordered, string Text);
    internal sealed record ListBlock(List<ListItem> Items) : Block;
    internal sealed record TableBlock(List<string> Header, List<List<string>> Rows, string? Title) : Block;
    internal sealed record CodeBlock(string Text) : Block;
    internal sealed record RuleBlock : Block;

    /// <summary>Stück Text mit Auszeichnung (fett, kursiv, Code).</summary>
    internal sealed record Run(string Text, bool Bold, bool Italic, bool Code);

    internal static class Md
    {
        private static readonly Regex HeadingLine = new(@"^(#{1,6})\s+(.*?)\s*#*\s*$");
        private static readonly Regex ListLine = new(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$");
        private static readonly Regex SeparatorLine = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$");
        private static readonly Regex RuleLine = new(@"^\s*([-*_])(\s*\1){2,}\s*$");

        public static List<Block> Parse(string text)
        {
            var blocks = new List<Block>();
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var paragraph = new List<string>();
            void Flush()
            {
                if (paragraph.Count > 0) blocks.Add(new ParagraphBlock(string.Join(" ", paragraph.Select(x => x.Trim()))));
                paragraph.Clear();
            }
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();
                if (trimmed.Length == 0) { Flush(); continue; }
                if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
                {
                    Flush();
                    string fence = trimmed[..3];
                    var code = new List<string>();
                    for (i++; i < lines.Length && !lines[i].Trim().StartsWith(fence); i++) code.Add(lines[i]);
                    blocks.Add(new CodeBlock(string.Join("\n", code)));
                    continue;
                }
                if (HeadingLine.Match(trimmed) is { Success: true } h)
                {
                    Flush();
                    blocks.Add(new HeadingBlock(h.Groups[1].Length, h.Groups[2].Value));
                    continue;
                }
                // Tabelle: Kopfzeile mit | und darunter die Trennzeile |---|
                if (trimmed.Contains('|') && i + 1 < lines.Length && SeparatorLine.IsMatch(lines[i + 1]))
                {
                    Flush();
                    List<string> header = Cells(trimmed);
                    var rows = new List<List<string>>();
                    for (i += 2; i < lines.Length && lines[i].Trim().Length > 0 && lines[i].Contains('|'); i++)
                    {
                        List<string> row = Cells(lines[i].Trim());
                        while (row.Count < header.Count) row.Add("");
                        rows.Add(row.Take(Math.Max(header.Count, row.Count)).ToList());
                    }
                    i--;
                    // Name: die Überschrift direkt davor (für Tabellenblätter in Excel)
                    string? title = blocks.LastOrDefault() is HeadingBlock last ? Plain(last.Text) : null;
                    blocks.Add(new TableBlock(header, rows, title));
                    continue;
                }
                if (RuleLine.IsMatch(trimmed)) { Flush(); blocks.Add(new RuleBlock()); continue; }
                if (ListLine.Match(line) is { Success: true } l)
                {
                    Flush();
                    var items = new List<ListItem>();
                    for (; i < lines.Length; i++)
                    {
                        if (ListLine.Match(lines[i]) is { Success: true } m)
                        {
                            int indent = m.Groups[1].Value.Replace("\t", "    ").Length;
                            items.Add(new ListItem(Math.Min(indent / 2, 3), char.IsDigit(m.Groups[2].Value[0]), m.Groups[3].Value));
                        }
                        else if (lines[i].Trim().Length > 0 && (lines[i].StartsWith(' ') || lines[i].StartsWith('\t')) && items.Count > 0)
                            items[^1] = items[^1] with { Text = items[^1].Text + " " + lines[i].Trim() };   // Fortsetzungszeile
                        else break;
                    }
                    i--;
                    blocks.Add(new ListBlock(items));
                    continue;
                }
                paragraph.Add(line);
            }
            Flush();
            return blocks;
        }

        private static List<string> Cells(string line)
        {
            string s = line.Trim();
            if (s.StartsWith('|')) s = s[1..];
            if (s.EndsWith('|') && !s.EndsWith("\\|")) s = s[..^1];
            var cells = new List<string>();
            var cell = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '|') { cell.Append('|'); i++; }
                else if (s[i] == '|') { cells.Add(cell.ToString().Trim()); cell.Clear(); }
                else cell.Append(s[i]);
            }
            cells.Add(cell.ToString().Trim());
            return cells;
        }

        /// <summary>Inline-Auszeichnung: **fett**, __fett__, *kursiv*, _kursiv_ (nicht mitten im Wort), `Code`, [Text](Link), &lt;br&gt;.</summary>
        public static List<Run> Runs(string text)
        {
            text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"!?\[([^\]]*)\]\(([^)\s]+)[^)]*\)", m => m.Groups[1].Value.Length > 0 && m.Groups[1].Value != m.Groups[2].Value
                ? $"{m.Groups[1].Value} ({m.Groups[2].Value})" : m.Groups[2].Value);
            var runs = new List<Run>();
            var buffer = new StringBuilder();
            bool bold = false, italic = false;
            void Emit() { if (buffer.Length > 0) { runs.Add(new Run(buffer.ToString(), bold, italic, false)); buffer.Clear(); } }
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < text.Length && "*_`\\|#".Contains(text[i + 1])) { buffer.Append(text[++i]); continue; }
                if (c == '`')
                {
                    int end = text.IndexOf('`', i + 1);
                    if (end > i) { Emit(); runs.Add(new Run(text[(i + 1)..end], bold, italic, true)); i = end; continue; }
                }
                if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c)
                {
                    if (bold || text.IndexOf(new string(c, 2), i + 2, StringComparison.Ordinal) > 0) { Emit(); bold = !bold; i++; continue; }
                }
                else if (c == '*' || c == '_')
                {
                    bool wordBefore = i > 0 && char.IsLetterOrDigit(text[i - 1]), wordAfter = i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]);
                    bool opens = !italic && (i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1])) && text.IndexOf(c, i + 1) > 0 && !(c == '_' && wordBefore);
                    bool closes = italic && !(c == '_' && wordAfter);
                    if (opens || closes) { Emit(); italic = !italic; continue; }
                }
                buffer.Append(c);
            }
            Emit();
            return runs;
        }

        public static string Plain(string text) => string.Concat(Runs(text).Select(r => r.Text));
    }

    // ================================================================== Zahlen (Excel, Ausrichtung)

    internal enum NumberKind { Plain, Euro, Percent }

    /// <summary>Zahl in einer Zelle erkennen: 12,5 · 12.5 · 1.234,56 · 1,234.56 · -3 · 12,5 % · 1.200,00 € · € 5. Datum bleibt Text.</summary>
    internal static bool TryNumber(string cell, out double value, out NumberKind kind)
    {
        value = 0; kind = NumberKind.Plain;
        string s = Md.Plain(cell).Trim().Replace(' ', ' ').Replace('−', '-');
        if (s.Length == 0 || s.Length > 30) return false;
        if (s.EndsWith('%')) { kind = NumberKind.Percent; s = s[..^1].Trim(); }
        else if (s.EndsWith('€') || s.StartsWith('€') || s.EndsWith("EUR", StringComparison.OrdinalIgnoreCase))
        { kind = NumberKind.Euro; s = s.Trim('€').Trim(); if (s.EndsWith("EUR", StringComparison.OrdinalIgnoreCase)) s = s[..^3].Trim(); }
        s = s.Replace(" ", "");
        if (!Regex.IsMatch(s, @"^[+-]?\d[\d.,]*$")) return false;
        int comma = s.LastIndexOf(','), dot = s.LastIndexOf('.');
        string normalized;
        if (comma >= 0 && dot >= 0)
        {
            // beide Zeichen: das letzte ist das Dezimalzeichen, das andere trennt Tausender
            char thousands = comma > dot ? '.' : ',', decimalSign = comma > dot ? ',' : '.';
            normalized = s.Replace(thousands.ToString(), "").Replace(decimalSign, '.');
        }
        else if (comma >= 0) normalized = s.Count(x => x == ',') == 1 ? s.Replace(',', '.') : "";
        else normalized = s.Count(x => x == '.') <= 1 ? s : "";   // 01.02.2025 = Datum, bleibt Text
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        if (kind == NumberKind.Percent) value /= 100;
        return true;
    }

    // ================================================================== Word

    private static class Docx
    {
        private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        public static byte[] Write(List<Block> blocks, string title)
        {
            var body = new StringBuilder();
            var numbering = new List<bool>();   // je nummerierter/ungeordneter Liste eine w:num (ordered?)
            foreach (Block b in blocks)
            {
                switch (b)
                {
                    case HeadingBlock h:
                        body.Append($"<w:p><w:pPr><w:pStyle w:val=\"Heading{Math.Min(h.Level, 3)}\"/></w:pPr>{Runs(h.Text)}</w:p>");
                        break;
                    case ParagraphBlock p:
                        body.Append($"<w:p>{Runs(p.Text)}</w:p>");
                        break;
                    case ListBlock l:
                        // eine Nummerierung je Liste, damit 1. 2. 3. in jeder Liste neu beginnt
                        int bulletId = 0, orderedId = 0;
                        foreach (ListItem item in l.Items)
                        {
                            ref int id = ref item.Ordered ? ref orderedId : ref bulletId;
                            if (id == 0) { numbering.Add(item.Ordered); id = numbering.Count; }
                            body.Append($"<w:p><w:pPr><w:pStyle w:val=\"ListParagraph\"/><w:numPr><w:ilvl w:val=\"{item.Level}\"/><w:numId w:val=\"{id}\"/></w:numPr></w:pPr>{Runs(item.Text)}</w:p>");
                        }
                        break;
                    case TableBlock t:
                        body.Append(Table(t));
                        body.Append("<w:p/>");
                        break;
                    case CodeBlock c:
                        foreach (string line in c.Text.Split('\n'))
                            body.Append($"<w:p><w:pPr><w:pStyle w:val=\"Code\"/></w:pPr><w:r><w:t xml:space=\"preserve\">{X(line)}</w:t></w:r></w:p>");
                        break;
                    case RuleBlock:
                        body.Append("<w:p><w:pPr><w:pBdr><w:bottom w:val=\"single\" w:sz=\"6\" w:space=\"1\" w:color=\"999999\"/></w:pBdr></w:pPr></w:p>");
                        break;
                }
            }
            string document = $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"{W}\"><w:body>{body}" +
                "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\" w:header=\"709\" w:footer=\"709\" w:gutter=\"0\"/></w:sectPr>" +
                "</w:body></w:document>";
            return Zip(new()
            {
                ["[Content_Types].xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                    "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                    "<Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/>" +
                    "<Override PartName=\"/word/numbering.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml\"/>" +
                    "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/></Types>",
                ["_rels/.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/></Relationships>",
                ["word/_rels/document.xml.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering\" Target=\"numbering.xml\"/></Relationships>",
                ["word/document.xml"] = document,
                ["word/styles.xml"] = Styles(),
                ["word/numbering.xml"] = Numbering(numbering),
                ["docProps/core.xml"] = Core(title),
            });
        }

        private static string Runs(string text)
        {
            var s = new StringBuilder();
            foreach (Run r in Md.Runs(text))
            {
                // Reihenfolge nach Schema: rFonts, b, i, …, shd
                string props = (r.Code ? "<w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\" w:cs=\"Consolas\"/>" : "") + (r.Bold ? "<w:b/>" : "") +
                               (r.Italic ? "<w:i/>" : "") + (r.Code ? "<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"F0F0F0\"/>" : "");
                string[] parts = r.Text.Split('\n');
                s.Append("<w:r>").Append(props.Length > 0 ? $"<w:rPr>{props}</w:rPr>" : "");
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i > 0) s.Append("<w:br/>");
                    s.Append($"<w:t xml:space=\"preserve\">{X(parts[i])}</w:t>");
                }
                s.Append("</w:r>");
            }
            return s.ToString();
        }

        private static string Table(TableBlock t)
        {
            int columns = Math.Max(t.Header.Count, t.Rows.Count > 0 ? t.Rows.Max(r => r.Count) : 0);
            int[] widths = ColumnWeights(t, columns);
            int total = widths.Sum();
            var s = new StringBuilder("<w:tbl><w:tblPr><w:tblW w:w=\"5000\" w:type=\"pct\"/><w:tblBorders>");
            foreach (string side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
                s.Append($"<w:{side} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"A6A6A6\"/>");
            s.Append("</w:tblBorders><w:tblCellMar><w:left w:w=\"80\" w:type=\"dxa\"/><w:right w:w=\"80\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
            foreach (int w in widths) s.Append($"<w:gridCol w:w=\"{9638 * w / total}\"/>");
            s.Append("</w:tblGrid>");
            void Row(List<string> cells, bool header)
            {
                s.Append("<w:tr>").Append(header ? "<w:trPr><w:tblHeader/></w:trPr>" : "");
                for (int i = 0; i < columns; i++)
                {
                    string cell = i < cells.Count ? cells[i] : "";
                    bool number = !header && TryNumber(cell, out _, out _);
                    s.Append($"<w:tc><w:tcPr><w:tcW w:w=\"{9638 * widths[i] / total}\" w:type=\"dxa\"/>")
                     .Append(header ? "<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"DCE3EE\"/>" : "").Append("</w:tcPr>")
                     .Append("<w:p><w:pPr><w:spacing w:before=\"20\" w:after=\"20\"/>").Append(number ? "<w:jc w:val=\"right\"/>" : "").Append("</w:pPr>")
                     .Append(Runs(header ? "**" + cell.Replace("**", "") + "**" : cell)).Append("</w:p></w:tc>");
                }
                s.Append("</w:tr>");
            }
            Row(t.Header, true);
            foreach (List<string> r in t.Rows) Row(r, false);
            return s.Append("</w:tbl>").ToString();
        }

        private static string Styles() =>
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:styles xmlns:w=\"{W}\">" +
            "<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:eastAsia=\"Calibri\" w:cs=\"Calibri\"/><w:sz w:val=\"22\"/><w:szCs w:val=\"22\"/><w:lang w:val=\"" + (Lang.IsGerman ? "de-DE" : "en-GB") + "\"/></w:rPr></w:rPrDefault>" +
            "<w:pPrDefault><w:pPr><w:spacing w:after=\"120\" w:line=\"264\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults>" +
            "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/><w:qFormat/></w:style>" +
            Heading(1, 32, "1F3864", 360) + Heading(2, 26, "2F5496", 240) + Heading(3, 24, "2F5496", 200) +
            "<w:style w:type=\"paragraph\" w:styleId=\"ListParagraph\"><w:name w:val=\"List Paragraph\"/><w:basedOn w:val=\"Normal\"/><w:pPr><w:spacing w:after=\"40\"/><w:ind w:left=\"720\"/><w:contextualSpacing/></w:pPr></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Code\"><w:name w:val=\"Code\"/><w:basedOn w:val=\"Normal\"/><w:pPr><w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"F2F2F2\"/><w:spacing w:after=\"0\" w:line=\"240\" w:lineRule=\"auto\"/></w:pPr>" +
            "<w:rPr><w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\" w:cs=\"Consolas\"/><w:sz w:val=\"19\"/></w:rPr></w:style></w:styles>";

        private static string Heading(int level, int size, string color, int before) =>
            $"<w:style w:type=\"paragraph\" w:styleId=\"Heading{level}\"><w:name w:val=\"heading {level}\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/>" +
            $"<w:pPr><w:keepNext/><w:spacing w:before=\"{before}\" w:after=\"80\"/><w:outlineLvl w:val=\"{level - 1}\"/></w:pPr>" +
            $"<w:rPr><w:b/><w:color w:val=\"{color}\"/><w:sz w:val=\"{size}\"/><w:szCs w:val=\"{size}\"/></w:rPr></w:style>";

        private static string Numbering(List<bool> lists)
        {
            var s = new StringBuilder($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:numbering xmlns:w=\"{W}\">");
            string[] bullets = { "•", "◦", "▪", "•" };
            for (int a = 0; a < 2; a++)
            {
                s.Append($"<w:abstractNum w:abstractNumId=\"{a}\"><w:multiLevelType w:val=\"hybridMultilevel\"/>");
                for (int l = 0; l < 4; l++)
                {
                    string format = a == 0 ? "bullet" : l % 2 == 0 ? "decimal" : "lowerLetter";
                    string text = a == 0 ? bullets[l] : $"%{l + 1}.";
                    s.Append($"<w:lvl w:ilvl=\"{l}\"><w:start w:val=\"1\"/><w:numFmt w:val=\"{format}\"/><w:lvlText w:val=\"{text}\"/><w:lvlJc w:val=\"left\"/>" +
                             $"<w:pPr><w:ind w:left=\"{720 + 360 * l}\" w:hanging=\"360\"/></w:pPr></w:lvl>");
                }
                s.Append("</w:abstractNum>");
            }
            for (int i = 0; i < lists.Count; i++)
                s.Append($"<w:num w:numId=\"{i + 1}\"><w:abstractNumId w:val=\"{(lists[i] ? 1 : 0)}\"/>" +
                         (lists[i] ? "<w:lvlOverride w:ilvl=\"0\"><w:startOverride w:val=\"1\"/></w:lvlOverride>" : "") + "</w:num>");
            return s.Append("</w:numbering>").ToString();
        }
    }

    // ================================================================== Excel

    private static class Xlsx
    {
        public static (byte[], string) Write(List<Block> blocks)
        {
            var sheets = new List<(string Name, List<List<string>> Rows)>();
            foreach (TableBlock t in blocks.OfType<TableBlock>())
                sheets.Add((t.Title ?? Lang.T("doc.write.sheet", sheets.Count + 1), new List<List<string>> { t.Header }.Concat(t.Rows).ToList()));
            bool textOnly = sheets.Count == 0;
            if (textOnly)
            {
                // keine Tabelle: Text zeilenweise in Spalte A
                var rows = new List<List<string>>();
                foreach (Block b in blocks)
                    switch (b)
                    {
                        case HeadingBlock h: rows.Add(new() { "**" + h.Text + "**" }); break;
                        case ParagraphBlock p: rows.Add(new() { p.Text }); break;
                        case ListBlock l: rows.AddRange(l.Items.Select(x => new List<string> { new string(' ', x.Level * 2) + "• " + x.Text })); break;
                        case CodeBlock c: rows.AddRange(c.Text.Split('\n').Select(x => new List<string> { x })); break;
                    }
                sheets.Add(("Tabelle 1", rows));
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new Dictionary<string, string>();
            var workbookSheets = new StringBuilder();
            var rels = new StringBuilder();
            var types = new StringBuilder();
            for (int i = 0; i < sheets.Count; i++)
            {
                string name = SheetName(sheets[i].Name, names);
                workbookSheets.Append($"<sheet name=\"{X(name)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
                rels.Append($"<Relationship Id=\"rId{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
                types.Append($"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                files[$"xl/worksheets/sheet{i + 1}.xml"] = Sheet(sheets[i].Rows, header: !textOnly);
            }
            rels.Append($"<Relationship Id=\"rId{sheets.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
            files["[Content_Types].xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" + types + "</Types>";
            files["_rels/.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>";
            files["xl/workbook.xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>" + workbookSheets + "</sheets></workbook>";
            files["xl/_rels/workbook.xml.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" + rels + "</Relationships>";
            // Formate: 0 Standard, 1 Kopf (fett, grau hinterlegt), 2 ganze Zahl, 3 Dezimalzahl, 4 Euro, 5 Prozent, 6 fett (Überschrift im Text)
            files["xl/styles.xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                "<numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"#,##0.00 &quot;€&quot;\"/></numFmts>" +
                "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                "<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>" +
                "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFDCE3EE\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
                "<borders count=\"2\"><border><left/><right/><top/><bottom/><diagonal/></border>" +
                "<border><left/><right/><top/><bottom style=\"thin\"><color rgb=\"FF808080\"/></bottom><diagonal/></border></borders>" +
                "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"7\">" +
                "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\"/>" +
                "<xf numFmtId=\"3\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
                "<xf numFmtId=\"4\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
                "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
                "<xf numFmtId=\"10\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
                "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/></cellXfs>" +
                "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>";
            int rowCount = sheets.Sum(x => x.Rows.Count - (textOnly ? 0 : 1));
            return (Zip(files), textOnly ? Lang.T("doc.write.textOnly") : Lang.T(sheets.Count == 1 ? "doc.write.sheetRows" : "doc.write.sheetsRows", sheets.Count, rowCount));
        }

        private static string Sheet(List<List<string>> rows, bool header)
        {
            int columns = rows.Count > 0 ? rows.Max(r => r.Count) : 1;
            var width = new int[columns];
            var data = new StringBuilder();
            for (int r = 0; r < rows.Count; r++)
            {
                data.Append($"<row r=\"{r + 1}\">");
                for (int c = 0; c < rows[r].Count; c++)
                {
                    string raw = rows[r][c];
                    string reference = Column(c) + (r + 1);
                    bool isHeader = header && r == 0;
                    bool bold = !header && raw.StartsWith("**") && raw.EndsWith("**") && raw.Length > 4;
                    string text = Md.Plain(raw);
                    width[c] = Math.Max(width[c], Math.Min(text.Length, 60));
                    if (!isHeader && TryNumber(raw, out double value, out NumberKind kind))
                    {
                        int style = kind switch { NumberKind.Euro => 4, NumberKind.Percent => 5, _ => value == Math.Floor(value) && Math.Abs(value) < 1e15 ? 2 : 3 };
                        data.Append($"<c r=\"{reference}\" s=\"{style}\"><v>{value.ToString("R", CultureInfo.InvariantCulture)}</v></c>");
                    }
                    else if (text.Length > 0)
                        data.Append($"<c r=\"{reference}\" t=\"inlineStr\"{(isHeader ? " s=\"1\"" : bold ? " s=\"6\"" : "")}><is><t xml:space=\"preserve\">{X(text)}</t></is></c>");
                    else if (isHeader) data.Append($"<c r=\"{reference}\" s=\"1\"/>");
                }
                data.Append("</row>");
            }
            var s = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                                      "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
            if (header && rows.Count > 1)
                s.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
            s.Append("<cols>");
            for (int c = 0; c < columns; c++)
                s.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{Math.Clamp(width[c] + 3, 8, 70)}\" customWidth=\"1\"/>");
            s.Append("</cols><sheetData>").Append(data).Append("</sheetData>");
            if (header && rows.Count > 1) s.Append($"<autoFilter ref=\"A1:{Column(columns - 1)}{rows.Count}\"/>");
            return s.Append("</worksheet>").ToString();
        }

        private static string Column(int index)
        {
            string name = "";
            for (index++; index > 0; index = (index - 1) / 26) name = (char)('A' + (index - 1) % 26) + name;
            return name;
        }

        /// <summary>Excel: höchstens 31 Zeichen, ohne : \ / ? * [ ], eindeutig.</summary>
        private static string SheetName(string name, HashSet<string> taken)
        {
            string clean = Regex.Replace(name, @"[:\\/?*\[\]]", " ").Trim().Trim('\'');
            if (clean.Length == 0) clean = Lang.T("doc.write.sheetName");
            if (clean.Length > 31) clean = clean[..31].Trim();
            string unique = clean;
            for (int i = 2; !taken.Add(unique); i++) unique = (clean.Length > 27 ? clean[..27] : clean) + " " + i;
            return unique;
        }
    }

    // ================================================================== PDF (MigraDoc)

    private static class Pdf
    {
        private static readonly object FontLock = new();

        public static (byte[], string) Write(List<Block> blocks, string title)
        {
            UseFonts();
            var doc = new Document();
            doc.Info.Title = title;
            Style normal = doc.Styles[StyleNames.Normal]!;
            normal.Font.Name = Fonts.Sans; normal.Font.Size = 10.5;
            normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(6);
            (double Size, double Before)[] headings = { (17, 14), (13.5, 12), (12, 10) };
            for (int i = 0; i < 3; i++)
            {
                Style h = doc.Styles[$"Heading{i + 1}"]!;
                h.Font.Size = headings[i].Size; h.Font.Bold = true; h.Font.Color = i == 0 ? new Color(0x1F, 0x38, 0x64) : new Color(0x2F, 0x54, 0x96);
                h.ParagraphFormat.SpaceBefore = Unit.FromPoint(headings[i].Before); h.ParagraphFormat.SpaceAfter = Unit.FromPoint(4);
                h.ParagraphFormat.KeepWithNext = true;
            }
            Section section = doc.AddSection();
            section.PageSetup = doc.DefaultPageSetup.Clone();
            section.PageSetup.PageFormat = PageFormat.A4;
            section.PageSetup.TopMargin = section.PageSetup.BottomMargin = Unit.FromCentimeter(2);
            section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(2);
            Paragraph footer = section.Footers.Primary.AddParagraph();
            footer.Format.Alignment = ParagraphAlignment.Center; footer.Format.Font.Size = 8.5; footer.Format.Font.Color = Colors.Gray;
            footer.AddText(Lang.T("doc.write.footer.page")); footer.AddPageField(); footer.AddText(Lang.T("doc.write.footer.of")); footer.AddNumPagesField();
            const double width = 17;   // nutzbare Breite in cm (A4 minus Ränder)

            foreach (Block b in blocks)
            {
                switch (b)
                {
                    case HeadingBlock h:
                        Fill(section.AddParagraph(), h.Text).Style = $"Heading{Math.Min(h.Level, 3)}";
                        break;
                    case ParagraphBlock p:
                        Fill(section.AddParagraph(), p.Text);
                        break;
                    case ListBlock l:
                        int[] counters = new int[4];
                        foreach (ListItem item in l.Items)
                        {
                            for (int k = item.Level + 1; k < 4; k++) counters[k] = 0;
                            string marker = item.Ordered ? $"{++counters[item.Level]}." : item.Level % 2 == 0 ? "•" : "◦";
                            Paragraph p = section.AddParagraph();
                            p.Format.LeftIndent = Unit.FromCentimeter(0.6 + 0.6 * item.Level);
                            p.Format.FirstLineIndent = Unit.FromCentimeter(-0.5);
                            p.Format.SpaceAfter = Unit.FromPoint(2);
                            p.Format.TabStops.AddTabStop(Unit.FromCentimeter(0.6 + 0.6 * item.Level));
                            p.AddText(marker); p.AddTab();
                            Fill(p, item.Text);
                        }
                        section.LastParagraph?.Format.SpaceAfter = Unit.FromPoint(6);
                        break;
                    case TableBlock t:
                        AddTable(section, t, width);
                        break;
                    case CodeBlock c:
                        Paragraph code = section.AddParagraph();
                        code.Format.Font.Name = Fonts.Mono; code.Format.Font.Size = 9;
                        code.Format.Shading.Color = new Color(0xF2, 0xF2, 0xF2);
                        string[] lines = c.Text.Split('\n');
                        for (int i = 0; i < lines.Length; i++) { if (i > 0) code.AddLineBreak(); code.AddText(lines[i].Length == 0 ? " " : lines[i]); }
                        break;
                    case RuleBlock:
                        Paragraph rule = section.AddParagraph();
                        rule.Format.Borders.Bottom.Width = 0.75; rule.Format.Borders.Bottom.Color = Colors.Gray;
                        break;
                }
            }
            var renderer = new PdfDocumentRenderer { Document = doc };
            renderer.RenderDocument();
            int pages = renderer.PdfDocument.PageCount;
            using var stream = new MemoryStream();
            renderer.PdfDocument.Save(stream, false);
            return (stream.ToArray(), Lang.T(pages == 1 ? "doc.write.page" : "doc.write.pages", pages));
        }

        private static void AddTable(Section section, TableBlock t, double width)
        {
            int columns = Math.Max(t.Header.Count, t.Rows.Count > 0 ? t.Rows.Max(r => r.Count) : 0);
            if (columns == 0) return;
            int[] weights = ColumnWeights(t, columns);
            double total = weights.Sum();
            Table table = section.AddTable();
            table.Borders.Width = 0.5; table.Borders.Color = new Color(0xA6, 0xA6, 0xA6);
            table.Format.Font.Size = columns > 6 ? 8.5 : 9.5;
            table.LeftPadding = table.RightPadding = Unit.FromPoint(3);
            table.TopPadding = table.BottomPadding = Unit.FromPoint(1.5);
            for (int i = 0; i < columns; i++) table.AddColumn(Unit.FromCentimeter(width * weights[i] / total));
            void AddRow(List<string> cells, bool header)
            {
                Row row = table.AddRow();
                if (header) { row.HeadingFormat = true; row.Shading.Color = new Color(0xDC, 0xE3, 0xEE); row.Format.Font.Bold = true; }
                for (int i = 0; i < columns; i++)
                {
                    string cell = i < cells.Count ? cells[i] : "";
                    Paragraph p = row.Cells[i].AddParagraph();
                    p.Format.SpaceAfter = 0;
                    if (!header && TryNumber(cell, out _, out _)) p.Format.Alignment = ParagraphAlignment.Right;
                    Fill(p, cell);
                }
            }
            AddRow(t.Header, true);
            foreach (List<string> r in t.Rows) AddRow(r, false);
            section.AddParagraph().Format.SpaceAfter = Unit.FromPoint(4);
        }

        private static Paragraph Fill(Paragraph p, string text)
        {
            foreach (Run r in Md.Runs(text))
            {
                string[] parts = r.Text.Split('\n');
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i > 0) p.AddLineBreak();
                    if (parts[i].Length == 0) continue;
                    FormattedText f = p.AddFormattedText(parts[i]);
                    if (r.Bold) f.Bold = true;      // nur setzen: sonst überschreibt es fette Kopfzeilen
                    if (r.Italic) f.Italic = true;
                    if (r.Code) { f.Font.Name = Fonts.Mono; f.Font.Size = 9.5; }
                }
            }
            return p;
        }

        private static void UseFonts()
        {
            lock (FontLock)
                if (GlobalFontSettings.FontResolver is not Fonts) GlobalFontSettings.FontResolver = new Fonts();
        }
    }

    /// <summary>
    /// Schriften für PDFsharp: Windows Arial/Consolas, Linux DejaVu oder Liberation (in den üblichen Schriftordnern gesucht).
    /// </summary>
    private sealed class Fonts : IFontResolver
    {
        public const string Sans = "LocalSans", Mono = "LocalMono";
        private static readonly Dictionary<string, string?> Files = Find();

        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic)
        {
            string family = familyName.Equals(Mono, StringComparison.OrdinalIgnoreCase) || familyName.Contains("Courier", StringComparison.OrdinalIgnoreCase)
                            || familyName.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ? "mono" : "sans";
            string face = family + (bold ? "-b" : "") + (italic ? "-i" : "");
            if (Files.GetValueOrDefault(face) != null) return new FontResolverInfo(face);
            // fehlender Schnitt: aus dem normalen nachgeahmt
            string regular = Files.GetValueOrDefault(family) != null ? family : "sans";
            if (Files.GetValueOrDefault(regular) == null) throw new FileTools.ToolException(Lang.T("doc.write.noFont"));
            return new FontResolverInfo(regular, bold, italic);
        }

        public byte[]? GetFont(string faceName) => Files.GetValueOrDefault(faceName) is string path ? File.ReadAllBytes(path) : null;

        private static Dictionary<string, string?> Find()
        {
            var wanted = new Dictionary<string, string[]>
            {
                ["sans"] = new[] { "arial.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf" },
                ["sans-b"] = new[] { "arialbd.ttf", "DejaVuSans-Bold.ttf", "LiberationSans-Bold.ttf" },
                ["sans-i"] = new[] { "ariali.ttf", "DejaVuSans-Oblique.ttf", "LiberationSans-Italic.ttf" },
                ["sans-b-i"] = new[] { "arialbi.ttf", "DejaVuSans-BoldOblique.ttf", "LiberationSans-BoldItalic.ttf" },
                ["mono"] = new[] { "consola.ttf", "DejaVuSansMono.ttf", "LiberationMono-Regular.ttf" },
                ["mono-b"] = new[] { "consolab.ttf", "DejaVuSansMono-Bold.ttf", "LiberationMono-Bold.ttf" },
            };
            var folders = new List<string>();
            if (OperatingSystem.IsWindows()) folders.Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
            else
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                folders.AddRange(new[] { "/usr/share/fonts", "/usr/local/share/fonts", Path.Combine(home, ".local/share/fonts"), Path.Combine(home, ".fonts") });
            }
            // alle Schriftdateien einmal einsammeln (Linux: Unterordner), dann je Schnitt die erste passende
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string folder in folders.Where(Directory.Exists))
            {
                try
                {
                    foreach (string f in Directory.EnumerateFiles(folder, "*.ttf", OperatingSystem.IsWindows() ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories))
                        found.TryAdd(Path.GetFileName(f), f);
                }
                catch { }
            }
            return wanted.ToDictionary(w => w.Key, w => w.Value.Select(n => found.GetValueOrDefault(n)).FirstOrDefault(x => x != null));
        }
    }

    // ================================================================== Hilfen

    /// <summary>Spaltenbreiten nach Inhalt (Zeichen), begrenzt, damit keine Spalte alles erdrückt.</summary>
    private static int[] ColumnWeights(TableBlock t, int columns)
    {
        var weights = new int[columns];
        foreach (List<string> row in new[] { t.Header }.Concat(t.Rows))
            for (int i = 0; i < Math.Min(columns, row.Count); i++)
                weights[i] = Math.Max(weights[i], Md.Plain(row[i]).Length);
        return weights.Select(w => Math.Clamp(w, 4, 40)).ToArray();
    }

    private static string X(string s) => SecurityElement.Escape(RemoveControl(s)) ?? "";

    /// <summary>Steuerzeichen sind in XML nicht erlaubt (außer Tab).</summary>
    private static string RemoveControl(string s) => Regex.Replace(s, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", "");

    private static string Core(string title) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" " +
        "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:dcterms=\"http://purl.org/dc/terms/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
        $"<dc:title>{X(title)}</dc:title><dc:creator>Local AI Chat</dc:creator>" +
        $"<dcterms:created xsi:type=\"dcterms:W3CDTF\">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created></cp:coreProperties>";

    private static byte[] Zip(Dictionary<string, string> files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            // [Content_Types].xml zuerst (manche Programme erwarten das)
            foreach (var (name, content) in files.OrderBy(f => f.Key == "[Content_Types].xml" ? 0 : 1))
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using Stream s = entry.Open();
                byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                s.Write(bytes);
            }
        }
        return stream.ToArray();
    }
}
