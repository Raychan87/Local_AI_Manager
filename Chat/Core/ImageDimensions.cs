namespace Local_AI_Chat;

/// <summary>
/// Breite und Höhe eines Bildes aus dem Dateikopf (PNG, JPEG, WebP, GIF), ohne das Bild zu dekodieren.
/// Die Galerie braucht das Seitenverhältnis, damit ihre Zeilen schon vor dem Laden der Bilder stimmen.
/// </summary>
internal static class ImageDimensions
{
    public static (int Width, int Height)? Read(string path)
    {
        try
        {
            using FileStream s = File.OpenRead(path);
            var head = new byte[64];
            int n = s.Read(head, 0, head.Length);
            if (n >= 24 && head[0] == 0x89 && head[1] == 'P' && head[2] == 'N' && head[3] == 'G')
                return (BigEndian32(head, 16), BigEndian32(head, 20));
            if (n >= 10 && head[0] == 'G' && head[1] == 'I' && head[2] == 'F')
                return (head[6] | head[7] << 8, head[8] | head[9] << 8);
            if (n >= 30 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F' && head[8] == 'W' && head[9] == 'E')
                return WebP(head);
            if (n >= 4 && head[0] == 0xFF && head[1] == 0xD8)
                return Jpeg(s);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private static int BigEndian32(byte[] b, int i) => b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3];

    private static (int, int)? WebP(byte[] b)
    {
        string chunk = System.Text.Encoding.ASCII.GetString(b, 12, 4);
        return chunk switch
        {
            // verlustbehaftet: 14 Bit Breite/Höhe nach dem Startcode 9D 01 2A
            "VP8 " => ((b[26] | b[27] << 8) & 0x3FFF, (b[28] | b[29] << 8) & 0x3FFF),
            // verlustfrei: 14 Bit Breite-1 und Höhe-1, ab Byte 21
            "VP8L" => (1 + ((b[22] & 0x3F) << 8 | b[21]), 1 + ((b[24] & 0x0F) << 10 | b[23] << 2 | (b[22] & 0xC0) >> 6)),
            // erweitert: 24 Bit Breite-1 und Höhe-1, ab Byte 24
            "VP8X" => (1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16)),
            _ => null,
        };
    }

    /// <summary>JPEG: Marker bis zum ersten SOF-Block durchgehen (C0–CF ohne C4, C8, CC).</summary>
    private static (int, int)? Jpeg(FileStream s)
    {
        s.Position = 2;
        var m = new byte[9];
        while (s.Read(m, 0, 4) == 4)
        {
            if (m[0] != 0xFF) return null;
            int marker = m[1], length = m[2] << 8 | m[3];
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (s.Read(m, 0, 5) != 5) return null;
                return (m[3] << 8 | m[4], m[1] << 8 | m[2]);
            }
            if (length < 2) return null;
            s.Position += length - 2;
        }
        return null;
    }
}
