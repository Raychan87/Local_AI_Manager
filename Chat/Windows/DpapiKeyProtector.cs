using System.Security.Cryptography;
using System.Text;

namespace Local_AI_Chat;

/// <summary>API-Key mit Windows-DPAPI schützen: lesbar nur für diesen Windows-Benutzer.</summary>
internal sealed class DpapiKeyProtector : IKeyProtector
{
    public string Protect(string key) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));

    public string Unprotect(string stored) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));
}
