using System.Reflection;
using System.Text.RegularExpressions;
using Kawazu;

namespace Local_AI_Translate;

/// <summary>
/// Japanisch → Rōmaji (Hepburn) offline mit Kawazu/NMeCab und dem IPADIC-Wörterbuch. Das Wörterbuch steckt in der exe
/// und wird beim ersten Aufruf nach %APPDATA%\Local_AI\Translate\IpaDic (Linux ~/.config/Local_AI/Translate/IpaDic) entpackt (≈ 53 MB, einmalig).
/// </summary>
internal static class Romaji
{
    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static KawazuConverter? converter;

    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Local_AI", "Translate", "IpaDic");

    /// <summary>Japanischen Text umschreiben; Zeilen und Absätze bleiben erhalten.</summary>
    public static async Task<string> TransliterateAsync(string japanese, CancellationToken ct = default)
    {
        await Lock.WaitAsync(ct);
        try
        {
            converter ??= await Task.Run(Load, ct);
            var lines = japanese.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (lines[i].Trim().Length == 0) { lines[i] = ""; continue; }
                lines[i] = Smooth(await converter.Convert(lines[i], To.Romaji, Mode.Spaced, RomajiSystem.Hepburn));
            }
            return string.Join("\n", lines);
        }
        finally { Lock.Release(); }
    }

    private static KawazuConverter Load()
    {
        Extract();
        return new KawazuConverter(Folder);
    }

    /// <summary>Wörterbuch aus der exe entpacken, falls es fehlt oder die Größe nicht stimmt.</summary>
    private static void Extract()
    {
        Assembly a = typeof(Romaji).Assembly;
        Directory.CreateDirectory(Folder);
        foreach (string name in a.GetManifestResourceNames().Where(n => n.StartsWith("IpaDic/", StringComparison.Ordinal)))
        {
            using Stream source = a.GetManifestResourceStream(name)!;
            string target = Path.Combine(Folder, name["IpaDic/".Length..]);
            if (File.Exists(target) && new FileInfo(target).Length == source.Length) continue;
            string tmp = target + ".tmp";
            using (FileStream f = File.Create(tmp)) source.CopyTo(f);
            File.Move(tmp, target, true);
        }
    }

    // Kawazu trennt Morpheme mit Leerzeichen: „masho u“, „shi te i masu“, „mashi ta“, und setzt Leerzeichen vor Satzzeichen.
    private static readonly Regex BeforePunctuation = new(@"\s+([,.!?;:)\]」』])", RegexOptions.Compiled);
    private static readonly Regex AfterBracket = new(@"([(\[「『])\s+", RegexOptions.Compiled);
    private static readonly Regex Endings = new(@"(?<=\p{L}) (u|ta|te|da|tara|tari|ba|masu|mashita|mashou|masen|nai|nakatta|reru|rareru|seru|saseru)(?=\b)", RegexOptions.Compiled);
    private static readonly Regex MultiSpace = new(@" {2,}", RegexOptions.Compiled);
    // Partikel は/へ werden „wa“/„e“ gesprochen; Kawazu schreibt sie als eigenes Wort „ha“/„he“
    private static readonly Regex ParticleWa = new(@"(?<= )ha(?= |[,.!?]|$)", RegexOptions.Compiled);
    private static readonly Regex ParticleE = new(@"(?<= )he(?= |[,.!?]|$)", RegexOptions.Compiled);
    private static readonly Regex SentenceStart = new(@"([.!?] )(\p{Ll})", RegexOptions.Compiled);

    private static string Smooth(string s)
    {
        s = MultiSpace.Replace(s, " ").Trim();
        s = ParticleWa.Replace(s, "wa");
        s = ParticleE.Replace(s, "e");
        // Endungen mehrfach anhängen: „shi te i masu“ → „shite i masu“, „ari mashi tara“ → „ari mashitara“
        for (int i = 0; i < 3; i++) s = Endings.Replace(s, "$1");
        s = BeforePunctuation.Replace(s, "$1");
        s = AfterBracket.Replace(s, "$1");
        s = SentenceStart.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
        if (s.Length > 0) s = char.ToUpperInvariant(s[0]) + s[1..];
        return s;
    }
}
