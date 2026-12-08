using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Local_KI_Chat;

/// <summary>
/// Vorschau für Dateien, die keine Textdateien sind (Dateibereich und Anhänge), ohne Zusatz-Bibliotheken:
/// Bilder als data-URL, PDF für den eingebauten Viewer von WebView2 (nur Windows), XLSX als Tabelle, DOCX als Text.
/// Alles andere: nur Infos (die Oberfläche bietet „Mit Standardprogramm öffnen“).
/// </summary>
internal static class FilePreview
{
    private const long MaxImageBytes = 25_000_000;
    private const long MaxPdfBytes = 40_000_000;
    private const int MaxRows = 500, MaxColumns = 50, MaxSheets = 20, MaxTextChars = 1_000_000;

    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".bmp"] = "image/bmp", [".ico"] = "image/x-icon",
    };

    public static bool IsImage(string path) => ImageTypes.ContainsKey(Path.GetExtension(path));

    /// <summary>MIME-Typ für Anhänge aus dem Dateibereich (Text erkennt der Chat selbst an Endung und Inhalt).</summary>
    public static string MimeType(string path) =>
        ImageTypes.TryGetValue(Path.GetExtension(path), out string? mime) ? mime
        : Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "application/pdf" : "application/octet-stream";

    /// <summary>Vorschau als JSON: kind = image | pdf | table | document | other (dazu ggf. ein Hinweis in note).</summary>
    public static JsonObject Build(string full)
    {
        var info = new FileInfo(full);
        string ext = info.Extension.ToLowerInvariant();
        var result = new JsonObject { ["kind"] = "other", ["modified"] = info.LastWriteTime.ToString("dd.MM.yyyy HH:mm") };
        try
        {
            if (ImageTypes.TryGetValue(ext, out string? mime))
            {
                if (info.Length > MaxImageBytes) result["note"] = "Bild zu groß für die Vorschau.";
                else { result["kind"] = "image"; result["data"] = $"data:{mime};base64,{Convert.ToBase64String(File.ReadAllBytes(full))}"; }
            }
            else if (ext == ".pdf")
            {
                if (!OperatingSystem.IsWindows()) result["note"] = "PDF-Vorschau gibt es nur unter Windows.";
                else if (info.Length > MaxPdfBytes) result["note"] = "PDF zu groß für die Vorschau.";
                else { result["kind"] = "pdf"; result["data"] = Convert.ToBase64String(File.ReadAllBytes(full)); }
            }
            else if (ext is ".xlsx" or ".xlsm")
            {
                result["kind"] = "table";
                result["sheets"] = ReadXlsx(full);
                result["note"] = "Nur Werte (ohne Formatierung; Datumsangaben erscheinen als Zahl). Höchstens " + MaxRows + " Zeilen und " + MaxColumns + " Spalten je Blatt.";
            }
            else if (ext is ".docx" or ".docm")
            {
                result["kind"] = "document";
                result["text"] = ReadDocx(full);
                result["note"] = "Nur der Text, ohne Formatierung und Bilder.";
            }
            else if (ext is ".xls" or ".doc")
                result["note"] = "Das alte Office-Format lässt sich hier nicht anzeigen.";
        }
        catch (Exception ex)
        {
            AppLog.Error(ex);
            result["kind"] = "other";
            result["note"] = "Vorschau nicht möglich: " + ex.Message;
        }
        return result;
    }

    // ------------------------------------------------------------------ XLSX (Office Open XML, ZIP)

    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Package = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static JsonArray ReadXlsx(string full)
    {
        using ZipArchive zip = ZipFile.OpenRead(full);
        XDocument? Load(string name) => zip.GetEntry(name) is ZipArchiveEntry e ? XDocument.Load(e.Open()) : null;

        List<string> shared = Load("xl/sharedStrings.xml")?.Root?.Elements(Sheet + "si")
            .Select(si => string.Concat(si.Descendants(Sheet + "t").Select(t => t.Value))).ToList() ?? new();
        var targets = (Load("xl/_rels/workbook.xml.rels")?.Root?.Elements(Package + "Relationship") ?? [])
            .ToDictionary(r => (string?)r.Attribute("Id") ?? "", r => (string?)r.Attribute("Target") ?? "");
        var sheets = new JsonArray();
        foreach (XElement s in (Load("xl/workbook.xml")?.Root?.Element(Sheet + "sheets")?.Elements(Sheet + "sheet") ?? []).Take(MaxSheets))
        {
            string target = targets.GetValueOrDefault((string?)s.Attribute(Rel + "id") ?? "") ?? "";
            string path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            XDocument? data = Load(path);
            if (data == null) continue;
            var rows = new List<List<string>>();
            int width = 0;
            foreach (XElement row in data.Descendants(Sheet + "row"))
            {
                if (rows.Count >= MaxRows) break;
                // fehlende Zeilen (r) auffüllen, damit die Zeilennummern stimmen
                if (int.TryParse((string?)row.Attribute("r"), out int r)) while (rows.Count < Math.Min(r - 1, MaxRows)) rows.Add(new());
                if (rows.Count >= MaxRows) break;
                var cells = new List<string>();
                foreach (XElement c in row.Elements(Sheet + "c"))
                {
                    int col = Column((string?)c.Attribute("r")) ?? cells.Count;
                    if (col >= MaxColumns) continue;
                    while (cells.Count < col) cells.Add("");
                    cells.Add(CellText(c, shared));
                }
                while (cells.Count > 0 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
                width = Math.Max(width, cells.Count);
                rows.Add(cells);
            }
            while (rows.Count > 0 && rows[^1].Count == 0) rows.RemoveAt(rows.Count - 1);
            sheets.Add(new JsonObject
            {
                ["name"] = (string?)s.Attribute("name") ?? "Blatt",
                ["rows"] = new JsonArray(rows.Select(r => (JsonNode)new JsonArray(Enumerable.Range(0, width)
                    .Select(i => (JsonNode?)JsonValue.Create(i < r.Count ? r[i] : "")).ToArray())).ToArray()),
            });
        }
        return sheets;
    }

    /// <summary>Spalte aus einer Zellangabe wie „AB12“ (0-basiert).</summary>
    private static int? Column(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        int col = 0, i = 0;
        for (; i < reference.Length && char.IsLetter(reference[i]); i++) col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
        return i == 0 ? null : col - 1;
    }

    private static string CellText(XElement c, List<string> shared)
    {
        string? type = (string?)c.Attribute("t");
        string value = c.Element(Sheet + "v")?.Value ?? "";
        return type switch
        {
            "s" => int.TryParse(value, out int i) && i >= 0 && i < shared.Count ? shared[i] : "",
            "inlineStr" => string.Concat(c.Descendants(Sheet + "t").Select(t => t.Value)),
            "b" => value == "1" ? "WAHR" : "FALSCH",
            _ => value,
        };
    }

    // ------------------------------------------------------------------ DOCX

    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static string ReadDocx(string full)
    {
        using ZipArchive zip = ZipFile.OpenRead(full);
        ZipArchiveEntry entry = zip.GetEntry("word/document.xml") ?? throw new Exception("kein Word-Dokument");
        XDocument doc = XDocument.Load(entry.Open());
        var text = new StringBuilder();
        foreach (XElement p in doc.Descendants(Word + "p"))
        {
            if (text.Length > MaxTextChars) { text.Append("\n… (gekürzt)"); break; }
            foreach (XElement e in p.Descendants())
            {
                if (e.Name == Word + "t") text.Append(e.Value);
                else if (e.Name == Word + "tab") text.Append('\t');
                else if (e.Name == Word + "br" || e.Name == Word + "cr") text.Append('\n');
            }
            text.Append('\n');
        }
        return text.ToString().TrimEnd();
    }
}
