namespace Local_AI_Translate;

/// <summary>
/// Rückgängig und Wiederherstellen beim Bearbeiten der Textstellen (Hauptfenster, „Bearbeiten“, Strg+Z / Strg+Y).
/// Vor jeder Änderung wird der Stand der Seite gemerkt: welche Textstellen in welcher Reihenfolge, dazu ihre änderbaren
/// Angaben. Die Textstellen selbst bleiben dieselben Objekte, damit die Auswahl und die Seitenlisten gültig bleiben.
/// Ein Schritt gilt nur, solange die Seite noch dieselbe Liste hat (nach erneutem Übersetzen oder neuem Dokument verfällt er).
/// </summary>
internal sealed class RegionHistory
{
    private const int Limit = 100;

    private readonly List<Entry> undo = new();
    private readonly List<Entry> redo = new();

    /// <summary>Gemerkter Stand einer Seite (vor einer Änderung).</summary>
    internal sealed class Snapshot
    {
        internal Snapshot(List<(TextRegion Region, State State)> items) => Items = items;
        internal List<(TextRegion Region, State State)> Items { get; }
    }

    internal readonly record struct State(
        string Text, double LineHeight, string? Translation, SpeechBubble? Bubble, bool KeepOriginal, BubbleText? Fitted,
        RegionState RegionState, bool Vertical, IReadOnlyList<OcrLine>? Lines, bool Manual, bool UserArea, OcrBox? Placement,
        double? FontSize, OcrBox? Drawn, double DrawnSize);

    private sealed record Entry(int Page, List<TextRegion> List, Snapshot Before);

    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    /// <summary>Stand der Seite merken, bevor sie sich ändert; null = die Seite hat noch keine Textstellen.</summary>
    public static Snapshot Capture(IEnumerable<TextRegion>? list) =>
        new((list ?? Enumerable.Empty<TextRegion>()).Select(r => (r, Save(r))).ToList());

    /// <summary>Änderung abgeschlossen: den Stand davor als Schritt eintragen. Wiederherstellen ist danach nicht mehr möglich.</summary>
    /// <param name="list">Die Liste der Seite nach der Änderung (kann beim ersten Bereich neu angelegt worden sein).</param>
    public void Commit(int page, List<TextRegion> list, Snapshot before)
    {
        undo.Add(new Entry(page, list, before));
        if (undo.Count > Limit) undo.RemoveAt(0);
        redo.Clear();
    }

    /// <summary>Stand jetzt merken und gleich eintragen (für Änderungen, die sofort geschehen).</summary>
    public void Record(int page, List<TextRegion> list) => Commit(page, list, Capture(list));

    /// <summary>Letzten Schritt zurücknehmen; liefert die geänderte Seite, null = nichts zurückzunehmen.</summary>
    /// <param name="current">Aktuelle Liste einer Seite (um verfallene Schritte zu erkennen).</param>
    public int? Undo(Func<int, List<TextRegion>?> current) => Step(undo, redo, current);

    /// <summary>Zurückgenommenen Schritt wiederherstellen; liefert die geänderte Seite, null = nichts wiederherzustellen.</summary>
    public int? Redo(Func<int, List<TextRegion>?> current) => Step(redo, undo, current);

    public void Clear()
    {
        undo.Clear();
        redo.Clear();
    }

    private static int? Step(List<Entry> from, List<Entry> to, Func<int, List<TextRegion>?> current)
    {
        while (from.Count > 0)
        {
            Entry e = from[^1];
            from.RemoveAt(from.Count - 1);
            if (!ReferenceEquals(current(e.Page), e.List)) continue;   // verfallen: Seite neu übersetzt oder anderes Dokument
            to.Add(new Entry(e.Page, e.List, Capture(e.List)));
            Restore(e.List, e.Before);
            return e.Page;
        }
        return null;
    }

    private static void Restore(List<TextRegion> list, Snapshot snapshot)
    {
        list.Clear();
        foreach ((TextRegion r, State s) in snapshot.Items)
        {
            list.Add(r);
            r.Text = s.Text;
            r.LineHeight = s.LineHeight;
            r.Translation = s.Translation;
            r.Bubble = s.Bubble;
            r.KeepOriginal = s.KeepOriginal;
            r.Fitted = s.Fitted;
            r.State = s.RegionState;
            r.Vertical = s.Vertical;
            r.Lines = s.Lines;
            r.Manual = s.Manual;
            r.UserArea = s.UserArea;
            r.Placement = s.Placement;
            r.FontSize = s.FontSize;
            r.Drawn = s.Drawn;
            r.DrawnSize = s.DrawnSize;
        }
    }

    private static State Save(TextRegion r) => new(r.Text, r.LineHeight, r.Translation, r.Bubble, r.KeepOriginal, r.Fitted,
        r.State, r.Vertical, r.Lines, r.Manual, r.UserArea, r.Placement, r.FontSize, r.Drawn, r.DrawnSize);
}
