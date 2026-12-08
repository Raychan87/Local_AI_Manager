using System.Text;
using System.Text.RegularExpressions;

namespace Local_AI_Translate;

/// <summary>Stand eines Absatzes im Textdokument.</summary>
internal enum SegmentState
{
    /// <summary>Noch nicht übersetzt.</summary>
    Open,
    /// <summary>Übersetzt.</summary>
    Translated,
    /// <summary>Bleibt wie im Original (ohne Buchstaben oder schon in der Zielsprache).</summary>
    Unchanged,
    /// <summary>Das Modell lieferte keine brauchbare Übersetzung – bleibt wie im Original.</summary>
    Failed,
}

/// <summary>
/// Ein Absatz (bzw. eine Überschrift, Tabellenzelle, Listenzeile) eines Textdokuments, so wie er ans Modell geht:
/// Formatierte Stellen im Satz sind in Marker gefasst (<c>&lt;t1&gt;fett&lt;/t1&gt;</c>), was nicht übersetzt werden
/// darf (Code, Adressen, Bilder, Felder), steht als Platzhalter da (<c>&lt;x1/&gt;</c>).
/// </summary>
internal sealed class TextSegment
{
    public TextSegment(string source, SegmentMarkup markup, bool hidden)
    {
        Source = source;
        Markup = markup;
        Hidden = hidden;
        List<MarkupNode> nodes = Tags.Parse(source, markup) ?? new List<MarkupNode> { new TextNode(Tags.Strip(source)) };
        markup.Leading = Tags.LeadingSlots(nodes);
        Plain = Tags.Plain(nodes, markup).Trim();
    }

    /// <summary>Text mit Markern (geht so ans Modell).</summary>
    public string Source { get; }
    public SegmentMarkup Markup { get; }
    /// <summary>Lesbarer Text ohne Marker (links im Hauptfenster).</summary>
    public string Plain { get; }
    /// <summary>
    /// Nicht angezeigt und nicht gezählt: Doppel desselben Inhalts (DOCX: Ersatzfassung eines Textfelds für alte
    /// Word-Fassungen). Wird trotzdem übersetzt – meist aus dem Zwischenspeicher, weil der Text gleich ist.
    /// </summary>
    public bool Hidden { get; }
    public SegmentState State { get; set; }
    /// <summary>Antwort des Modells, mit Markern.</summary>
    public string? Translation { get; set; }

    /// <summary>Ergebnis als Baum: die Übersetzung (Marker geprüft, notfalls ohne Formatierung) bzw. das Original.</summary>
    public List<MarkupNode> Result() =>
        State == SegmentState.Translated && Translation != null
            ? Tags.Resolve(Translation, Source, Markup)
            : Tags.Parse(Source, Markup) ?? new List<MarkupNode> { new TextNode(Tags.Strip(Source)) };

    /// <summary>Lesbarer Text des Ergebnisses (rechts im Hauptfenster).</summary>
    public string PlainResult => State == SegmentState.Translated ? Tags.Plain(Result(), Markup).Trim() : Plain;
}

/// <summary>Was in einem Absatz an Markern steckt.</summary>
internal sealed class SegmentMarkup
{
    /// <summary>Anzahl der formatierten Stellen (<c>&lt;t1&gt;</c> … <c>&lt;tN&gt;</c>).</summary>
    public int Spans { get; set; }
    /// <summary>Lesbarer Text je Platzhalter (<c>&lt;x1/&gt;</c> … ), z. B. der Code bei Markdown; leer bei Bildern.</summary>
    public List<string> Slots { get; } = new();
    /// <summary>Platzhalter, die im Original vor jedem Text stehen (bleiben bei der Ersatzlösung vorn).</summary>
    public HashSet<int> Leading { get; set; } = new();
    /// <summary>Die Platzhalter müssen in ihrer Reihenfolge bleiben (DOCX: Felder aus mehreren Teilen).</summary>
    public bool Ordered { get; set; }
}

internal abstract record MarkupNode;
internal sealed record TextNode(string Text) : MarkupNode;
internal sealed record SpanNode(int Id, List<MarkupNode> Children) : MarkupNode;
internal sealed record SlotNode(int Id) : MarkupNode;

/// <summary>
/// Marker in Absätzen: <c>&lt;tN&gt;…&lt;/tN&gt;</c> umschließt eine formatierte Stelle, <c>&lt;xN/&gt;</c> ist ein
/// Platzhalter. Die Antwort des Modells wird geprüft: Stimmen die Marker nicht (falsch verschachtelt, unbekannt),
/// bekommt der ganze Absatz die Formatierung seines Anfangs; fehlende Platzhalter werden ergänzt (vorn bzw. am Ende),
/// doppelte entfallen – so geht nichts verloren, was nicht übersetzt werden darf (Bilder, Felder, Code, Adressen).
/// </summary>
internal static class Tags
{
    private static readonly Regex Token = new(@"<(/?)t(\d{1,3})>|<x(\d{1,3})\s*/>", RegexOptions.Compiled);
    private static readonly Regex LineBreaks = new(@"\s*\r?\n\s*", RegexOptions.Compiled);

    public static string Open(int id) => $"<t{id}>";
    public static string Close(int id) => $"</t{id}>";
    public static string Slot(int id) => $"<x{id}/>";

    /// <summary>Text mit Markern in einen Baum zerlegen; null = Marker passen nicht zusammen.</summary>
    public static List<MarkupNode>? Parse(string s, SegmentMarkup markup)
    {
        var root = new List<MarkupNode>();
        var stack = new Stack<(int Id, List<MarkupNode> Outer)>();
        List<MarkupNode> current = root;
        int pos = 0;
        foreach (Match t in Token.Matches(s))
        {
            if (t.Index > pos) current.Add(new TextNode(s[pos..t.Index]));
            pos = t.Index + t.Length;
            if (t.Groups[3].Success)
            {
                int slot = int.Parse(t.Groups[3].Value);
                if (slot < 1 || slot > markup.Slots.Count) return null;
                current.Add(new SlotNode(slot));
                continue;
            }
            int id = int.Parse(t.Groups[2].Value);
            if (id < 1 || id > markup.Spans) return null;
            if (t.Groups[1].Value.Length == 0)
            {
                var children = new List<MarkupNode>();
                current.Add(new SpanNode(id, children));
                stack.Push((id, current));
                current = children;
            }
            else
            {
                if (stack.Count == 0 || stack.Peek().Id != id) return null;
                current = stack.Pop().Outer;
            }
        }
        if (stack.Count > 0) return null;
        if (pos < s.Length) current.Add(new TextNode(s[pos..]));
        return root;
    }

    /// <summary>Alle Marker entfernen.</summary>
    public static string Strip(string s) => Token.Replace(s, "");

    /// <summary>Übersetzung prüfen und als Baum liefern (siehe Klassenbeschreibung).</summary>
    public static List<MarkupNode> Resolve(string translation, string source, SegmentMarkup markup)
    {
        // Ein Absatz ohne Zeilenumbruch bleibt einzeilig (Überschriften, Tabellenzellen)
        if (!source.Contains('\n')) translation = LineBreaks.Replace(translation.Trim(), " ");
        List<MarkupNode>? nodes = Parse(translation, markup);
        var seen = new HashSet<int>();
        if (nodes != null)
        {
            var order = new List<int>();
            nodes = Prune(nodes, seen, order);
            if (markup.Ordered && order.Zip(order.Skip(1)).Any(p => p.First > p.Second)) nodes = null;
        }
        if (nodes == null)
        {
            nodes = new List<MarkupNode> { new TextNode(Strip(translation)) };
            seen.Clear();
        }
        // Fehlende Platzhalter ergänzen: die vom Anfang vorn, alle anderen am Ende (in ihrer Reihenfolge)
        var missing = Enumerable.Range(1, markup.Slots.Count).Where(i => !seen.Contains(i)).ToList();
        nodes.InsertRange(0, missing.Where(markup.Leading.Contains).Select(i => (MarkupNode)new SlotNode(i)));
        nodes.AddRange(missing.Where(i => !markup.Leading.Contains(i)).Select(i => (MarkupNode)new SlotNode(i)));
        return nodes;
    }

    /// <summary>Doppelte Platzhalter entfernen (der erste bleibt), Reihenfolge merken.</summary>
    private static List<MarkupNode> Prune(List<MarkupNode> nodes, HashSet<int> seen, List<int> order)
    {
        var result = new List<MarkupNode>();
        foreach (MarkupNode n in nodes)
        {
            switch (n)
            {
                case SlotNode slot:
                    if (seen.Add(slot.Id)) { result.Add(slot); order.Add(slot.Id); }
                    break;
                case SpanNode span:
                    result.Add(span with { Children = Prune(span.Children, seen, order) });
                    break;
                default:
                    result.Add(n);
                    break;
            }
        }
        return result;
    }

    /// <summary>Platzhalter, die vor jedem Text stehen.</summary>
    public static HashSet<int> LeadingSlots(List<MarkupNode> nodes)
    {
        var leading = new HashSet<int>();
        bool Walk(List<MarkupNode> list)
        {
            foreach (MarkupNode n in list)
            {
                switch (n)
                {
                    case TextNode t when t.Text.Trim().Length > 0: return false;
                    case SlotNode s: leading.Add(s.Id); break;
                    case SpanNode span when !Walk(span.Children): return false;
                }
            }
            return true;
        }
        Walk(nodes);
        return leading;
    }

    /// <summary>Lesbarer Text des Baums (Platzhalter mit ihrem Anzeigetext).</summary>
    public static string Plain(List<MarkupNode> nodes, SegmentMarkup markup)
    {
        var sb = new StringBuilder();
        void Walk(List<MarkupNode> list)
        {
            foreach (MarkupNode n in list)
            {
                switch (n)
                {
                    case TextNode t: sb.Append(t.Text); break;
                    case SlotNode s: sb.Append(markup.Slots[s.Id - 1]); break;
                    case SpanNode span: Walk(span.Children); break;
                }
            }
        }
        Walk(nodes);
        return sb.ToString();
    }

    /// <summary>Enthält der Text Marker? (Dann bekommt das Chat-Modell einen Hinweis, sie zu behalten.)</summary>
    public static bool HasTags(string s) => Token.IsMatch(s);
}

/// <summary>
/// Textdokument (DOCX, DOC, ODT, TXT, Markdown, AsciiDoc): in Absätze zerlegt, die einzeln übersetzt werden; gespeichert
/// wird im selben Format („Name.de.docx“ neben dem Original; DOC wird zu DOCX). Aufbau, Formatierung, Bilder und Code
/// bleiben erhalten.
/// </summary>
internal abstract class TextDocument
{
    /// <summary>Unterstützte Endungen (klein).</summary>
    public static readonly string[] Extensions = { ".docx", ".doc", ".odt", ".txt", ".md", ".markdown", ".adoc", ".asciidoc", ".asc" };

    public static bool IsSupported(string path) => Extensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Datei öffnen und in Absätze zerlegen; DocumentException mit lesbarer Meldung, wenn das nicht geht.</summary>
    public static TextDocument Open(string path)
    {
        if (!File.Exists(path)) throw new DocumentException($"Die Datei {System.IO.Path.GetFileName(path)} gibt es nicht (mehr).");
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        try
        {
            TextDocument doc = ext switch
            {
                ".docx" => DocxDocument.Load(path, File.ReadAllBytes(path)),
                ".doc" => DocxDocument.Load(path, DocxDocument.FromDoc(path)),
                ".odt" => OdtDocument.Load(path),
                ".md" or ".markdown" => new MarkdownDocument(path),
                ".adoc" or ".asciidoc" or ".asc" => new AsciiDocDocument(path),
                ".txt" => new PlainTextDocument(path),
                _ => throw new DocumentException($"{System.IO.Path.GetFileName(path)}: Dieses Format wird nicht unterstützt."),
            };
            if (doc.Segments.Count == 0) throw new DocumentException($"{doc.Name}: Kein Text zum Übersetzen gefunden.");
            return doc;
        }
        catch (DocumentException) { throw; }
        catch (IOException ex) { throw new DocumentException($"{System.IO.Path.GetFileName(path)} lässt sich nicht lesen: {ex.Message}"); }
        catch (UnauthorizedAccessException) { throw new DocumentException($"Kein Zugriff auf {System.IO.Path.GetFileName(path)}."); }
        catch (Exception ex) when (ext == ".doc")
        {
            throw new DocumentException($"{System.IO.Path.GetFileName(path)} lässt sich nicht umwandeln ({ex.Message}). " +
                                        "Bitte in Word als .docx speichern und diese Datei öffnen.");
        }
        catch (Exception ex)
        {
            throw new DocumentException($"{System.IO.Path.GetFileName(path)} lässt sich nicht lesen – beschädigt oder kein " +
                                        $"gültiges {ext.TrimStart('.').ToUpperInvariant()} ({ex.Message}).");
        }
    }

    protected TextDocument(string path) => Path = path;

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public List<TextSegment> Segments { get; } = new();

    /// <summary>Angezeigte Absätze (ohne Doppel).</summary>
    public IEnumerable<TextSegment> Visible => Segments.Where(s => !s.Hidden);

    /// <summary>Endung der übersetzten Datei (DOC → .docx, sonst wie das Original).</summary>
    public virtual string OutputExtension => System.IO.Path.GetExtension(Path);

    /// <summary>Ergebnis neben dem Original: „Name.de.docx“ (Kürzel der Zielsprache).</summary>
    public string OutputPath(Language target) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path) ?? "",
            System.IO.Path.GetFileNameWithoutExtension(Path) + "." + target.Code + OutputExtension);

    public bool AnyTranslated => Segments.Any(s => s.State == SegmentState.Translated);
    public bool AllDone => Segments.All(s => s.State != SegmentState.Open);

    /// <summary>Ganzer Text (für die Spracherkennung).</summary>
    public string PlainText => string.Join("\n\n", Visible.Select(s => s.Plain));

    /// <summary>Alle Übersetzungen verwerfen (neu übersetzen, z. B. in eine andere Sprache).</summary>
    public void Reset()
    {
        foreach (TextSegment s in Segments) { s.State = SegmentState.Open; s.Translation = null; }
    }

    /// <summary>Übersetztes Dokument schreiben (nicht übersetzte Absätze wie im Original).</summary>
    public void Save(string path)
    {
        // Erst in eine Nachbardatei, dann ersetzen: bricht das Schreiben ab, bleibt eine ältere Fassung heil
        string temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write)) Write(stream);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    protected abstract void Write(Stream output);

    protected TextSegment AddSegment(string source, SegmentMarkup markup, bool hidden = false)
    {
        var segment = new TextSegment(source, markup, hidden);
        Segments.Add(segment);
        return segment;
    }

    /// <summary>Ist in dem Text etwas zu übersetzen (mindestens ein Buchstabe)?</summary>
    protected static bool HasLetters(string s) => s.Any(char.IsLetter);
}

/// <summary>
/// Textdokument übersetzen: Absatz für Absatz, gleiche Absätze nur einmal (Tabellen, Kopfzeilen, Doppel von Textfeldern).
/// Absätze ohne Buchstaben oder schon in der Zielsprache bleiben wie im Original. Fertige Absätze werden übersprungen,
/// so geht es nach „Abbrechen“ dort weiter.
/// </summary>
internal sealed class TextDocumentTranslator
{
    private readonly BlockTranslator translator;

    public TextDocumentTranslator(BlockTranslator translator) => this.translator = translator;

    /// <param name="source">Gewählte Quellsprache; null = am Dokument erkennen (unklar: das Modell bestimmt sie).</param>
    /// <param name="onSegment">Nach jedem Absatz (auch unverändert gebliebenen).</param>
    /// <param name="beforeSegment">Vor jeder Anfrage ans Modell (Hintergrund: hier wird bei Pause gewartet).</param>
    public async Task TranslateAsync(TextDocument doc, Language? source, Language target, Settings settings,
        Action<TextSegment> onSegment, Action<string> onStatus, CancellationToken ct, Func<CancellationToken, Task>? beforeSegment = null)
    {
        source ??= Languages.Detect(doc.PlainText);
        var done = new Dictionary<string, string>();
        foreach (TextSegment s in doc.Segments.Where(s => s.State == SegmentState.Translated && s.Translation != null))
            done.TryAdd(s.Source, s.Translation!);
        int total = doc.Visible.Count(), number = 0;
        foreach (TextSegment segment in doc.Segments)
        {
            ct.ThrowIfCancellationRequested();
            if (!segment.Hidden) number++;
            if (segment.State is SegmentState.Translated or SegmentState.Unchanged) continue;
            string plain = segment.Plain;
            if (!plain.Any(char.IsLetter)
                || (target.Code != Languages.RomajiCode && plain.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 4
                    && Languages.Detect(plain)?.Code == target.Code))
            {
                segment.State = SegmentState.Unchanged;
                onSegment(segment);
                continue;
            }
            if (!done.TryGetValue(segment.Source, out string? translation))
            {
                if (beforeSegment != null) await beforeSegment(ct);   // Hintergrund: Pause abwarten
                onStatus($"Übersetze Absatz {number}/{total} …");
                translation = await translator.TranslateTextAsync(segment.Source, source, target, settings, onStatus, ct);
                if (translation.Length > 0) done[segment.Source] = translation;
            }
            segment.Translation = translation.Length > 0 ? translation : null;
            segment.State = translation.Length > 0 ? SegmentState.Translated : SegmentState.Failed;
            onSegment(segment);
        }
    }
}
