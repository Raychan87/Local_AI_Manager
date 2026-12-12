using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Translate;

/// <summary>Ein Übersetzungsauftrag. Source null = unbekannt (das Modell bestimmt sie selbst).</summary>
internal sealed record TranslationJob(string Text, Language? Source, Language Target, string Model, PromptFormat Format);

/// <summary>
/// Übersetzt über llama-swap: teilt lange Texte in Abschnitte, baut je nach Modell das passende Prompt und
/// streamt das Ergebnis. Rōmaji: erst ins Japanische (Kanji, an <c>onSide</c>), dann in lateinische Umschrift.
/// </summary>
internal sealed class Translator
{
    /// <summary>Höchstlänge eines Abschnitts in Zeichen (passt mit Antwort sicher in 8k Kontext).</summary>
    public const int ChunkChars = 1500;

    private readonly LlmClient llm;

    public Translator(LlmClient llm) => this.llm = llm;

    /// <summary>Meldung „Modell … wird geladen“ (<c>status.loadingModel</c>) – solche Meldungen reichen die Aufrufer weiter.</summary>
    public static bool IsLoadingStatus(string message)
    {
        string[] parts = Lang.T("status.loadingModel").Split("{0}");
        return parts.All(p => message.Contains(p.Trim(), StringComparison.Ordinal));
    }

    public static PromptFormat FormatFor(string model, PromptFormat chosen) =>
        chosen != PromptFormat.Auto ? chosen
        : model.Contains("translategemma", StringComparison.OrdinalIgnoreCase) ? PromptFormat.TranslateGemma : PromptFormat.ChatModel;

    /// <param name="onText">Teilstücke der Übersetzung.</param>
    /// <param name="onSide">Teilstücke der japanischen Zwischenstufe (nur bei Rōmaji).</param>
    /// <param name="onStatus">Statusmeldungen („Modell wird geladen …“, „Abschnitt 2/5“).</param>
    /// <returns>Token/s des letzten Abschnitts, falls gemeldet.</returns>
    public async Task<double?> TranslateAsync(TranslationJob job, Action<string> onText, Action<string> onSide, Action<string> onStatus, CancellationToken ct)
    {
        PromptFormat format = FormatFor(job.Model, job.Format);
        await CheckLoadedAsync(job.Model, onStatus, ct);

        List<string> chunks = Chunks(job.Text, ChunkCharsFor(ModelList.ContextOf(job.Model)));
        bool romaji = job.Target.Code == Languages.RomajiCode;
        bool alreadyJapanese = job.Source?.Code == "ja";
        double? tokS = null;
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i > 0)
            {
                onText("\n\n");
                if (romaji && !alreadyJapanese) onSide("\n\n");
            }
            if (chunks.Count > 1) onStatus(Lang.T("status.translatingChunk", i + 1, chunks.Count));
            else if (i == 0) onStatus(Lang.T("main.translating"));

            if (romaji)
            {
                // Rōmaji: Modell übersetzt ins Japanische (Kanji, live in „onSide“), die Umschrift macht das Wörterbuch (Romaji.cs)
                string japanese = chunks[i];
                if (!alreadyJapanese)
                {
                    var stage1 = await OnceAsync(format, chunks[i], job.Source, Languages.Japanese, job.Model, onSide, ct);
                    japanese = stage1.Text;
                    tokS = stage1.TokS;
                }
                onText(await Romaji.TransliterateAsync(japanese, ct));
            }
            else
            {
                tokS = (await OnceAsync(format, chunks[i], job.Source, job.Target, job.Model, onText, ct)).TokS;
            }
        }
        return tokS;
    }

    private async Task CheckLoadedAsync(string model, Action<string> onStatus, CancellationToken ct)
    {
        if (Providers.IsExternal(model)) return;   // externe Anbieter: kein Laden wie bei llama-swap
        try
        {
            List<RunningModel> running = await llm.RunningAsync(ct);
            if (!running.Any(m => m.Id == model && m.State == "ready")) onStatus(Lang.T("status.loadingModel", model));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* /running nicht erreichbar: die eigentliche Anfrage meldet den Fehler */ }
    }

    private async Task<(string Text, double? TokS)> OnceAsync(PromptFormat format, string text, Language? source, Language target, string model,
                                                               Action<string> output, CancellationToken ct)
    {
        bool raw = format == PromptFormat.TranslateGemma;
        var request = new JsonObject { ["model"] = model, ["temperature"] = 0.2 };
        if (raw)
        {
            // TranslateGemma: fertiges Prompt über /v1/completions. Die eingebaute Jinja-Vorlage braucht die Sprachcodes als
            // eigene Felder, die llama.cpp nicht weiterreicht – so ist es egal, ob das Modell mit --jinja läuft.
            request["prompt"] = GemmaPrompt(text, source, target);
            request["stop"] = new JsonArray("<end_of_turn>");
            request["max_tokens"] = 4096;
        }
        else
        {
            request["messages"] = ChatMessages(text, source, target);
            // Denkende Modelle (Qwen3 u. a.): Denkmodus aus – beim Übersetzen kostet er nur Zeit
            request["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        }
        var filter = new OutputFilter(output);
        double? tokS = await llm.StreamAsync(request, filter.Push, ct, raw);
        filter.Finish();
        return (filter.Total.Trim(), tokS);
    }

    /// <summary>Prompt für TranslateGemma im Gemma-Format (Wortlaut der offiziellen Chat-Vorlage).</summary>
    public static string GemmaPrompt(string text, Language? source, Language target)
    {
        string header = source != null
            ? $"You are a professional {source.EnglishName} ({source.Code}) to {target.EnglishName} ({target.Code}) translator. Your goal is to accurately convey " +
              $"the meaning and nuances of the original {source.EnglishName} text while adhering to {target.EnglishName} grammar, vocabulary, and cultural " +
              $"sensitivities.\nProduce only the {target.EnglishName} translation, without any additional explanations or commentary. " +
              $"Please translate the following {source.EnglishName} text into {target.EnglishName}:\n\n\n"
            : $"You are a professional translator into {target.EnglishName} ({target.Code}). Your goal is to accurately convey the meaning and nuances " +
              $"of the original text while adhering to {target.EnglishName} grammar, vocabulary, and cultural sensitivities.\n" +
              $"Produce only the {target.EnglishName} translation, without any additional explanations or commentary. " +
              $"Please translate the following text into {target.EnglishName}:\n\n\n";
        return "<start_of_turn>user\n" + header + text.Trim() + "<end_of_turn>\n<start_of_turn>model\n";
    }

    /// <summary>Nachrichten für allgemeine Chat-Modelle.</summary>
    public static JsonArray ChatMessages(string text, Language? source, Language target)
    {
        string instruction = $"You are a translation engine. Translate the user's text {(source != null ? $"from {source.EnglishName} " : "")}into {target.EnglishName}. " +
              "Output only the translation – no explanations, notes, quotes or preamble. Keep the formatting, line breaks, names, numbers and code unchanged.";
        // Absätze aus Textdokumenten: Marker für Formatierung (<t1>…</t1>) und Platzhalter (<x1/>) müssen bleiben
        if (Tags.HasTags(text))
            instruction += " The text contains markup tags such as <t1>…</t1> and placeholders such as <x1/>: keep every tag and placeholder " +
                           "exactly as written, put each tag pair around the words that correspond to the enclosed words, and do not add new tags.";
        return new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = instruction },
            new JsonObject { ["role"] = "user", ["content"] = text });
    }

    private static readonly Regex BlankLines = new(@"\n[ \t]*\n\s*", RegexOptions.Compiled);
    private static readonly Regex Sentences = new(@"(?<=[.!?。！？])\s+", RegexOptions.Compiled);

    /// <summary>
    /// Abschnittslänge passend zum Kontext des Modells: Prompt und Antwort müssen zusammen hineinpassen (grob 1,5 Zeichen
    /// je Token, Antwort etwa so lang wie der Abschnitt, 512 Token für die Anweisung). Unbekannter oder großer Kontext:
    /// <see cref="ChunkChars"/>.
    /// </summary>
    public static int ChunkCharsFor(int? context) =>
        context is int c ? Math.Clamp((int)((c - 512) / 2 * 1.5), 200, ChunkChars) : ChunkChars;

    /// <summary>Text in Abschnitte bis <paramref name="max"/> Zeichen teilen – an Absätzen, notfalls an Satzenden.</summary>
    public static List<string> Chunks(string text, int max = ChunkChars)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var parts = new List<string>();
        foreach (string paragraph in BlankLines.Split(text))
        {
            if (paragraph.Length <= max) { parts.Add(paragraph); continue; }
            var sentence = new StringBuilder();
            foreach (string s in Sentences.Split(paragraph))
            {
                if (sentence.Length > 0 && sentence.Length + s.Length + 1 > max) { parts.Add(sentence.ToString()); sentence.Clear(); }
                if (sentence.Length > 0) sentence.Append(' ');
                sentence.Append(s);
            }
            if (sentence.Length > 0) parts.Add(sentence.ToString());
        }
        // kleine Absätze zusammenfassen (weniger Anfragen, mehr Zusammenhang für das Modell)
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (string t in parts.Where(t => t.Trim().Length > 0))
        {
            if (current.Length > 0 && current.Length + t.Length + 2 > max) { chunks.Add(current.ToString()); current.Clear(); }
            if (current.Length > 0) current.Append("\n\n");
            current.Append(t);
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }
}

/// <summary>Entfernt führende Leerzeichen und &lt;think&gt;…&lt;/think&gt;-Blöcke aus der gestreamten Antwort.</summary>
internal sealed class OutputFilter
{
    private readonly Action<string> output;
    private readonly StringBuilder buffer = new();
    private readonly StringBuilder total = new();
    private bool inThinking, started;

    public OutputFilter(Action<string> output) => this.output = output;

    public string Total => total.ToString();

    public void Push(string piece)
    {
        buffer.Append(piece);
        while (true)
        {
            string p = buffer.ToString();
            if (inThinking)
            {
                int end = p.IndexOf("</think>", StringComparison.Ordinal);
                if (end < 0) return;
                buffer.Remove(0, end + 8);
                inThinking = false;
                continue;
            }
            if (!started)
            {
                string t = p.TrimStart();
                if (t.Length == 0 || (t.Length < 7 && "<think>".StartsWith(t, StringComparison.Ordinal))) return;   // abwarten
                if (t.StartsWith("<think>", StringComparison.Ordinal))
                {
                    buffer.Clear().Append(t[7..]);
                    inThinking = true;
                    continue;
                }
                started = true;
                p = t;
            }
            buffer.Clear();
            Emit(p);
            return;
        }
    }

    public void Finish()
    {
        if (inThinking || started) return;
        string t = buffer.ToString().TrimStart();
        if (t.Length > 0) Emit(t);
    }

    private void Emit(string s)
    {
        total.Append(s);
        output(s);
    }
}
