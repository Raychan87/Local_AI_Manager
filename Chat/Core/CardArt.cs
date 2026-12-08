using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Local_AI_Chat;

/// <summary>
/// Vorschaubilder der Prompt-Karten im Bilder-Reiter: das Bildpaket von „danbooru_tag_mochi“ (bosen12, Kartenbilder unter
/// CC BY 4.0) von GitHub laden und nach <c>&lt;Datenordner&gt;\cards\</c> entpacken. Nur auf Wunsch des Nutzers (Knopf in der
/// Oberfläche). Die Oberfläche bekommt die Zuordnung Tag → Datei aus <c>manifest.json</c>; die Bilder liegen dann unter
/// https://data.local/cards/thumb/….
/// </summary>
internal static class CardArt
{
    /// <summary>Release mit den Kartenbildern (nur jugendfreie Bilder; 200 × 292 px, WebP).</summary>
    public const string Release = "card-art-v14";
    private const string ThumbsUrl = "https://github.com/bosen12/danbooru_tag_mochi/releases/download/" + Release + "/card-art-thumbs.zip";

    /// <summary>Nennung laut NOTICE des Projekts (CC BY 4.0).</summary>
    public const string Credit = "card art from danbooru_tag_mochi by bosen12";

    private static string Folder => Path.Combine(Settings.DataFolder, "cards");
    private static string ThumbFolder => Path.Combine(Folder, "thumb");
    private static string ManifestPath => Path.Combine(Folder, "manifest.json");

    /// <summary>Tag → Dateiname (ohne Ordner); null, wenn das Paket noch nicht geladen ist.</summary>
    public static JsonObject? Files()
    {
        try
        {
            if (!File.Exists(ManifestPath) || !Directory.Exists(ThumbFolder)) return null;
            if (JsonNode.Parse(File.ReadAllText(ManifestPath)) is not JsonObject manifest) return null;
            var files = new JsonObject();
            foreach ((string tag, JsonNode? entry) in manifest)
                if (entry?["file"]?.GetValue<string>() is string file && SafeName(file)) files[tag] = file;
            return files;
        }
        catch { return null; }
    }

    /// <summary>Paket laden und entpacken; <paramref name="progress"/> bekommt 0…1 (Download) und den Stand als Text.</summary>
    public static async Task DownloadAsync(Action<double, string> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        string zip = Path.Combine(Folder, "download.zip.part");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Local-AI-Chat");
            using HttpResponseMessage r = await http.GetAsync(ThumbsUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            r.EnsureSuccessStatusCode();
            long total = r.Content.Headers.ContentLength ?? 0;
            await using Stream source = await r.Content.ReadAsStreamAsync(ct);
            await using (var target = File.Create(zip))
            {
                var buffer = new byte[81920];
                long done = 0, lastReport = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    done += n;
                    if (done - lastReport > 1_000_000 || done == total)
                    {
                        lastReport = done;
                        progress(total > 0 ? (double)done / total : 0, $"Kartenbilder werden geladen … {done / 1048576} von {total / 1048576} MB");
                    }
                }
            }
        }
        progress(1, "Kartenbilder werden entpackt …");
        await Task.Run(() => Extract(zip), ct);
        File.Delete(zip);
    }

    /// <summary>Nur cards/thumb/*.webp und cards/manifest.json übernehmen – ohne Unterordner, ohne Ausbruch aus dem Ordner.</summary>
    private static void Extract(string zip)
    {
        Directory.CreateDirectory(ThumbFolder);
        using ZipArchive archive = ZipFile.OpenRead(zip);
        foreach (ZipArchiveEntry e in archive.Entries)
        {
            string name = e.FullName.Replace('\\', '/');
            if (name == "cards/manifest.json") e.ExtractToFile(ManifestPath + ".new", overwrite: true);
            else if (name.StartsWith("cards/thumb/", StringComparison.Ordinal) && name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                     && SafeName(name["cards/thumb/".Length..]))
                e.ExtractToFile(Path.Combine(ThumbFolder, name["cards/thumb/".Length..]), overwrite: true);
        }
        // Manifest zuletzt: erst dann gilt das Paket als vollständig
        if (File.Exists(ManifestPath + ".new")) File.Move(ManifestPath + ".new", ManifestPath, overwrite: true);
    }

    private static bool SafeName(string file) =>
        file.Length > 0 && file.IndexOfAny(new[] { '/', '\\', ':' }) < 0 && !file.Contains("..", StringComparison.Ordinal);
}
