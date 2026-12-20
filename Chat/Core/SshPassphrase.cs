using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Local_AI_Chat;

/// <summary>
/// Passphrase für SSH-Schlüssel der Git-Konten. Der Chat fragt sie einmal ab und hält sie nur im Speicher, bis er beendet wird.
/// ssh holt sie über SSH_ASKPASS: Dafür startet ssh das Programm des Chats selbst, das sie ausgibt und sich sofort beendet
/// (<see cref="TryAnswerAskpass"/> ganz am Anfang von Main). Die Passphrase reist hexadezimal in einer Umgebungsvariable,
/// damit das ssh von Git für Windows (MSYS) nichts daran umschreibt.
/// </summary>
internal static class SshPassphrase
{
    private const string AskpassFlag = "LOCAL_AI_SSH_ASKPASS";
    private const string PassphraseVar = "LOCAL_AI_SSH_PASSPHRASE_HEX";

    private static readonly ConcurrentDictionary<string, string> cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fragt den Nutzer (Schlüsselpfad → Passphrase, null = abgebrochen); gesetzt vom ChatController.</summary>
    public static Func<string, Task<string?>>? Ask { get; set; }

    /// <summary>Askpass-Aufruf von ssh: Passphrase ausgeben und true (Main beendet sich dann sofort).</summary>
    public static bool TryAnswerAskpass()
    {
        if (Environment.GetEnvironmentVariable(AskpassFlag) != "1") return false;
        string prompt = string.Join(" ", Environment.GetCommandLineArgs().Skip(1));
        string hex = Environment.GetEnvironmentVariable(PassphraseVar) ?? "";
        // nur Passphrase-Fragen beantworten (keine Passwörter, keine Ja/Nein-Fragen)
        if (!prompt.Contains("passphrase", StringComparison.OrdinalIgnoreCase) || hex.Length == 0) { Environment.ExitCode = 1; return true; }
        try
        {
            using Stream stdout = Console.OpenStandardOutput();
            byte[] text = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Convert.FromHexString(hex)) + "\n");
            stdout.Write(text);
            stdout.Flush();
        }
        catch { Environment.ExitCode = 1; }
        return true;
    }

    /// <summary>Schlüssel mit Passphrase (OpenSSH-Format mit Verschlüsselung oder altes PEM mit ENCRYPTED)?</summary>
    public static bool IsEncrypted(string keyPath)
    {
        try
        {
            string text = File.ReadAllText(keyPath);
            if (text.Contains("ENCRYPTED", StringComparison.Ordinal)) return true;   // PEM (BEGIN ENCRYPTED PRIVATE KEY, Proc-Type: 4,ENCRYPTED)
            const string begin = "-----BEGIN OPENSSH PRIVATE KEY-----", end = "-----END OPENSSH PRIVATE KEY-----";
            int b = text.IndexOf(begin, StringComparison.Ordinal), e = text.IndexOf(end, StringComparison.Ordinal);
            if (b < 0 || e < b) return false;
            byte[] data = Convert.FromBase64String(string.Concat(text[(b + begin.Length)..e].Where(c => !char.IsWhiteSpace(c))));
            // openssh-key-v1\0, dann string ciphername ("none" = ohne Passphrase)
            const string magic = "openssh-key-v1\0";
            if (data.Length < magic.Length + 4 || Encoding.ASCII.GetString(data, 0, magic.Length) != magic) return false;
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(magic.Length, 4));
            if (length <= 0 || magic.Length + 4 + length > data.Length) return false;
            return Encoding.ASCII.GetString(data, magic.Length + 4, length) != "none";
        }
        catch { return false; }
    }

    /// <summary>
    /// Vor fetch/pull/push: Hat der Schlüssel eine Passphrase und ist sie noch unbekannt, den Nutzer fragen.
    /// Ergebnis: null = weiter, sonst Fehlermeldung (abgebrochen, keine Abfrage möglich).
    /// </summary>
    public static async Task<string?> EnsureAsync(GitAccount? account)
    {
        string key = account?.SshKey.Trim() ?? "";
        if (key.Length == 0 || !IsEncrypted(key) || cache.ContainsKey(key)) return null;
        if (Ask == null) return Lang.T("git.ssh.needed", Path.GetFileName(key));
        string? passphrase = await Ask(key);
        if (string.IsNullOrEmpty(passphrase)) return Lang.T("git.ssh.cancelled");
        cache[key] = passphrase;
        return null;
    }

    /// <summary>Bekannte Passphrase für ssh bereitstellen (Askpass statt BatchMode). False = keine bekannt.</summary>
    public static bool Apply(ProcessStartInfo psi, string key)
    {
        if (!cache.TryGetValue(key, out string? passphrase) || Environment.ProcessPath is not string self) return false;
        psi.Environment["SSH_ASKPASS"] = self.Replace('\\', '/');
        psi.Environment["SSH_ASKPASS_REQUIRE"] = "force";
        psi.Environment["DISPLAY"] = Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } d ? d : ":0";   // ältere ssh fragen nur mit DISPLAY
        psi.Environment[AskpassFlag] = "1";
        psi.Environment[PassphraseVar] = Convert.ToHexString(Encoding.UTF8.GetBytes(passphrase));
        return true;
    }

    /// <summary>Anmeldung abgelehnt: Passphrase vergessen, damit der nächste Versuch neu fragt.</summary>
    public static void Forget(string key) => cache.TryRemove(key, out _);
}
