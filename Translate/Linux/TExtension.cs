using Avalonia.Markup.Xaml;

namespace Local_AI_Translate;

/// <summary>
/// Text der Oberfläche in XAML: <c>Content="{l:T common.save}"</c> (xmlns:l="using:Local_AI_Translate") liefert
/// <see cref="Lang.T(string)"/> zum Schlüssel. Wird beim Laden des Fensters gelesen; ein Sprachwechsel gilt nach dem Neustart.
/// </summary>
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string key) => Key = key;

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => Lang.T(Key);
}
