using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Local_AI_Chat;

/// <summary>
/// Komprimierung des Verlaufs (wie bei Claude Code): Ältere Teile fasst das Modell des Chats zusammen. Die
/// Zusammenfassung steht als Nachricht mit der Rolle <see cref="SummaryRole"/> im Verlauf; das Modell bekommt nur sie und
/// alles danach, der sichtbare Verlauf bleibt ganz. Automatisch ab <see cref="CompactAt"/> % Kontext (auch mitten in den
/// Werkzeug-Runden) oder von Hand. Wörtlich bleiben die neuesten Runden, die in den eingestellten Anteil passen.
/// Entscheidungen des Nutzers 13.12.2026.
/// </summary>
internal sealed partial class ChatRunner
{
    public const string SummaryRole = "summary";
    private const int CompactAt = 80;
    /// <summary>Nach einem Fehlschlag in derselben Antwort nicht in jeder Runde neu versuchen.</summary>
    private bool compactFailed;

    // ------------------------------------------------------------------ Füllstand

    /// <summary>
    /// Kontextgröße des Modells: bei externen Anbietern aus der Erkennung, sonst vom geladenen Modell, sonst der gemerkte
    /// Wert. Ist beides unbekannt, wird es geladen – gebraucht wird es für die Anfrage sowieso, und ohne die Größe käme
    /// bei einem vollen Chat keine Komprimierung.
    /// </summary>
    private async Task<int?> ContextSizeAsync(Conversation chat, ModelInfo model, CancellationToken ct)
    {
        if (model.Context != null || model.External) return model.Context;
        int? size = await llm.GetContextAsync(model.Id, ct);
        if (size == null)
        {
            if (settings.ContextSizes.TryGetValue(model.Id, out int known)) return known;
            size = await llm.GetContextAsync(model.Id, ct, load: true);
        }
        if (size is int n && settings.ContextSizes.GetValueOrDefault(model.Id) != n)
        {
            settings.ContextSizes[model.Id] = n;
            settings.Save();
        }
        return size;
    }

    /// <summary>
    /// Belegte Token laut Server (letzte Antwort bzw. Zusammenfassung) samt dem, was danach dazukam; null = noch keine
    /// verwertbare Angabe.
    /// </summary>
    private static int? UsedTokens(Conversation chat, Func<Message, int> cost)
    {
        int i = chat.Messages.FindLastIndex(n => n.Stats is { TokensIn: not null, Outdated: false });
        if (i < 0 || i < chat.Messages.FindLastIndex(n => n.Role == SummaryRole)) return null;
        Stats s = chat.Messages[i].Stats!;
        int used = s.TokensIn!.Value + (chat.Messages[i].Role == SummaryRole ? 0 : s.TokensOut ?? 0);
        // Die Angabe der Zusammenfassung enthält schon die wörtlich behaltenen Nachrichten: erst zählen, was nach dem
        // Komprimieren dazukam (die Nachricht mit Compacted war damals die letzte)
        int from = i;
        if (chat.Messages[i].Role == SummaryRole)
        {
            int last = chat.Messages.FindLastIndex(n => n.Compacted != null);
            from = last > i ? last : chat.Messages.Count - 1;
        }
        for (int k = from + 1; k < chat.Messages.Count; k++) used += cost(chat.Messages[k]);
        return used;
    }

    private static int Cost(Message n, ModelInfo? model)
    {
        if (n.Role == "user")
            return model != null ? Estimate(UserApiMessage(n, model, imageTools: false)) : Estimate(n.Text.Length);
        // Denktext zählt mit, er geht bei lokalen Modellen mit dem Verlauf zurück
        int tokens = Estimate(Math.Min(n.Text.Length, 20000) + (n.Thinking?.Length ?? 0) + n.ToolCalls.Sum(a => a.Arguments.Length));
        return tokens + n.Views.Count * ImageTokens;
    }

    /// <summary>Anzeige in der Eingabeleiste: belegt und Kontextgröße; canCompact = es gibt etwas zum Zusammenfassen.</summary>
    public static JsonObject ContextJson(Conversation chat)
    {
        int summary = chat.Messages.FindLastIndex(n => n.Role == SummaryRole);
        return new JsonObject
        {
            ["type"] = "context",
            ["used"] = UsedTokens(chat, n => Cost(n, null)),
            ["size"] = chat.Messages.LastOrDefault(n => n.Stats?.Context != null)?.Stats!.Context,
            ["canCompact"] = chat.Messages.Skip(summary + 1).Count(n => n.Role is "user" or "assistant") > 1,
        };
    }

    // ------------------------------------------------------------------ Komprimieren

    /// <summary>Knopf „Komprimieren“: ohne neue Nachricht.</summary>
    public async Task CompactNowAsync(Conversation chat, ModelInfo model, RunOptions o, CancellationToken ct)
    {
        model = model with { Context = await ContextSizeAsync(chat, model, ct) };
        if (!await CompactAsync(chat, model, o, Tools(o, sub: false), manual: true, ct) && !compactFailed)
            post(Notice(Lang.T("compact.nothing")));
    }

    /// <summary>Automatisch: erst ab <see cref="CompactAt"/> % des Kontexts. Ergebnis: true = zusammengefasst.</summary>
    private async Task<bool> CompactIfFullAsync(Conversation chat, ModelInfo model, RunOptions o, JsonArray messages, JsonArray tools, CancellationToken ct)
    {
        if (compactFailed || model.Context is not int size) return false;
        if (Used(chat, model, messages, tools) < size * (long)CompactAt / 100) return false;
        return await CompactAsync(chat, model, o, tools, manual: false, ct);
    }

    private static int Used(Conversation chat, ModelInfo model, JsonArray messages, JsonArray tools) =>
        UsedTokens(chat, n => Cost(n, model)) ?? Estimate(tools.ToJsonString().Length) + messages.Sum(n => Estimate(n!));

    /// <summary>
    /// Stelle, ab der der Verlauf wörtlich bleibt: möglichst der Anfang einer Runde (Nachricht des Nutzers), sonst mitten in
    /// der Arbeit vor einer Antwort der KI – nie zwischen Werkzeug-Aufruf und Ergebnis. -1 = nichts zusammenzufassen.
    /// </summary>
    private static int CutPoint(Conversation chat, ModelInfo model, int start, int keep)
    {
        int size = 0, round = -1, step = -1, smallest = -1;
        for (int i = chat.Messages.Count - 1; i > start; i--)
        {
            Message n = chat.Messages[i];
            size += Cost(n, model);
            if (n.Role is not ("user" or "assistant")) continue;
            if (smallest < 0) smallest = i;
            if (size > keep) break;
            if (n.Role == "user") round = i; else step = i;
        }
        return round >= 0 ? round : step >= 0 ? step : smallest;
    }

    private async Task<bool> CompactAsync(Conversation chat, ModelInfo model, RunOptions o, JsonArray tools, bool manual, CancellationToken ct)
    {
        int previous = chat.Messages.FindLastIndex(n => n.Role == SummaryRole);
        int start = previous + 1;
        int percent = Math.Clamp(settings.CompactKeepPercent, 10, 50);
        // Von Hand auch bei halb leerem Kontext sinnvoll: Anteil am Belegten statt an der Kontextgröße
        int used = Used(chat, model, ApiMessages(chat, model, o), tools);
        int basis = manual ? Math.Min(used, model.Context ?? used) : model.Context ?? used;
        int cut = CutPoint(chat, model, start, (int)(basis * (long)percent / 100));
        if (cut <= start) return false;
        // automatisch nur, wenn es sich lohnt – sonst käme bei großem letzten Teil in jeder Runde eine neue Zusammenfassung
        if (!manual && chat.Messages.Skip(start).Take(cut - start).Sum(n => Cost(n, model)) < basis / 10) return false;

        post(new JsonObject { ["type"] = "compacting", ["on"] = true });
        try
        {
            string text = await SummarizeAsync(chat, model, o, tools, cut, ct);
            var summary = new Message { Role = SummaryRole, Text = text, Stats = new Stats { Context = model.Context, Model = model.Name } };
            chat.Messages.Insert(cut, summary);
            // Messwerte der wörtlich behaltenen Antworten beziehen sich noch auf den vollen Verlauf
            foreach (Message n in chat.Messages.Skip(cut + 1)) if (n.Stats != null) n.Stats.Outdated = true;
            summary.Stats.TokensIn = Estimate(tools.ToJsonString().Length) + ApiMessages(chat, model, o).Sum(n => Estimate(n!));
            // Die Linie steht oft weit oben: an der Stelle, an der es passiert ist, bleibt ein Hinweis
            chat.Messages[^1].Compacted = new[] { used, summary.Stats.TokensIn.Value };
            AppLog.Info($"Komprimiert ({(manual ? "von Hand" : "automatisch")}): {cut - start} Nachrichten, etwa {used} -> {summary.Stats.TokensIn} Token");
            History.Save(chat);
            o.Redraw?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            compactFailed = true;
            AppLog.Error(ex);
            post(Notice(Lang.T("compact.failed", ex.Message)));
            return false;
        }
        finally { post(new JsonObject { ["type"] = "compacting", ["on"] = false }); }
    }

    /// <summary>
    /// Zusammenfassung vom Modell des Chats. Die Anfrage beginnt wie die normalen (Systemanweisung, Werkzeuge, Verlauf),
    /// damit der Server den Anfang aus dem Prompt-Cache nimmt.
    /// </summary>
    private async Task<string> SummarizeAsync(Conversation chat, ModelInfo model, RunOptions o, JsonArray tools, int cut, CancellationToken ct)
    {
        JsonArray messages = ApiMessages(chat, model, o, end: cut);
        FitToContext(messages, model, tools);   // passt schon der alte Teil nicht mehr hinein: Ältestes weglassen
        string instruction = Lang.T("compact.instruction");
        if (messages[^1]?["role"]?.GetValue<string>() == "user") Append(messages[^1]!.AsObject(), "\n\n" + instruction);
        else messages.Add(new JsonObject { ["role"] = "user", ["content"] = instruction });

        // Balken unter der Trennlinie: erst „Verlauf lesen“ (Anteil bekannt), dann die geschriebenen Token (Ende offen)
        DateTime posted = DateTime.MinValue;
        int written = 0;
        void Progress(JsonObject p)
        {
            if ((DateTime.Now - posted).TotalMilliseconds < 200) return;
            posted = DateTime.Now;
            p["type"] = "compactProgress";
            post(p);
        }
        void Writing(string t) { written += t.Length; Progress(new JsonObject { ["written"] = written / 3 }); }

        // Ruft das Modell trotzdem ein Werkzeug auf (kein Text): noch einmal ohne Werkzeuge
        foreach (bool withTools in new[] { tools.Count > 0, false }.Distinct())
        {
            var request = new JsonObject { ["model"] = model.Id, ["messages"] = messages.DeepClone() };
            if (withTools) request["tools"] = tools.DeepClone();
            ResponseResult r = await llm.StreamAsync(request, Writing, Writing, ct,
                p => Progress(new JsonObject { ["total"] = p.Total, ["processed"] = p.Processed }));
            // manche Modelle schreiben ihr Denken als <think>…</think> in den Text
            string text = Regex.Replace(r.Text.ToString(), @"<think>[\s\S]*?(</think>|$)", "").Trim();
            if (text.Length > 0) return text;
        }
        throw new Exception(Lang.T("compact.empty"));
    }

    /// <summary>Text an den Anfang bzw. das Ende einer API-Nachricht setzen (Inhalt als Text oder als Teile mit Bildern).</summary>
    private static void Append(JsonObject message, string text, bool front = false)
    {
        if (message["content"] is JsonArray parts)
        {
            var part = new JsonObject { ["type"] = "text", ["text"] = text };
            if (front) parts.Insert(0, part); else parts.Add(part);
            return;
        }
        string content = message["content"]?.GetValue<string>() ?? "";
        message["content"] = front ? text + content : content + text;
    }

    /// <summary>
    /// Anfang des Verlaufs nach einer Zusammenfassung: Sie steht vor der ersten wörtlichen Nachricht des Nutzers. Wurde
    /// mitten in der Arbeit zusammengefasst, geht zusätzlich die Nachricht mit, an der die KI gerade arbeitet.
    /// </summary>
    private static void AddSummary(JsonArray list, Conversation chat, ModelInfo model, int summary, int end, bool imageTools)
    {
        string head = Lang.T("compact.context", chat.Messages[summary].Text);
        bool nextIsUser = summary + 1 < end && chat.Messages[summary + 1].Role == "user";
        if (nextIsUser) return;   // ApiMessages setzt sie dann vor diese Nachricht
        Message? current = chat.Messages.Take(summary).LastOrDefault(n => n.Role == "user");
        JsonObject m = current != null ? UserApiMessage(current, model, imageTools) : new JsonObject { ["role"] = "user", ["content"] = "" };
        Append(m, head + "\n\n" + (current != null ? Lang.T("compact.current") + "\n" : ""), front: true);
        list.Add(m);
    }
}
