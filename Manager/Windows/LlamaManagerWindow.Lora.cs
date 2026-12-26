namespace Local_AI_Manager;

/// <summary>LoRA im Formular eines llama.cpp-Modells: Auswahl, Stärke und Suche auf Hugging Face.</summary>
internal sealed partial class LlamaManagerWindow
{
    private ComboBox lora = null!;
    private NumberBox loraStrength = null!;
    private Label loraPercent = null!;
    private Button loraFind = null!;
    private (string Item, string Path)? loraOutside;   // LoRA außerhalb des Modellordners: Listeneintrag → Pfad aus cmd

    private void FillLora(LlamaSettings e)
    {
        lora.Items.Clear();
        lora.Items.Add(Lang.T("lora.none"));
        foreach (string f in Lora.Files()) lora.Items.Add(f);
        string? item = e.LoraPath != null ? LlamaModels.RelOfCmd(e.LoraPath) : null;
        loraOutside = item != null && !e.LoraPath!.Replace('\\', '/').StartsWith("${modelle}/", StringComparison.Ordinal) ? (item, e.LoraPath) : null;
        if (item != null && !lora.Items.Contains(item)) lora.Items.Add(item);
        lora.SelectedItem = item ?? (object)Lang.T("lora.none");
        loraStrength.Value = (int)Math.Clamp(Math.Round(e.LoraScale * 100), -500, 500);
        loraStrength.Visible = loraPercent.Visible = item != null;
    }

    private void ReadLora(LlamaSettings e)
    {
        e.LoraPath = lora.SelectedIndex <= 0 ? null
            : loraOutside is { } outside && Equals(lora.SelectedItem, outside.Item) ? outside.Path : "${modelle}/" + lora.SelectedItem;
        e.LoraScale = e.LoraPath == null ? 1 : (int)loraStrength.Value / 100.0;
        loraStrength.Visible = loraPercent.Visible = e.LoraPath != null;
        if (e.LoraPath != null) return;
        bool before = filling;
        filling = true;
        try { loraStrength.Value = 100; } finally { filling = before; }   // nächste LoRA beginnt wieder mit voller Stärke
    }

    /// <summary>Warnung zur gewählten LoRA: Datei fehlt, passt nicht zum Modell oder Stärke nicht einstellbar.</summary>
    private string? LoraWarning(LlamaSettings e)
    {
        if (e.LoraFile is not string file) return null;
        if (!File.Exists(file)) return Lang.T("lora.missing", Path.GetFileName(file));
        if (Gguf.Read(file) is GgufInfo info && (!info.IsLora || Lora.Fits(info, CurrentInfo) == false)) return Lang.T("lora.wrongModel");
        return !e.FullLora && e.ScaledLoraPath() == null ? Lang.T("lora.noStrength") : null;
    }

    /// <summary>LoRA suchen und laden, dann als eigenen Eintrag anlegen oder im Formular auswählen.</summary>
    private async Task FindLoraAsync()
    {
        if (download != null || edited == null || current == null) return;
        var mp = current as ModelItem;
        string? id = mp?.Model.Id;
        using var d = new LoraDialog(CurrentInfo, mp?.Origin, name.Text, mp != null && !changed, Icon!);
        if (d.ShowDialog(this) != DialogResult.OK || d.Chosen is not LoraFile f) return;
        bool asOwnEntry = d.AsOwnEntry;
        object shown = current;
        loraFind.Enabled = false;
        download = new CancellationTokenSource();
        try
        {
            await Lora.LoadAsync(f, new Progress<(string Text, double Share)>(x => { if (download != null) Status(x.Text, ThemeColors.Yellow); }), download.Token);
            if (IsDisposed) return;
            if (asOwnEntry && id != null)
            {
                string added = Lora.AddEntry(id, f.Target);
                Status(Lang.T("models.savedLlamaSwapRestarts"), ThemeColors.Yellow);
                bool restarted = await RestartAsync();
                await LoadListAsync(selectedId: added);
                Status(Lang.T("lora.entryAdded", added) + (restarted ? "" : RestartDeferred), restarted ? ThemeColors.Green : ThemeColors.Yellow);
                return;
            }
            // inzwischen ein anderes Modell gewählt: dessen Formular nicht anfassen
            if (!ReferenceEquals(shown, current)) { Status(Lang.T("lora.loadedOnly", f.Label), ThemeColors.Green); return; }
            filling = true;
            try
            {
                if (!lora.Items.Contains(f.Target)) lora.Items.Add(f.Target);
                lora.SelectedItem = f.Target;
                loraStrength.Value = 100;
            }
            finally { filling = false; }
            FormChanged();
            Status(Lang.T("lora.selected", f.Label), ThemeColors.Green);
        }
        catch (OperationCanceledException) { Status(Lang.T("images.cancelled"), ThemeColors.Red); }
        catch (Exception ex) { Status(ex.Message, ThemeColors.Red); }
        finally { download?.Dispose(); download = null; if (!IsDisposed) loraFind.Enabled = true; }
    }
}
