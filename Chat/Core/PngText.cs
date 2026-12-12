using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>
/// Text-Einträge einer PNG (tEXt, zTXt, iTXt) lesen, ohne das Bild zu dekodieren. Für die Erzeugungsdaten eines
/// angehängten Bildes: "parameters" (A1111-Format, Bild-MCP und andere Programme) oder "lokalki" (Bild-MCP, JSON).
/// </summary>
internal static class PngText
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static Dictionary<string, string> Read(byte[] d)
    {
        var result = new Dictionary<string, string>();
        if (d.Length < 8 || !d.AsSpan(0, 8).SequenceEqual(Signature)) return result;
        int i = 8;
        while (i + 12 <= d.Length)
        {
            int length = (d[i] << 24) | (d[i + 1] << 16) | (d[i + 2] << 8) | d[i + 3];
            if (length < 0 || i + 12 + length > d.Length) break;
            string type = Encoding.ASCII.GetString(d, i + 4, 4);
            if (type == "IEND") break;
            try
            {
                if (type is "tEXt" or "zTXt" or "iTXt" && Entry(type, d.AsSpan(i + 8, length)) is var (key, value))
                    result.TryAdd(key, value);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { }   // kaputter Eintrag: überspringen
            i += 12 + length;
        }
        return result;
    }

    private static (string, string)? Entry(string type, ReadOnlySpan<byte> c)
    {
        int zero = c.IndexOf((byte)0);
        if (zero <= 0) return null;
        string key = Encoding.Latin1.GetString(c[..zero]);
        ReadOnlySpan<byte> rest = c[(zero + 1)..];
        switch (type)
        {
            case "tEXt":
                return (key, Encoding.Latin1.GetString(rest));
            case "zTXt":   // Kompressionsart (0 = zlib), dann die Daten
                return rest.Length < 1 ? null : (key, Encoding.Latin1.GetString(Inflate(rest[1..])));
            default:       // iTXt: Flag, Methode, Sprache\0, übersetztes Stichwort\0, Text (UTF-8)
                if (rest.Length < 2) return null;
                bool compressed = rest[0] == 1;
                rest = rest[2..];
                for (int n = 0; n < 2; n++)
                {
                    int z = rest.IndexOf((byte)0);
                    if (z < 0) return null;
                    rest = rest[(z + 1)..];
                }
                return (key, Encoding.UTF8.GetString(compressed ? Inflate(rest) : rest.ToArray()));
        }
    }

    private static byte[] Inflate(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray());
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        z.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Höchstens so viele Zeichen Erzeugungsdaten je Bild an die KI.</summary>
    private const int MaxChars = 8000;

    /// <summary>
    /// Erzeugungsdaten eines Bildes als Text für die KI: "parameters", sonst "lokalki" (eingerückt); null, wenn das Bild
    /// keine hat. Der Workflow von ComfyUI (Eintrag "prompt") allein ist zu groß und unübersichtlich und bleibt weg.
    /// </summary>
    public static string? GenerationData(byte[] data)
    {
        Dictionary<string, string> text = Read(data);
        string? result = null;
        if (text.TryGetValue("parameters", out string? parameters) && parameters.Trim().Length > 0)
            result = parameters.Trim();
        else if (text.TryGetValue("lokalki", out string? lokalki) && lokalki.Trim().Length > 0)
        {
            try { result = JsonNode.Parse(lokalki)?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }); }
            catch (JsonException) { result = lokalki.Trim(); }
        }
        if (result == null) return null;
        return result.Length > MaxChars ? result[..MaxChars] + "\n… " + Lang.T("common.truncated") : result;
    }
}
