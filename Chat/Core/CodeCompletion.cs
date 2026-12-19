using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>
/// Vervollständigung im Code-Editor (Chat Stufe 2, Entscheidungen des Nutzers 19.12.2026): nach einer Tipp-Pause bzw. auf
/// Alt+\ ein Vorschlag an der Schreibmarke, mehrere Zeilen, ca. 64 Token, endet an einer Leerzeile. Weg:
/// <list type="bullet">
/// <item>llama-swap-Modell → /infill (llama.cpp, braucht FIM-Token im Modell). Antwortet das Modell mit 404/405/501
/// (kein llama.cpp bzw. keine FIM-Token), gilt es bis zum Neustart als „ohne FIM“ und geht über den Chat-Endpunkt.</item>
/// <item>externe Anbieter → Chat-Endpunkt mit kurzer Anweisung (langsamer, kostet Token).</item>
/// </list>
/// Immer nur eine Anfrage gleichzeitig: eine neue bricht die laufende ab.
/// </summary>
internal sealed class CodeCompletion
{
    private const int MaxTokens = 64;
    private const int ChatMaxTokens = 512;   // Modelle mit Denkblock brauchen Platz davor; gekürzt wird danach
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly LlmClient llm;
    private readonly ConcurrentDictionary<string, bool> withoutInfill = new();
    private CancellationTokenSource? running;
    private int runningId;

    public CodeCompletion(LlmClient llm) => this.llm = llm;

    public sealed record Extra(string Path, string Text);
    public sealed record Result(string Text, string Way);

    /// <summary>Laufende Anfrage abbrechen (Weitertippen, Esc, anderer Reiter); mit id nur, wenn sie noch die laufende ist.</summary>
    public void Stop(int? id = null)
    {
        if (id == null || id == runningId) Interlocked.Exchange(ref running, null)?.Cancel();
    }

    /// <summary>
    /// Kommentar an der Schreibmarke (Entscheidungen des Nutzers 19.12.2026): steht dort nur ein Kommentarzeichen, erklärt
    /// die KI den Code. Kind: "line" (Code davor in derselben Zeile), "block" (Funktion bzw. Block darunter, eine Zeile),
    /// "doc" (Doku-Zeichen wie /// oder /**: vollständiger Doku-Kommentar im Stil der Sprache). Examples: vorhandene
    /// Kommentare der Datei, damit die KI deren Sprache übernimmt.
    /// </summary>
    public sealed record Comment(string Kind, string Marker, string Code, string Examples);

    /// <summary>Vorschlag holen. Abgebrochen (durch eine neuere Anfrage oder Stop): null.</summary>
    public async Task<Result?> CompleteAsync(int id, string model, string path, string language, string prefix, string suffix,
                                             IReadOnlyList<Extra> extra, Comment? comment = null)
    {
        var cts = new CancellationTokenSource(Timeout);
        Interlocked.Exchange(ref running, cts)?.Cancel();
        runningId = id;
        try
        {
            if (comment != null) return new Result(await CommentAsync(model, language, comment, cts.Token), "comment");
            if (!Providers.IsExternal(model) && !withoutInfill.ContainsKey(model))
            {
                try { return new Result(Trim(await InfillAsync(model, prefix, suffix, extra, cts.Token), suffix), "infill"); }
                catch (LlmException ex) when (ex.Status is 404 or 405 or 501)
                {
                    withoutInfill[model] = true;
                    AppLog.Info($"Vervollständigung: {model} ohne /infill (Status {ex.Status}), weiter über den Chat-Endpunkt");
                }
            }
            return new Result(Trim(await ChatAsync(model, path, language, prefix, suffix, extra, cts.Token), suffix), "chat");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && running != cts) { return null; }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw new TimeoutException(Lang.T("codeComplete.timeout")); }
        finally
        {
            Interlocked.CompareExchange(ref running, null, cts);
            cts.Dispose();
        }
    }

    private Task<string> InfillAsync(string model, string prefix, string suffix, IReadOnlyList<Extra> extra, CancellationToken ct)
    {
        var chunks = new JsonArray();
        foreach (Extra e in extra) chunks.Add(new JsonObject { ["filename"] = e.Path, ["text"] = e.Text });
        return llm.InfillAsync(new JsonObject
        {
            ["model"] = model,
            ["input_prefix"] = prefix,
            ["input_suffix"] = suffix,
            ["input_extra"] = chunks,
            ["n_predict"] = MaxTokens,
            ["cache_prompt"] = true,
        }, ct);
    }

    private async Task<string> ChatAsync(string model, string path, string language, string prefix, string suffix,
                                         IReadOnlyList<Extra> extra, CancellationToken ct)
    {
        // Code nie über Lang.T formatieren (geschweifte Klammern); nur feste Marken
        var input = new StringBuilder();
        foreach (Extra e in extra) input.Append("### ").Append(e.Path).Append('\n').Append(e.Text).Append("\n\n");
        input.Append("### ").Append(path).Append(" (").Append(language).Append(")\n")
             .Append(prefix).Append("<CURSOR>").Append(suffix);
        var request = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = Lang.T("codeComplete.prompt") },
                new JsonObject { ["role"] = "user", ["content"] = input.ToString() },
            },
            ["max_tokens"] = ChatMaxTokens,
        };
        if (!Providers.IsExternal(model)) request["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        ResponseResult r = await llm.QuietAsync(request, ct);
        // manche Modelle schreiben ihr Denken als <think>…</think> in den Text; Markdown-Zaun entfernen
        string text = Regex.Replace(r.Text.ToString(), @"<think>[\s\S]*?(</think>|$)", "");
        Match fence = Regex.Match(text, @"```[^\n]*\n([\s\S]*?)(```|$)");
        if (fence.Success) text = fence.Groups[1].Value;
        return text.Replace("<CURSOR>", "");
    }

    /// <summary>
    /// Kommentar über den Chat-Endpunkt: kurze Anweisung, nur der betroffene Code (schnell, wenig Text). Ergebnis bei
    /// "line"/"block": eine Zeile ohne Kommentarzeichen; bei "doc": der ganze Kommentar samt Zeichen, ohne Einrückung
    /// (die Oberfläche rückt ein und lässt das schon getippte Zeichen weg).
    /// </summary>
    private async Task<string> CommentAsync(string model, string language, Comment c, CancellationToken ct)
    {
        bool doc = c.Kind == "doc";
        string fallback = Lang.T("codeComment.uiLanguage");
        string system = doc ? Lang.T("codeComment.prompt.doc", language, c.Marker, fallback)
                            : Lang.T(c.Kind == "line" ? "codeComment.prompt.line" : "codeComment.prompt.block", fallback);
        // Code nie über Lang.T formatieren (geschweifte Klammern); nur die Überschriften kommen aus der Sprachdatei
        var input = new StringBuilder();
        if (c.Examples.Trim().Length > 0) input.Append(Lang.T("codeComment.examples")).Append('\n').Append(c.Examples.Trim()).Append("\n\n");
        input.Append(Lang.T("codeComment.code")).Append(" (").Append(language).Append(")\n").Append(c.Code);
        var request = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = input.ToString() },
            },
            ["max_tokens"] = ChatMaxTokens,
        };
        if (!Providers.IsExternal(model)) request["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        ResponseResult r = await llm.QuietAsync(request, ct);
        string text = Regex.Replace(r.Text.ToString(), @"<think>[\s\S]*?(</think>|$)", "").Replace("\r\n", "\n");
        Match fence = Regex.Match(text, @"```[^\n]*\n([\s\S]*?)(```|$)");
        if (fence.Success) text = fence.Groups[1].Value;
        if (doc) return text.Trim('\n', ' ', '\t');
        string line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        // falls das Modell doch Kommentarzeichen oder Anführungszeichen mitschreibt
        if (c.Marker.Length > 0 && line.StartsWith(c.Marker, StringComparison.Ordinal)) line = line[c.Marker.Length..].TrimStart();
        line = line.Trim('"', '„', '“', '`');
        if (line.EndsWith("-->", StringComparison.Ordinal)) line = line[..^3].TrimEnd();
        return line;
    }

    /// <summary>
    /// Vorschlag kürzen: endet an der ersten Leerzeile nach Inhalt; Ende, das schon hinter der Schreibmarke steht
    /// (Überlappung mit dem Folgetext), fällt weg; Leerraum am Ende ebenso.
    /// </summary>
    internal static string Trim(string text, string suffix)
    {
        text = text.Replace("\r\n", "\n");
        Match blank = Regex.Match(text, @"\S[^\n]*\n[ \t]*\n");
        if (blank.Success) text = text[..(blank.Index + blank.Length - 1)];
        string next = suffix.Replace("\r\n", "\n");
        for (int n = Math.Min(text.Length, Math.Min(next.Length, 200)); n > 0; n--)
            if (text.EndsWith(next[..n], StringComparison.Ordinal) && next[..n].Trim().Length > 0) { text = text[..^n]; break; }
        return text.TrimEnd();
    }
}
