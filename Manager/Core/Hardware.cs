using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Local_AI_Manager;

/// <summary>Womit llama.cpp rechnet: NVIDIA (CUDA), andere Grafik (Vulkan, z. B. AMD Radeon 860M) oder nur der Prozessor.</summary>
internal enum LlamaBackend { Cuda, Vulkan, Cpu }

/// <summary>Grafikkarte: Hersteller (PCI-Kennung) und Name.</summary>
internal sealed record GpuDevice(string Vendor, string Name)
{
    public bool Nvidia => Vendor == "10de";
    public bool Amd => Vendor == "1002";
    public bool Intel => Vendor == "8086";
}

/// <summary>
/// NPU von AMD (Ryzen AI). Xdna2 = Ryzen AI 300/400/Max (PCI 1022:17F0), die FastFlowLM braucht; ältere Ryzen AI
/// (7000/8000/200, XDNA1, PCI 1022:1502) kann FastFlowLM nicht. DriverReady: Treiber geladen (Windows: Mindestversion).
/// </summary>
internal sealed record NpuDevice(string Name, bool Xdna2, string? Driver, bool DriverReady);

/// <summary>
/// Erkennt einmal beim ersten Zugriff, was der Rechner kann: Grafik (NVIDIA, AMD, Intel) und AMD-NPU.
/// Windows liest die Geräte aus der Registry (ohne WMI), Linux aus /sys. Danach richten sich die llama.cpp-Variante
/// (CUDA, Vulkan oder CPU) und welche Werkzeuge der Manager anbietet (exllamav3 nur mit NVIDIA, FastFlowLM nur mit XDNA2-NPU).
/// </summary>
internal static class Hardware
{
    /// <summary>Mindestversion des NPU-Treibers unter Windows laut FastFlowLM.</summary>
    public const string MinNpuDriver = "32.0.203.311";

    private static readonly Lazy<List<GpuDevice>> gpus = new(ReadGpus);
    private static readonly Lazy<NpuDevice?> npu = new(ReadNpu);

    public static IReadOnlyList<GpuDevice> Gpus => gpus.Value;
    public static NpuDevice? Npu => npu.Value;

    /// <summary>NVIDIA-Karte vorhanden (Gerät oder nvidia-smi).</summary>
    public static bool HasNvidia => Gpus.Any(g => g.Nvidia)
        || (OperatingSystem.IsWindows() ? File.Exists(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe")) : Directory.Exists("/proc/driver/nvidia"));

    /// <summary>FastFlowLM möglich: NPU der Generation XDNA2.</summary>
    public static bool NpuForFlm => Npu is { Xdna2: true };

    private static readonly Lazy<bool> blackwell = new(ReadBlackwell);

    /// <summary>
    /// NVIDIA Blackwell (Compute Capability 12.x, z. B. RTX 50, RTX PRO Blackwell, DGX Spark) – nur dafür gibt es Basalt.
    /// Einmal pro Programmstart über „nvidia-smi --query-gpu=compute_cap“ ermittelt.
    /// </summary>
    public static bool HasBlackwell => blackwell.Value;

    private static bool ReadBlackwell()
    {
        if (!HasNvidia) return false;
        try
        {
            string exe = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe") : "nvidia-smi";
            if (OperatingSystem.IsWindows() && !File.Exists(exe)) exe = "nvidia-smi";
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--query-gpu=compute_cap --format=csv,noheader")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            });
            if (p == null) return false;
            Task<string> output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return false; }
            foreach (string line in output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (double.TryParse(line, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double cc) && cc >= 12.0)
                    return true;
        }
        catch { }
        return false;
    }

    /// <summary>Kurzbeschreibung für Statusfenster und Meldungen, z. B. „AMD Radeon(TM) 860M Graphics, NPU XDNA2“.</summary>
    public static string Summary()
    {
        var parts = Gpus.Select(g => g.Name).Distinct().ToList();
        if (Npu is NpuDevice n) parts.Add(n.Xdna2 ? "NPU XDNA2" : Lang.T("core.npuXdna1NotFor"));
        return parts.Count == 0 ? Lang.T("core.noGraphicsDetected") : string.Join(", ", parts);
    }

    // ------------------------------------------------------------------ llama.cpp-Variante

    /// <summary>Gespeicherte Wahl in den Einstellungen: auto (Standard), cuda, vulkan oder cpu.</summary>
    public static string BackendChoice
    {
        get => Setup.Setting("llama_backend") is string s && s is "cuda" or "vulkan" or "cpu" ? s : "auto";
        set => Setup.SetSetting("llama_backend", value == "auto" ? null : value);
    }

    /// <summary>Welche llama.cpp-Variante passt: Wahl aus den Einstellungen, sonst NVIDIA → CUDA, andere Grafik → Vulkan, sonst CPU.</summary>
    public static LlamaBackend WantedBackend => BackendChoice switch
    {
        "cuda" => LlamaBackend.Cuda,
        "vulkan" => LlamaBackend.Vulkan,
        "cpu" => LlamaBackend.Cpu,
        _ => HasNvidia ? LlamaBackend.Cuda : Gpus.Count > 0 ? LlamaBackend.Vulkan : LlamaBackend.Cpu,
    };

    public static string BackendName(LlamaBackend b) => b switch
    {
        LlamaBackend.Cuda => "CUDA",
        LlamaBackend.Vulkan => "Vulkan",
        _ => "CPU",
    };

    // ------------------------------------------------------------------ Grafik

    private static List<GpuDevice> ReadGpus()
    {
        var list = new List<GpuDevice>();
        try
        {
            if (OperatingSystem.IsWindows()) list.AddRange(WindowsGpus());
            else
            {
                foreach (string card in Directory.GetDirectories("/sys/class/drm", "card*"))
                {
                    if (!Regex.IsMatch(Path.GetFileName(card), @"^card\d+$")) continue;   // nicht card0-HDMI-A-1 usw.
                    string? vendor = ReadHex(Path.Combine(card, "device", "vendor"));
                    if (vendor == null || vendor is not ("10de" or "1002" or "8086")) continue;
                    string? device = ReadHex(Path.Combine(card, "device", "device"));
                    string name = vendor switch { "10de" => "NVIDIA", "1002" => "AMD", _ => "Intel" } + Lang.T("hardware.graphics", vendor, device);
                    list.Add(new GpuDevice(vendor, name));
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>Windows: Grafikadapter aus der Geräteklasse Display (DriverDesc, MatchingDeviceId „pci\ven_1002&amp;dev_1114…“).</summary>
    [SupportedOSPlatform("windows")]
    private static IEnumerable<GpuDevice> WindowsGpus()
    {
        using RegistryKey? cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls == null) yield break;
        foreach (string sub in cls.GetSubKeyNames())
        {
            if (!Regex.IsMatch(sub, @"^\d{4}$")) continue;
            using RegistryKey? k = cls.OpenSubKey(sub);
            if (k?.GetValue("MatchingDeviceId") is not string id) continue;
            Match m = Regex.Match(id, @"ven_([0-9a-f]{4})", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            string vendor = m.Groups[1].Value.ToLowerInvariant();
            if (vendor is not ("10de" or "1002" or "8086")) continue;   // z. B. Microsoft Basic Display, Remote-Adapter
            yield return new GpuDevice(vendor, k.GetValue("DriverDesc") as string ?? Lang.T("core.graphics") + vendor);
        }
    }

    // ------------------------------------------------------------------ NPU

    private static NpuDevice? ReadNpu()
    {
        try { return OperatingSystem.IsWindows() ? WindowsNpu() : LinuxNpu(); }
        catch { return null; }
    }

    /// <summary>
    /// Windows: PCI-Geräte von AMD mit der Kennung der NPU (Enum\PCI\VEN_1022&amp;DEV_17F0…), Treiberversion aus der Geräteklasse.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static NpuDevice? WindowsNpu()
    {
        using RegistryKey? pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
        if (pci == null) return null;
        NpuDevice? found = null;
        foreach (string dev in pci.GetSubKeyNames())
        {
            bool xdna2 = dev.StartsWith("VEN_1022&DEV_17F0", StringComparison.OrdinalIgnoreCase);
            bool xdna1 = dev.StartsWith("VEN_1022&DEV_1502", StringComparison.OrdinalIgnoreCase);
            if (!xdna2 && !xdna1) continue;
            using RegistryKey? d = pci.OpenSubKey(dev);
            if (d == null) continue;
            foreach (string inst in d.GetSubKeyNames())
            {
                using RegistryKey? i = d.OpenSubKey(inst);
                if (i == null) continue;
                string name = Clean(i.GetValue("FriendlyName") as string ?? i.GetValue("DeviceDesc") as string) ?? "AMD NPU";
                string? driver = null;
                if (i.GetValue("Driver") is string drv)   // „{f01a9d53-…}\0003“ → Class\{…}\0003\DriverVersion
                {
                    using RegistryKey? c = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + drv);
                    driver = c?.GetValue("DriverVersion") as string;
                }
                bool ready = driver != null && Updater.Compare(driver, MinNpuDriver) >= 0;
                var n = new NpuDevice(name, xdna2, driver, ready);
                if (found == null || (n.Xdna2 && !found.Xdna2) || (n.DriverReady && !found.DriverReady)) found = n;
            }
        }
        return found;
    }

    /// <summary>Linux: PCI-Gerät 1022:17f0 bzw. 1022:1502; Treiber amdxdna (Kernel ab 7.0 oder amdxdna-dkms) und /dev/accel.</summary>
    private static NpuDevice? LinuxNpu()
    {
        const string root = "/sys/bus/pci/devices";
        if (!Directory.Exists(root)) return null;
        foreach (string dev in Directory.GetDirectories(root))
        {
            if (ReadHex(Path.Combine(dev, "vendor")) != "1022") continue;
            string? id = ReadHex(Path.Combine(dev, "device"));
            if (id is not ("17f0" or "1502")) continue;
            string? driver = null;
            try { driver = new DirectoryInfo(Path.Combine(dev, "driver")).LinkTarget is string t ? Path.GetFileName(t) : null; }
            catch { }
            bool ready = driver == "amdxdna" && Directory.Exists("/dev/accel");
            return new NpuDevice("AMD NPU (" + (id == "17f0" ? "XDNA2" : "XDNA1") + ")", id == "17f0", driver, ready);
        }
        return null;
    }

    // ------------------------------------------------------------------ Hilfen

    /// <summary>„0x1002“ aus /sys → „1002“; null, wenn nicht lesbar.</summary>
    private static string? ReadHex(string file)
    {
        try { return File.ReadAllText(file).Trim().ToLowerInvariant().Replace("0x", ""); }
        catch { return null; }
    }

    /// <summary>Registry-Gerätenamen wie „@oem304.inf,%npu.devicedesc%;NPU Compute Accelerator Device“ → Text nach dem Semikolon.</summary>
    private static string? Clean(string? s) => s == null ? null : s.Contains(';') ? s[(s.LastIndexOf(';') + 1)..].Trim() : s.Trim();
}
