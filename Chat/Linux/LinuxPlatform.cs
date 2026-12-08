using System.Net.Sockets;

namespace Local_AI_Chat;

/// <summary>
/// API-Key unter Linux: steht unverändert in settings.json. Die Datei ist nur für den eigenen Benutzer lesbar
/// (Rechte 600, Ordner 700 – siehe <see cref="Settings.Save"/>), wie z. B. die Schlüssel in ~/.ssh.
/// </summary>
internal sealed class FileKeyProtector : IKeyProtector
{
    public string Protect(string key) => key;
    public string Unprotect(string stored) => stored;
}

/// <summary>
/// Nur eine Instanz je Datenordner: Die erste lauscht auf einem Unix-Socket im Laufzeitordner des Benutzers
/// ($XDG_RUNTIME_DIR); ein zweiter Start meldet sich dort und beendet sich, die erste holt ihr Fenster nach vorn.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly string socketPath;
    private Socket? listener;

    /// <param name="name">Name des Sockets ohne Endung, z. B. local-ai-chat-&lt;Benutzer&gt;.</param>
    public SingleInstance(string name)
    {
        string dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } d ? d : Path.GetTempPath();
        socketPath = Path.Combine(dir, name + ".sock");
    }

    /// <summary>true: eine Instanz läuft schon und wurde benachrichtigt.</summary>
    public bool NotifyRunning()
    {
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(socketPath));
            s.Send("show"u8);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Auf weitere Starts lauschen; <paramref name="onShow"/> läuft in einem Fremd-Thread.</summary>
    public void Listen(Action onShow)
    {
        try
        {
            File.Delete(socketPath);   // Rest eines abgestürzten Laufs
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(4);
        }
        catch { listener = null; return; }   // ohne Socket läuft das Programm trotzdem, nur ohne „nach vorn holen“

        Socket l = listener;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using Socket client = await l.AcceptAsync();
                    onShow();
                }
                catch (ObjectDisposedException) { return; }
                catch { }
            }
        });
    }

    public void Dispose()
    {
        if (listener == null) return;
        listener.Dispose();
        try { File.Delete(socketPath); } catch { }
    }
}
