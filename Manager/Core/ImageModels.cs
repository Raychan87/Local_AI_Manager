using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Local_AI_Manager;

internal sealed record ImageFile(string Name, string Folder, string? Url, long Size, string? Sha256, string? Page, string? License, bool Exists);

/// <summary>
/// Bildmodelle für die Rezepte laden (Quellen: ComfyUI-MCP\models.json; welche fehlen, sagt ImageCatalog).
/// Geladen wird nach Tools\ComfyUI\ComfyUI\models\&lt;Ordner&gt;, erst als .part, mit SHA256-Prüfung.
/// </summary>
internal static class ImageModels
{
    private static readonly HttpClient http = Create();

    private static HttpClient Create()
    {
        var h = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Local_AI_Manager", "1.0"));
        return h;
    }

    /// <summary>Eine Datei laden und prüfen. Anmeldung: HF_TOKEN (huggingface.co) bzw. CIVITAI_TOKEN (civitai.com).</summary>
    public static async Task LoadAsync(ImageFile file, string modelsFolder, IProgress<(long Read, long Total)> progress, CancellationToken ct)
    {
        if (file.Url == null) throw new Exception($"Für {file.Name} ist keine Download-Quelle bekannt.");
        string target = Path.Combine(modelsFolder, file.Folder, file.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        string? token = file.Url.Contains("huggingface.co") ? EnvVar("HF_TOKEN") : file.Url.Contains("civitai.com") ? EnvVar("CIVITAI_TOKEN") : null;
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage r = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if ((int)r.StatusCode is 401 or 403)
            throw new Exception($"{file.Name}: Download verlangt eine Anmeldung ({(file.Url.Contains("civitai") ? "CIVITAI_TOKEN" : "HF_TOKEN")} setzen) – oder von Hand laden: {file.Page}");
        r.EnsureSuccessStatusCode();
        long total = r.Content.Headers.ContentLength ?? file.Size;
        string part = target + ".part";
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (Stream source = await r.Content.ReadAsStreamAsync(ct))
        await using (FileStream fs = File.Create(part))
        {
            var buffer = new byte[1 << 20];
            long readBytes = 0, latest = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                sha.AppendData(buffer, 0, n);
                readBytes += n;
                if (readBytes - latest > (16 << 20)) { latest = readBytes; progress.Report((readBytes, total)); }
            }
            progress.Report((readBytes, total));
        }
        string actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (file.Sha256 != null && !string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            throw new Exception($"{file.Name}: Prüfsumme stimmt nicht (Download beschädigt oder Datei geändert) – gelöscht.");
        }
        File.Move(part, target, true);
    }

    private static string? EnvVar(string name) => AccessKeys.Read(name);
}
