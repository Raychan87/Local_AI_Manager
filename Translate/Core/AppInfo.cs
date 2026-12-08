using System.Reflection;

namespace Local_AI_Translate;

/// <summary>Name und Programmversion (aus Directory.Build.props, mit der exe gebaut) für Fenstertitel.</summary>
internal static class AppInfo
{
    public const string Name = "Local AI Translate";

    /// <summary>Version der laufenden exe, z. B. „1.0.0“.</summary>
    public static string Version { get; } = Read();

    /// <summary>„Local AI Translate 1.0.0“</summary>
    public static string Title => Name + " " + Version;

    /// <summary>Titel, der mit „Local AI Translate“ beginnt, bekommt die Version dahinter („… 1.0.0 – Einstellungen“).</summary>
    public static string Versioned(string title) => title.StartsWith(Name, StringComparison.Ordinal) ? Title + title[Name.Length..] : title;

    private static string Read()
    {
        Assembly a = Assembly.GetEntryAssembly() ?? typeof(AppInfo).Assembly;
        string? v = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(v)) v = a.GetName().Version?.ToString(3);
        int plus = v?.IndexOf('+') ?? -1;
        return plus > 0 ? v![..plus] : v ?? "";
    }
}
