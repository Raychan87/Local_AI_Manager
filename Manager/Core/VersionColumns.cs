namespace Local_AI_Manager;

/// <summary>
/// Zeilen der Werkzeug-Versionen im Statusfenster (Windows und Linux), von rechts gefüllt wie bisher: ✕ (Platz immer frei
/// gehalten, damit „alt löschen“ in allen Zeilen bündig steht), davor „alt löschen“, davor die Aktionen („→ … (Update)“,
/// „→ … (Downgrade)“, Fortschritt), davor die installierte Version. Passt eine Zeile nicht (lange Version), stehen Aktionen und
/// „alt löschen“ in einer zweiten Zeile darunter (Entscheidungen des Nutzers 12.12.2026). Breiten in Pixeln der Oberfläche.
/// </summary>
internal static class VersionColumns
{
    /// <param name="Name">belegte Breite links (Name, bei llama-swap samt Zustand)</param>
    /// <param name="Action">Breite aller Aktionen der Zeile zusammen (0 = keine)</param>
    public readonly record struct Row(double Name, double Version, double Action, bool Old, bool Remove);

    /// <param name="Right">rechter Rand für „alt löschen“, Aktionen und Version (links vom freigehaltenen Platz für ✕)</param>
    /// <param name="RemoveLeft">linker Rand von ✕</param>
    /// <param name="TwoLines">je Zeile: Aktionen und „alt löschen“ in eine zweite Zeile</param>
    public sealed record Plan(double Right, double RemoveLeft, bool[] TwoLines);

    public static Plan Make(IReadOnlyList<Row> rows, double left, double right, double removeWidth, double oldWidth, double gap)
    {
        bool anyRemove = rows.Any(r => r.Remove);
        double removeLeft = right - (anyRemove ? removeWidth : 0);
        double end = anyRemove ? removeLeft - gap : right;
        var two = rows.Select(r =>
            left + r.Name + gap + r.Version + (r.Action > 0 ? gap + r.Action : 0) + (r.Old ? gap + oldWidth : 0) > end).ToArray();
        return new Plan(end, removeLeft, two);
    }
}
