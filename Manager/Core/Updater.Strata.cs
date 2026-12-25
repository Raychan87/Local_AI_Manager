using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Local_AI_Manager;

/// <summary>
/// Engines von Strata prüfen. „strata update“ tauscht zuerst das Programm und lädt danach die Engines mit dessen neuem Python.
/// Blockt eine Firewall dieses noch unbekannte Python, ist das Programm aktuell, die Engines aber nicht – die Version allein
/// zeigt das nicht. Darum fragt der Manager zusätzlich „strata update --check“ (liest nur den signierten Feed, lädt nichts).
/// </summary>
internal sealed partial class Updater
{
    /// <summary>Das letzte Strata-Update endete mit einem Fehler: „Engines (Update)“ auch anbieten, wenn die Prüfung selbst nicht durchkommt.</summary>
    private bool strataUpdateFailed;

    /// <summary>Veraltete Engines (null = alle aktuell) und Fehlertext, wenn die Prüfung nicht gelang.</summary>
    private async Task<(UpdateRest? Engines, string? Error)> CheckStrataEnginesAsync()
    {
        string? error;
        try
        {
            ProcessStartInfo psi = Platform.Shell("strata update --check --output json");
            psi.StandardOutputEncoding = Encoding.UTF8;
            string output = await OutputAsync(psi, 45000);
            (UpdateRest? engines, error) = ParseStrataCheck(output);
            if (error == null)
            {
                strataUpdateFailed = false;
                ManagerLog.Info("Strata-Engines: " + (engines?.Details.Replace("\n", ", ") ?? "aktuell"));
                return (engines, null);
            }
        }
        catch (Exception ex) { error = ex.Message; }
        ManagerLog.Write("Strata-Engines nicht geprüft: " + error);
        return (strataUpdateFailed ? new UpdateRest("") : null, Lang.T("update.strataEnginesNotChecked", error));
    }

    /// <summary>Ausgabe von „strata update --check --output json“ auswerten (eine JSON-Zeile, dahinter evtl. Fehlerausgabe).</summary>
    internal static (UpdateRest? Engines, string? Error) ParseStrataCheck(string output)
    {
        string? line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith('{'));
        if (line == null) return (null, Lang.T("update.strataNoAnswer"));
        using JsonDocument doc = JsonDocument.Parse(line);
        JsonElement root = doc.RootElement;
        if (Json.Text(root, "ok") != "true")
            return (null, (Json.Field(root, "error") is JsonElement e ? Json.Text(e, "message") : null) ?? Lang.T("update.strataNoAnswer"));

        var outdated = new List<string>();
        // Haupt-Engine: installed/offered sind Objekte mit „version“
        if (Json.Field(root, "engine") is JsonElement main && Json.Text(main, "status") == "available")
            outdated.Add(EngineLine("Strata", Version(main, "installed"), Version(main, "offered")));
        // Engines einzelner Modelle (z. B. Qwen4-35B-A3B): installed/offered sind Texte
        if (Json.Field(root, "shape_engines") is JsonElement shapes && shapes.ValueKind == JsonValueKind.Array)
            foreach (JsonElement s in shapes.EnumerateArray())
                if (Json.Text(s, "status") == "available")
                    outdated.Add(EngineLine(Json.Text(s, "title") ?? Json.Text(s, "shape") ?? "?", Json.Text(s, "installed"), Json.Text(s, "offered")));
        return (outdated.Count > 0 ? new UpdateRest(string.Join("\n", outdated)) : null, null);

        static string? Version(JsonElement e, string name) => Json.Field(e, name) is JsonElement v ? Json.Text(v, "version") : null;
        static string EngineLine(string name, string? from, string? to) => $"{name}: {from ?? "?"} → {to ?? "?"}";
    }
}
