using System.Security.Cryptography;
using System.Text;

namespace Local_AI_Translate;

/// <summary>API-Key mit Windows-DPAPI schützen: lesbar nur für diesen Windows-Benutzer.</summary>
internal sealed class DpapiKeyProtector : IKeyProtector
{
    public string Protect(string key) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));

    public string Unprotect(string stored) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
}

/// <summary>Windows-Sicht auf die gemeinsamen Einstellungen.</summary>
internal static class WindowsSettings
{
    extension(Settings settings)
    {
        /// <summary>Das Kürzel als WinForms-Keys (im Kern als Text gespeichert, z. B. „Oem1, Shift, Control“).</summary>
        public Keys HotkeyKeys
        {
            get => Enum.TryParse(settings.Hotkey, out Keys keys) ? keys : Keys.None;
            set => settings.Hotkey = value.ToString();
        }

        /// <summary>Kürzel „Ausschnitt übersetzen“ als WinForms-Keys (im Kern als Text, z. B. „O, Alt, Control“).</summary>
        public Keys SnipHotkeyKeys
        {
            get => Enum.TryParse(settings.SnipHotkey, out Keys keys) ? keys : Keys.None;
            set => settings.SnipHotkey = value.ToString();
        }
    }
}
