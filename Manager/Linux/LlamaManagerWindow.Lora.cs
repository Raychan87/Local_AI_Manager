using Avalonia.Controls;
using static Local_AI_Manager.Fixed;

namespace Local_AI_Manager;

/// <summary>LoRA im Formular eines llama.cpp-Modells: Auswahl, Stärke und Suche auf Hugging Face.</summary>
internal sealed partial class LlamaManagerWindow
{
    private ComboBox lora = null!;
    private NumericUpDown loraStrength = null!;
    private TextBlock loraPercent = null!;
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
        lora.SelectedItem = item ?? Lang.T("lora.none");
        loraStrength.Value = (int)Math.Clamp(Math.Round(e.LoraScale * 100), -500, 500);
        loraStrength.IsVisible = loraPercent.IsVisible = item != null;
    }

    private void ReadLora(LlamaSettings e)
    {
        e.LoraPath = lora.SelectedIndex <= 0 ? null
            : loraOutside is { } outside && Equals(lora.SelectedItem, outside.Item) ? outside.Path : "${modelle}/" + lora.SelectedItem;
        e.LoraScale = e.LoraPath == null ? 1 : Val(loraStrength) / 100.0;
        loraStrength.IsVisible = loraPercent.IsVisible = e.LoraPath != null;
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
        if (await LoraWindow.ShowAsync(this, CurrentInfo, mp?.Origin, name.Text ?? "", mp != null && !changed) is not (LoraFile f, bool asOwnEntry)) return;
        object shown = current;
        loraFind.IsEnabled = false;
        download = new CancellationTokenSource();
        try
        {
            await Lora.LoadAsync(f, new Progress<(string Text, double Share)>(x => { if (download != null) Status(x.Text, K.Yellow); }), download.Token);
            if (closed) return;
            if (asOwnEntry && id != null)
            {
                string added = Lora.AddEntry(id, f.Target);
                Status(Lang.T("models.savedLlamaSwapRestarts"), K.Yellow);
                bool restarted = await RestartAsync();
                await LoadListAsync(selectedId: added);
                Status(Lang.T("lora.entryAdded", added) + (restarted ? "" : RestartDeferred), restarted ? K.Green : K.Yellow);
                return;
            }
            // inzwischen ein anderes Modell gewählt: dessen Formular nicht anfassen
            if (!ReferenceEquals(shown, current)) { Status(Lang.T("lora.loadedOnly", f.Label), K.Green); return; }
            filling = true;
            try
            {
                if (!lora.Items.Contains(f.Target)) lora.Items.Add(f.Target);
                lora.SelectedItem = f.Target;
                loraStrength.Value = 100;
            }
            finally { filling = false; }
            FormChanged();
            Status(Lang.T("lora.selected", f.Label), K.Green);
        }
        catch (OperationCanceledException) { Status(Lang.T("images.cancelled"), K.Red); }
        catch (Exception ex) { Status(ex.Message, K.Red); }
        finally { download?.Dispose(); download = null; if (!closed) loraFind.IsEnabled = true; }
    }
}
