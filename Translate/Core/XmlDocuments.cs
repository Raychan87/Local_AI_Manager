using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Local_AI_Translate;

/// <summary>Was ein Element innerhalb eines Absatzes ist.</summary>
internal enum XmlKind
{
    /// <summary>Umschließt Text und trägt Formatierung (DOCX: Lauf, Hyperlink; ODT: Span, Link).</summary>
    Wrapper,
    /// <summary>Hülle ohne eigene Bedeutung: der Inhalt zählt, die Hülle entfällt (DOCX: eingefügter Text, Smart Tags).</summary>
    Unwrap,
    /// <summary>Entfällt (Rechtschreibmarken, gelöschter Text der Änderungsverfolgung).</summary>
    Drop,
    /// <summary>Text (DOCX: w:t, Tabulator, Umbruch; ODT: Leerzeichen, Tabulator, Umbruch).</summary>
    Text,
    /// <summary>Marke ohne Breite (Textmarke, Kommentarbereich): kommt an den Anfang bzw. ans Ende des Absatzes.</summary>
    AnchorStart,
    AnchorEnd,
    /// <summary>Wird nicht übersetzt und bleibt als Ganzes (Bild, Feld, Fußnote, Formel) – Platzhalter.</summary>
    Object,
    /// <summary>Eigenschaften des Absatzes (DOCX: w:pPr) – bleiben vorn.</summary>
    Properties,
}

/// <summary>Teil eines Feldes aus mehreren Läufen (DOCX: Feldanfang, Feldbefehl, Trenner, Feldende).</summary>
internal enum FieldMark { None, Begin, Instruction, Separate, End }

/// <summary>Besonderheiten eines XML-Formats (DOCX bzw. ODT) für <see cref="XmlParagraphs"/>.</summary>
internal abstract class XmlFlavor
{
    public abstract XmlKind Classify(XElement e);
    /// <summary>Text eines Text-Elements (Tabulator, Umbruch …).</summary>
    public abstract string TextOf(XElement e);
    /// <summary>Text eines Textknotens direkt im Absatz bzw. in einer Hülle; null = Knoten zählt nicht (Einrückung im XML).</summary>
    public abstract string? TextOf(XText t);
    /// <summary>Inhalt einer Hülle, der durchlaufen wird.</summary>
    public virtual IEnumerable<XNode> Inner(XElement wrapper) => wrapper.Nodes();
    /// <summary>Leere Kopie einer Hülle (mit ihren Eigenschaften).</summary>
    public abstract XElement Clone(XElement wrapper);
    /// <summary>Wohin in der Kopie der Inhalt kommt.</summary>
    public virtual XContainer ContentOf(XElement clone) => clone;
    /// <summary>Vergleichsschlüssel einer Hülle: gleiche Schlüssel = gleiche Formatierung.</summary>
    public abstract string Key(XElement wrapper);
    public virtual FieldMark Field(XElement e) => FieldMark.None;
    /// <summary>Text als Knoten dieses Formats (Tabulator, Umbruch, mehrfache Leerzeichen).</summary>
    public abstract IEnumerable<XNode> TextNodes(string text);
}

/// <summary>Ein Stück eines Absatzes: Text, Objekt oder Marke, mit den Hüllen, in denen es steht (außen zuerst).</summary>
internal sealed class XmlAtom
{
    public required XElement[] Stack { get; init; }
    public required XNode Node { get; init; }
    /// <summary>Text (null = Objekt oder Marke).</summary>
    public string? Text { get; set; }
    public XmlKind Kind { get; set; }
    public FieldMark Field { get; init; }
}

/// <summary>Ein Absatz, zerlegt: Stücke, Marker-Tabellen und der Text fürs Modell.</summary>
internal sealed class XmlParagraph
{
    public required XElement Element { get; init; }
    public required List<XmlAtom> Atoms { get; init; }
    /// <summary>Hüllen des Absatzanfangs (Formatierung für Text ohne Marker).</summary>
    public required XElement[] Base { get; init; }
    /// <summary>Hüllen je formatierter Stelle (&lt;tN&gt;).</summary>
    public List<XElement[]> Spans { get; } = new();
    /// <summary>Stücke je Platzhalter (&lt;xN/&gt;).</summary>
    public List<List<XmlAtom>> Slots { get; } = new();
    public string Tagged { get; set; } = "";
    public SegmentMarkup Markup { get; } = new();
}

/// <summary>
/// Absätze in XML (DOCX und ODT) zerlegen und mit der Übersetzung neu aufbauen. Ein Absatz wird zu Stücken: Text mit
/// seinen Hüllen (Lauf mit Formatierung, Link …), Objekte und Marken. Text mit anderer Formatierung als der Absatzanfang
/// kommt in Marker &lt;tN&gt;, Objekte werden Platzhalter &lt;xN/&gt;. Beim Neuaufbau bekommt jeder Text Kopien seiner
/// Hüllen; Objekte werden verschoben (nicht kopiert) – Textfelder und Fußnoten darin bleiben dieselben Elemente und
/// werden als eigene Absätze übersetzt.
/// </summary>
internal static class XmlParagraphs
{
    /// <summary>Absatz zerlegen; null = nichts zu übersetzen (keine Buchstaben).</summary>
    public static XmlParagraph? Read(XElement paragraph, XmlFlavor flavor)
    {
        var atoms = new List<XmlAtom>();
        Walk(paragraph, Array.Empty<XElement>(), atoms, flavor, top: true);
        GroupFields(atoms);
        if (!atoms.Any(a => a.Text != null && a.Text.Any(char.IsLetter))) return null;

        XmlAtom first = atoms.First(a => a.Text != null && a.Text.Trim().Length > 0);
        var result = new XmlParagraph { Element = paragraph, Atoms = atoms, Base = first.Stack };
        string baseKey = StackKey(first.Stack, flavor);
        var sb = new StringBuilder();
        int i = 0;
        while (i < atoms.Count)
        {
            XmlAtom a = atoms[i];
            if (a.Kind is XmlKind.AnchorStart or XmlKind.AnchorEnd) { i++; continue; }
            if (a.Text == null)
            {
                // Aufeinanderfolgende Objekte: ein Platzhalter
                var group = new List<XmlAtom>();
                while (i < atoms.Count && atoms[i].Text == null)
                {
                    if (atoms[i].Kind == XmlKind.Object) group.Add(atoms[i]);
                    i++;
                }
                result.Slots.Add(group);
                result.Markup.Slots.Add("");
                if (group.Any(g => g.Field != FieldMark.None)) result.Markup.Ordered = true;
                sb.Append(Tags.Slot(result.Slots.Count));
                continue;
            }
            // Aufeinanderfolgender Text mit gleicher Formatierung: ein Stück
            string key = StackKey(a.Stack, flavor);
            var text = new StringBuilder();
            while (i < atoms.Count && atoms[i].Text != null && atoms[i].Kind == XmlKind.Text && StackKey(atoms[i].Stack, flavor) == key)
            {
                text.Append(atoms[i].Text);
                i++;
            }
            string piece = text.ToString();
            if (key == baseKey || piece.Trim().Length == 0) sb.Append(piece);
            else
            {
                result.Spans.Add(a.Stack);
                int id = result.Spans.Count;
                sb.Append(Tags.Open(id)).Append(piece).Append(Tags.Close(id));
            }
        }
        result.Markup.Spans = result.Spans.Count;
        result.Tagged = sb.ToString().Trim();
        return result;
    }

    private static void Walk(XElement container, XElement[] stack, List<XmlAtom> atoms, XmlFlavor flavor, bool top)
    {
        foreach (XNode node in (top ? container.Nodes() : flavor.Inner(container)).ToList())
        {
            if (node is XText t)
            {
                if (flavor.TextOf(t) is string s) atoms.Add(new XmlAtom { Stack = stack, Node = t, Text = s, Kind = XmlKind.Text });
                continue;
            }
            if (node is not XElement e) continue;
            switch (flavor.Classify(e))
            {
                case XmlKind.Wrapper: Walk(e, [.. stack, e], atoms, flavor, top: false); break;
                case XmlKind.Unwrap: Walk(e, stack, atoms, flavor, top: false); break;
                case XmlKind.Text: atoms.Add(new XmlAtom { Stack = stack, Node = e, Text = flavor.TextOf(e), Kind = XmlKind.Text }); break;
                case XmlKind.AnchorStart: atoms.Add(new XmlAtom { Stack = stack, Node = e, Kind = XmlKind.AnchorStart }); break;
                case XmlKind.AnchorEnd: atoms.Add(new XmlAtom { Stack = stack, Node = e, Kind = XmlKind.AnchorEnd }); break;
                case XmlKind.Object: atoms.Add(new XmlAtom { Stack = stack, Node = e, Kind = XmlKind.Object, Field = flavor.Field(e) }); break;
            }
        }
    }

    /// <summary>
    /// DOCX-Felder aus mehreren Läufen: Liegt ein Feld ganz im Absatz, wird es samt Ergebnis ein Objekt (Seitenzahl,
    /// Datum, Verweis). Reicht es über den Absatz hinaus (Inhaltsverzeichnis), werden nur Anfang und Befehl Objekte –
    /// das Ergebnis (die Einträge) wird übersetzt.
    /// </summary>
    private static void GroupFields(List<XmlAtom> atoms)
    {
        for (int i = 0; i < atoms.Count; i++)
        {
            if (atoms[i].Field != FieldMark.Begin) continue;
            int depth = 0, end = -1, separate = -1;
            for (int k = i; k < atoms.Count; k++)
            {
                if (atoms[k].Field == FieldMark.Begin) depth++;
                else if (atoms[k].Field == FieldMark.Separate && depth == 1 && separate < 0) separate = k;
                else if (atoms[k].Field == FieldMark.End && --depth == 0) { end = k; break; }
            }
            int last = end >= 0 ? end : separate >= 0 ? separate : atoms.Count - 1;
            for (int k = i; k <= last; k++)
            {
                if (atoms[k].Kind is XmlKind.AnchorStart or XmlKind.AnchorEnd) continue;
                atoms[k].Kind = XmlKind.Object;
            }
            i = last;
        }
        foreach (XmlAtom a in atoms.Where(a => a.Kind == XmlKind.Object)) a.Text = null;
    }

    private static string StackKey(XElement[] stack, XmlFlavor flavor) => string.Join("\u0001", stack.Select(flavor.Key));

    /// <summary>Absatz mit der Übersetzung neu aufbauen.</summary>
    public static void Write(XmlParagraph p, List<MarkupNode> nodes, XmlFlavor flavor)
    {
        XElement paragraph = p.Element;
        List<XElement> properties = paragraph.Elements().Where(e => flavor.Classify(e) == XmlKind.Properties).ToList();
        var starts = p.Atoms.Where(a => a.Kind == XmlKind.AnchorStart).Select(a => a.Node).ToList();
        var ends = p.Atoms.Where(a => a.Kind == XmlKind.AnchorEnd).Select(a => a.Node).ToList();
        foreach (XNode n in starts.Concat(ends)) n.Remove();
        foreach (List<XmlAtom> slot in p.Slots) foreach (XmlAtom a in slot) a.Node.Remove();
        paragraph.RemoveNodes();
        paragraph.Add(properties);
        paragraph.Add(starts);

        var chain = new List<(XElement Original, XContainer Content)>();
        XContainer Enter(XElement[] stack)
        {
            int k = 0;
            while (k < chain.Count && k < stack.Length && ReferenceEquals(chain[k].Original, stack[k])) k++;
            chain.RemoveRange(k, chain.Count - k);
            for (; k < stack.Length; k++)
            {
                XElement clone = flavor.Clone(stack[k]);
                (k == 0 ? paragraph : chain[k - 1].Content).Add(clone);
                chain.Add((stack[k], flavor.ContentOf(clone)));
            }
            return chain.Count == 0 ? paragraph : chain[^1].Content;
        }

        void Emit(List<MarkupNode> list, XElement[] stack)
        {
            foreach (MarkupNode n in list)
            {
                switch (n)
                {
                    case TextNode t when t.Text.Length > 0:
                        Enter(stack).Add(flavor.TextNodes(t.Text));
                        break;
                    case SpanNode span:
                        Emit(span.Children, p.Spans[span.Id - 1]);
                        break;
                    case SlotNode slot:
                        foreach (XmlAtom a in p.Slots[slot.Id - 1]) Enter(a.Stack).Add(a.Node);
                        break;
                }
            }
        }
        // Text im Absatz ohne Marker: Formatierung des Absatzanfangs; Leerraum am Rand der Übersetzung entfällt
        Emit(TrimEdges(nodes), p.Base);
        chain.Clear();
        paragraph.Add(ends);
    }

    private static List<MarkupNode> TrimEdges(List<MarkupNode> nodes)
    {
        var list = nodes.ToList();
        if (list.Count > 0 && list[0] is TextNode first) list[0] = new TextNode(first.Text.TrimStart());
        if (list.Count > 0 && list[^1] is TextNode last) list[^1] = new TextNode(last.Text.TrimEnd());
        return list;
    }
}

/// <summary>
/// Office-Dokument (DOCX; DOC wird vorher umgewandelt) bzw. OpenDocument-Text (ODT): ZIP mit XML-Teilen. Übersetzt
/// werden die Absätze im Text, in Tabellen, Textfeldern, Kopf- und Fußzeilen sowie Fuß- und Endnoten. Zum Speichern
/// wird das Original neu gelesen (gleiche Reihenfolge der Absätze) und jeder Absatz mit seiner Übersetzung neu aufgebaut;
/// alle anderen Teile der Datei (Bilder, Formatvorlagen, Einstellungen) werden unverändert übernommen.
/// </summary>
internal abstract class ZipXmlDocument : TextDocument
{
    private readonly byte[] original;
    private readonly XmlFlavor flavor;

    protected ZipXmlDocument(string path, byte[] original, XmlFlavor flavor) : base(path)
    {
        this.original = original;
        this.flavor = flavor;
    }

    /// <summary>XML-Teile, in denen Absätze stehen (Pfade im ZIP), in der Reihenfolge der Anzeige.</summary>
    protected abstract List<string> Parts(ZipArchive zip);

    /// <summary>Zu übersetzende Absätze eines Teils (in Dokumentreihenfolge) und ob er nur ein Doppel ist.</summary>
    protected abstract IEnumerable<(XElement Paragraph, bool Hidden)> Paragraphs(XDocument part);

    protected void Load()
    {
        foreach ((XmlParagraph p, bool hidden) in Scan(out _, out _)) AddSegment(p.Tagged, p.Markup, hidden);
    }

    private List<(XmlParagraph, bool)> Scan(out ZipArchive zip, out Dictionary<string, XDocument> parts)
    {
        zip = new ZipArchive(new MemoryStream(original, writable: false), ZipArchiveMode.Read);
        parts = new Dictionary<string, XDocument>();
        var list = new List<(XmlParagraph, bool)>();
        foreach (string name in Parts(zip))
        {
            ZipArchiveEntry? entry = zip.GetEntry(name);
            if (entry == null || parts.ContainsKey(name)) continue;
            XDocument xml;
            using (Stream s = entry.Open()) xml = XDocument.Load(s, LoadOptions.PreserveWhitespace);
            parts[name] = xml;
            foreach ((XElement paragraph, bool hidden) in Paragraphs(xml).ToList())
                if (XmlParagraphs.Read(paragraph, flavor) is XmlParagraph p) list.Add((p, hidden));
        }
        return list;
    }

    protected override void Write(Stream output)
    {
        List<(XmlParagraph P, bool Hidden)> paragraphs = Scan(out ZipArchive zip, out Dictionary<string, XDocument> parts);
        using (zip)
        {
            if (paragraphs.Count != Segments.Count) throw new InvalidOperationException("Absätze passen nicht zum Original.");
            for (int i = 0; i < paragraphs.Count; i++)
            {
                TextSegment s = Segments[i];
                if (s.State != SegmentState.Translated) continue;
                XmlParagraphs.Write(paragraphs[i].P, s.Result(), flavor);
            }
            using var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                // ODT: „mimetype“ muss unkomprimiert am Anfang stehen
                bool stored = entry.FullName == "mimetype";
                ZipArchiveEntry copy = target.CreateEntry(entry.FullName, stored ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                copy.LastWriteTime = entry.LastWriteTime;
                using Stream to = copy.Open();
                if (parts.TryGetValue(entry.FullName, out XDocument? xml))
                {
                    using var writer = XmlWriter.Create(to, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false });
                    xml.Save(writer);
                }
                else
                {
                    using Stream from = entry.Open();
                    from.CopyTo(to);
                }
            }
        }
    }
}

// ==================================================================== DOCX

/// <summary>DOCX (WordprocessingML): Läufe (w:r) tragen die Formatierung, Hyperlinks und Inhaltssteuerelemente umschließen sie.</summary>
internal sealed class DocxFlavor : XmlFlavor
{
    public static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    public static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    /// <summary>Unterschiede in diesen Eigenschaften zählen nicht als andere Formatierung (Sprache, Rechtschreibung, komplexe Schrift).</summary>
    private static readonly HashSet<string> IgnoredProperties = new() { "lang", "noProof", "szCs", "bCs", "iCs", "rPrChange", "webHidden" };

    public override XmlKind Classify(XElement e)
    {
        if (e.Name.Namespace != W) return XmlKind.Object;
        string name = e.Name.LocalName;
        return name switch
        {
            "pPr" => XmlKind.Properties,
            "r" or "hyperlink" or "sdt" => XmlKind.Wrapper,
            "ins" or "moveTo" or "smartTag" or "customXml" or "dir" or "bdo" => XmlKind.Unwrap,
            "rPr" or "sdtPr" or "sdtEndPr" or "smartTagPr" or "customXmlPr" or "del" or "moveFrom" or "proofErr"
                or "lastRenderedPageBreak" or "delText" or "delInstrText" => XmlKind.Drop,
            "t" or "tab" or "cr" or "noBreakHyphen" or "softHyphen" => XmlKind.Text,
            "br" => (string?)e.Attribute(W + "type") is null or "textWrapping" ? XmlKind.Text : XmlKind.Object,
            _ when name.EndsWith("Start", StringComparison.Ordinal) => XmlKind.AnchorStart,
            _ when name.EndsWith("End", StringComparison.Ordinal) => XmlKind.AnchorEnd,
            _ => XmlKind.Object,
        };
    }

    public override string TextOf(XElement e) => e.Name.LocalName switch
    {
        "t" => e.Value,
        "tab" => "\t",
        "br" or "cr" => "\n",
        "noBreakHyphen" => "‑",
        "softHyphen" => "­",
        _ => "",
    };

    // Text steht in DOCX nur in w:t; Textknoten dazwischen sind Einrückung des XML
    public override string? TextOf(XText t) => null;

    public override IEnumerable<XNode> Inner(XElement wrapper) =>
        wrapper.Name == W + "sdt" ? wrapper.Element(W + "sdtContent")?.Nodes() ?? Enumerable.Empty<XNode>() : wrapper.Nodes();

    public override XElement Clone(XElement wrapper)
    {
        switch (wrapper.Name.LocalName)
        {
            case "r":
                return new XElement(wrapper.Name, wrapper.Element(W + "rPr") is XElement rPr ? new XElement(rPr) : null);
            case "sdt":
                return new XElement(wrapper.Name,
                    wrapper.Element(W + "sdtPr") is XElement pr ? new XElement(pr) : null,
                    wrapper.Element(W + "sdtEndPr") is XElement endPr ? new XElement(endPr) : null,
                    new XElement(W + "sdtContent"));
            default:
                return new XElement(wrapper.Name, wrapper.Attributes());
        }
    }

    public override XContainer ContentOf(XElement clone) => clone.Name == W + "sdt" ? clone.Element(W + "sdtContent")! : clone;

    public override string Key(XElement wrapper)
    {
        switch (wrapper.Name.LocalName)
        {
            case "r":
                if (wrapper.Element(W + "rPr") is not XElement rPr) return "r";
                var copy = new XElement(rPr);
                copy.Elements().Where(c => IgnoredProperties.Contains(c.Name.LocalName)).Remove();
                copy.Element(W + "rFonts")?.Attribute(W + "hint")?.Remove();
                return "r" + copy.ToString(SaveOptions.DisableFormatting);
            case "sdt":
                return "sdt" + (wrapper.Element(W + "sdtPr")?.ToString(SaveOptions.DisableFormatting) ?? "");
            default:
                return wrapper.Name.LocalName + string.Concat(wrapper.Attributes().Select(a => $" {a.Name}={a.Value}"));
        }
    }

    public override FieldMark Field(XElement e) => e.Name.LocalName switch
    {
        "fldChar" => (string?)e.Attribute(W + "fldCharType") switch
        {
            "begin" => FieldMark.Begin,
            "separate" => FieldMark.Separate,
            "end" => FieldMark.End,
            _ => FieldMark.None,
        },
        "instrText" => FieldMark.Instruction,
        _ => FieldMark.None,
    };

    public override IEnumerable<XNode> TextNodes(string text)
    {
        var current = new StringBuilder();
        foreach (char c in text)
        {
            if (c is '\t' or '\n')
            {
                if (current.Length > 0) { yield return T(current.ToString()); current.Clear(); }
                yield return new XElement(W + (c == '\t' ? "tab" : "br"));
            }
            else if (c != '\r') current.Append(c);
        }
        if (current.Length > 0) yield return T(current.ToString());
    }

    private static XElement T(string s) => new(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), s);
}

/// <summary>Word-Dokument (DOCX; DOC wird beim Öffnen in DOCX umgewandelt und als DOCX gespeichert).</summary>
internal sealed class DocxDocument : ZipXmlDocument
{
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace W = DocxFlavor.W;
    private readonly bool converted;

    private DocxDocument(string path, byte[] bytes, bool converted) : base(path, bytes, new DocxFlavor()) => this.converted = converted;

    public static DocxDocument Load(string path, byte[] bytes)
    {
        var doc = new DocxDocument(path, bytes, System.IO.Path.GetExtension(path).Equals(".doc", StringComparison.OrdinalIgnoreCase));
        doc.Load();
        return doc;
    }

    public override string OutputExtension => converted ? ".docx" : base.OutputExtension;

    /// <summary>Altes Word-Format (.doc) mit DocSharp in DOCX umwandeln (im Speicher).</summary>
    public static byte[] FromDoc(string path)
    {
        using var reader = new DocSharp.Binary.StructuredStorage.Reader.StructuredStorageReader(path);
        var doc = new DocSharp.Binary.DocFileFormat.WordDocument(reader);
        using var stream = new MemoryStream();
        using (var docx = DocSharp.Binary.OpenXmlLib.WordprocessingML.WordprocessingDocument.Create(stream,
                   DocSharp.Binary.OpenXmlLib.WordprocessingDocumentType.Document))
        {
            DocSharp.Binary.WordprocessingMLMapping.Converter.Convert(doc, docx);
        }
        return stream.ToArray();
    }

    /// <summary>Hauptteil, dann Fuß- und Endnoten, Kopf- und Fußzeilen (über die Beziehungen der Teile gefunden).</summary>
    protected override List<string> Parts(ZipArchive zip)
    {
        string main = Targets(zip, "", "_rels/.rels").FirstOrDefault(t => t.Type.EndsWith("/officeDocument", StringComparison.Ordinal)).Path
                      ?? "word/document.xml";
        string folder = main.Contains('/') ? main[..(main.LastIndexOf('/') + 1)] : "";
        string rels = folder + "_rels/" + main[folder.Length..] + ".rels";
        var related = Targets(zip, folder, rels).ToList();
        var list = new List<string> { main };
        foreach (string type in new[] { "/footnotes", "/endnotes", "/header", "/footer" })
            list.AddRange(related.Where(t => t.Type.EndsWith(type, StringComparison.Ordinal)).Select(t => t.Path).OrderBy(p => p, StringComparer.Ordinal));
        return list;
    }

    private static IEnumerable<(string Type, string Path)> Targets(ZipArchive zip, string folder, string relsPath)
    {
        if (zip.GetEntry(relsPath) is not ZipArchiveEntry entry) yield break;
        XDocument xml;
        using (Stream s = entry.Open()) xml = XDocument.Load(s);
        foreach (XElement r in xml.Root?.Elements(Rel + "Relationship") ?? Enumerable.Empty<XElement>())
        {
            if ((string?)r.Attribute("TargetMode") == "External") continue;
            string type = (string?)r.Attribute("Type") ?? "", target = (string?)r.Attribute("Target") ?? "";
            if (target.Length == 0) continue;
            yield return (type, Resolve(folder, target));
        }
    }

    /// <summary>Ziel einer Beziehung als Pfad im ZIP („../“ und „/“ am Anfang aufgelöst).</summary>
    private static string Resolve(string folder, string target)
    {
        var parts = (target.StartsWith('/') ? target.TrimStart('/') : folder + target).Split('/').ToList();
        var result = new List<string>();
        foreach (string p in parts)
        {
            if (p == "..") { if (result.Count > 0) result.RemoveAt(result.Count - 1); }
            else if (p != "." && p.Length > 0) result.Add(p);
        }
        return string.Join('/', result);
    }

    /// <summary>
    /// Alle Absätze; die in der Ersatzfassung eines Textfelds (mc:Fallback, für alte Word-Fassungen) sind Doppel.
    /// Absätze in gelöschtem Text der Änderungsverfolgung entfallen.
    /// </summary>
    protected override IEnumerable<(XElement, bool)> Paragraphs(XDocument part)
    {
        foreach (XElement p in part.Descendants(W + "p"))
        {
            if (p.Ancestors().Any(a => a.Name == W + "del" || a.Name == W + "moveFrom")) continue;
            yield return (p, p.Ancestors(DocxFlavor.Mc + "Fallback").Any());
        }
    }
}

// ==================================================================== ODT

/// <summary>ODT (OpenDocument-Text): Text steht direkt im Absatz, Spans und Links tragen die Formatierung.</summary>
internal sealed class OdtFlavor : XmlFlavor
{
    public static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    public static readonly XNamespace Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    public override XmlKind Classify(XElement e)
    {
        string name = e.Name.LocalName;
        if (e.Name.Namespace == Office)
            return name == "annotation" ? XmlKind.AnchorStart : name == "annotation-end" ? XmlKind.AnchorEnd : XmlKind.Object;
        if (e.Name.Namespace != Text) return XmlKind.Object;
        return name switch
        {
            "span" or "a" or "meta" => XmlKind.Wrapper,
            "s" or "tab" or "line-break" => XmlKind.Text,
            "soft-page-break" => XmlKind.Drop,
            "bookmark" or "reference-mark" or "toc-mark" or "alphabetical-index-mark" or "user-index-mark" or "change" => XmlKind.AnchorStart,
            _ when name.EndsWith("-start", StringComparison.Ordinal) => XmlKind.AnchorStart,
            _ when name.EndsWith("-end", StringComparison.Ordinal) => XmlKind.AnchorEnd,
            _ => XmlKind.Object,
        };
    }

    public override string TextOf(XElement e) => e.Name.LocalName switch
    {
        "s" => new string(' ', Math.Max(1, (int?)e.Attribute(Text + "c") ?? 1)),
        "tab" => "\t",
        "line-break" => "\n",
        _ => "",
    };

    /// <summary>Leerraum im ODT-Text fällt zu einem Leerzeichen zusammen (wie in HTML).</summary>
    public override string? TextOf(XText t)
    {
        var sb = new StringBuilder();
        bool space = false;
        foreach (char c in t.Value)
        {
            if (c is ' ' or '\t' or '\r' or '\n') { if (!space) sb.Append(' '); space = true; }
            else { sb.Append(c); space = false; }
        }
        return sb.ToString();
    }

    public override XElement Clone(XElement wrapper) => new(wrapper.Name, wrapper.Attributes());

    public override string Key(XElement wrapper) =>
        wrapper.Name.LocalName + string.Concat(wrapper.Attributes().Select(a => $" {a.Name}={a.Value}"));

    public override IEnumerable<XNode> TextNodes(string text)
    {
        var current = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\t' or '\n')
            {
                if (current.Length > 0) { yield return new XText(current.ToString()); current.Clear(); }
                yield return new XElement(Text + (c == '\t' ? "tab" : "line-break"));
                continue;
            }
            if (c == '\r') continue;
            current.Append(c);
            if (c != ' ') continue;
            // Weitere Leerzeichen (ODT würde sie zusammenfassen): als text:s
            int extra = 0;
            while (i + 1 < text.Length && text[i + 1] == ' ') { extra++; i++; }
            if (extra == 0) continue;
            yield return new XText(current.ToString());
            current.Clear();
            yield return new XElement(Text + "s", new XAttribute(Text + "c", extra));
        }
        if (current.Length > 0) yield return new XText(current.ToString());
    }
}

/// <summary>OpenDocument-Text (LibreOffice, ODT): Absätze im Text (content.xml) und in Kopf- und Fußzeilen (styles.xml).</summary>
internal sealed class OdtDocument : ZipXmlDocument
{
    private static readonly XNamespace Text = OdtFlavor.Text;
    private static readonly XNamespace Office = OdtFlavor.Office;
    private static readonly XNamespace Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";

    private OdtDocument(string path, byte[] bytes) : base(path, bytes, new OdtFlavor()) { }

    public static OdtDocument Load(string path)
    {
        var doc = new OdtDocument(path, File.ReadAllBytes(path));
        doc.Load();
        return doc;
    }

    protected override List<string> Parts(ZipArchive zip) => new() { "content.xml", "styles.xml" };

    /// <summary>Absätze und Überschriften im Text bzw. in den Seitenvorlagen; nicht in Kommentaren und Änderungen.</summary>
    protected override IEnumerable<(XElement, bool)> Paragraphs(XDocument part)
    {
        IEnumerable<XElement> roots = part.Root?.Name.LocalName == "document-styles"
            ? part.Descendants(Style + "master-page")
            : part.Descendants(Office + "body");
        foreach (XElement root in roots)
        {
            foreach (XElement p in root.Descendants().Where(e => e.Name == Text + "p" || e.Name == Text + "h"))
            {
                if (p.Ancestors().Any(a => a.Name == Office + "annotation" || a.Name == Text + "tracked-changes")) continue;
                yield return (p, false);
            }
        }
    }
}
