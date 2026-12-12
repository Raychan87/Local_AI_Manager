using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Local_AI_Manager;

/// <summary>
/// Werte für das Statusfenster neben nvidia-smi: Prozessor (Name, Temperatur, Leistung), NPU-Auslastung und
/// Grafik anderer Hersteller (z. B. AMD Radeon 860M: Last, zugewiesener Grafikspeicher, Temperatur).
/// NVIDIA-Karten liefert weiter <see cref="SystemInfo.GpuAsync"/> (nvidia-smi), sie fehlen hier.
/// Nicht Verfügbares ist null und wird nicht angezeigt.
/// </summary>
internal sealed record SensorReading(string? CpuName, int? CpuTemperature, double? CpuWatt, int? NpuLoad, List<GpuInfo> Gpus)
{
    public static readonly SensorReading Empty = new(null, null, null, null, new());
}

internal static class Sensors
{
    private static readonly object gate = new();
    private static bool failed;   // Fehler nur einmal ins Protokoll (wird alle 1,5 s gelesen)

    /// <summary>Aktuelle Werte (schnell, ohne Prozessstart). Erster Aufruf: Auslastungen noch ohne Wert.</summary>
    public static SensorReading Read()
    {
        lock (gate)
        {
            try { return OperatingSystem.IsWindows() ? WindowsSensors.Read() : LinuxSensors.Read(); }
            catch (Exception ex)
            {
                if (!failed) ManagerLog.Write("Sensoren: " + ex);
                failed = true;
                return SensorReading.Empty;
            }
        }
    }

    /// <summary>Prozessorname, z. B. „AMD Ryzen AI 9 HX 370 w/ Radeon 890M“ (ohne Mehrfach-Leerzeichen).</summary>
    public static string? CpuName(string? raw) => raw == null ? null : Regex.Replace(raw.Trim(), @"\s+", " ");
}

// =====================================================================================================================
// Windows: Geräte über D3DKMT (gdi32, wie der Task-Manager), Werte über Leistungszähler (PDH, englische Namen –
// gehen auch unter deutschem Windows). Ohne Administratorrechte.
//   GPU Engine(*)\Utilization Percentage   je Prozess und Engine → je Gerät: Summe je Engine, davon das Maximum
//   GPU Adapter Memory(*)\Dedicated Usage  belegter eigener Grafikspeicher (iGPU: der im Treiber zugewiesene Teil)
//   Energy Meter(*)\Power                  RAPL_Package0_PKG = Leistung des Prozessors in mW (nicht überall vorhanden)
//   Thermal Zone Information(*)\High Precision Temperature   ACPI-Thermozonen in 1/10 K (nicht überall vorhanden)
// =====================================================================================================================
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class WindowsSensors
{
    private sealed record Adapter(string Luid, string Name, bool ComputeOnly, long DedicatedMb, int? Temperature);

    private static IntPtr query;
    private static IntPtr engineCounter, memoryCounter, powerCounter, thermalCounter;
    private static List<Adapter> adapters = new();
    private static DateTime adaptersRead = DateTime.MinValue;
    private static string? cpuName;
    private static bool npuWarned;

    public static SensorReading Read()
    {
        if (query == IntPtr.Zero)
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) { query = IntPtr.Zero; return SensorReading.Empty; }
            PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out engineCounter);
            PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out memoryCounter);
            PdhAddEnglishCounterW(query, @"\Energy Meter(*)\Power", IntPtr.Zero, out powerCounter);
            PdhAddEnglishCounterW(query, @"\Thermal Zone Information(*)\High Precision Temperature", IntPtr.Zero, out thermalCounter);
            cpuName = Sensors.CpuName(Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string);
        }
        // Geräte (und Temperatur der Grafik) höchstens alle 5 s neu lesen; Handles werden gleich wieder geschlossen
        if (DateTime.Now - adaptersRead > TimeSpan.FromSeconds(5))
        {
            adapters = ReadAdapters();
            adaptersRead = DateTime.Now;
        }
        PdhCollectQueryData(query);

        // Auslastung je Gerät: Engines aller Prozesse addieren, dann die stärkste Engine (wie der Task-Manager)
        var perEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, v) in Values(engineCounter))
        {
            Match m = Regex.Match(name, @"(luid_0x[0-9a-f]+_0x[0-9a-f]+)_phys_\d+_eng_(\d+)", RegexOptions.IgnoreCase);
            if (m.Success) perEngine[m.Value] = perEngine.GetValueOrDefault(m.Value) + v;
        }
        int? Load(string luid)
        {
            var engines = perEngine.Where(e => e.Key.StartsWith(luid + "_", StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).ToList();
            return engines.Count == 0 ? null : (int)Math.Round(Math.Clamp(engines.Max(), 0, 100));
        }
        var memory = Values(memoryCounter).ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);

        var gpus = new List<GpuInfo>();
        int? npuLoad = null;
        foreach (Adapter a in adapters)
        {
            if (a.ComputeOnly) { npuLoad = Load(a.Luid) ?? 0; continue; }
            if (a.Name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase) && !SystemInfo.NvidiaMissing) continue;   // kommt aus nvidia-smi
            long usedMb = memory.TryGetValue(a.Luid + "_phys_0", out double bytes) ? (long)(bytes / 1048576) : 0;
            gpus.Add(new GpuInfo(a.Name, Load(a.Luid) ?? 0, (int)usedMb, (int)a.DedicatedMb, a.Temperature, null));
        }
        if (Hardware.Npu != null && !adapters.Any(a => a.ComputeOnly) && !npuWarned)
        {
            npuWarned = true;   // Diagnose für den NPU-Test: welche Geräte Windows meldet
            ManagerLog.Write("NPU erkannt, aber kein Compute-Gerät in D3DKMT – Geräte: " +
                             string.Join(", ", adapters.Select(a => $"{a.Name} ({a.Luid})")));
        }

        double? watt = Values(powerCounter).FirstOrDefault(v => v.Name.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase)) is var pkg && pkg.Name != null
            ? pkg.Value / 1000 : null;
        var zones = Values(thermalCounter).Select(v => v.Value / 10 - 273.15).Where(t => t is > 0 and < 150).ToList();
        int? temp = zones.Count > 0 ? (int)Math.Round(zones.Max()) : null;
        return new SensorReading(cpuName, temp, watt, npuLoad, gpus);
    }

    /// <summary>Alle Grafik- und Compute-Geräte (auch NPU) außer Software-Geräten (Microsoft Basic Render Driver).</summary>
    private static List<Adapter> ReadAdapters()
    {
        const int Max = 32, InfoSize = 20;   // D3DKMT_ADAPTERINFO: hAdapter, LUID (2×4), NumOfSources, bPrecise…
        var result = new List<Adapter>();
        IntPtr list = Marshal.AllocHGlobal(Max * InfoSize);
        try
        {
            var e = new EnumAdapters3 { Filter = 1 /* IncludeComputeOnly */, NumAdapters = Max, Adapters = list };
            if (D3DKMTEnumAdapters3(ref e) != 0) return result;
            for (int i = 0; i < Math.Min(e.NumAdapters, Max); i++)
            {
                IntPtr item = list + i * InfoSize;
                uint handle = (uint)Marshal.ReadInt32(item);
                uint low = (uint)Marshal.ReadInt32(item + 4);
                uint high = (uint)Marshal.ReadInt32(item + 8);
                try
                {
                    uint flags = (uint)(QueryInt(handle, QueryAdapterType, 4) ?? 0);
                    if ((flags & 0x4) != 0) continue;   // SoftwareDevice
                    string name = QueryText(handle, QueryDriverDescription) ?? Lang.T("core.graphics2");
                    long dedicated = (QueryInt(handle, QuerySegmentSize, 24) ?? 0) / 1048576;   // DedicatedVideoMemorySize
                    // D3DKMT_ADAPTER_PERFDATA: Temperature (1/10 °C) bei Byte 56; viele Geräte liefern es nicht
                    int? temperature = QueryBytes(handle, QueryPerfData, 64) is byte[] perf && BitConverter.ToUInt32(perf, 56) is uint t and > 0 and < 1500
                        ? (int)Math.Round(t / 10.0) : null;
                    result.Add(new Adapter($"luid_0x{high:X8}_0x{low:X8}", name, (flags & 0x800) != 0, dedicated, temperature));
                }
                finally
                {
                    var close = new CloseAdapter { Handle = handle };
                    D3DKMTCloseAdapter(ref close);
                }
            }
        }
        finally { Marshal.FreeHGlobal(list); }
        return result;
    }

    private const int QuerySegmentSize = 3, QueryAdapterType = 15, QueryPerfData = 62, QueryDriverDescription = 65;

    private static byte[]? QueryBytes(uint handle, int type, int size)
    {
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            for (int i = 0; i < size; i++) Marshal.WriteByte(buf, i, 0);
            var q = new QueryAdapterInfo { Handle = handle, Type = type, Data = buf, Size = (uint)size };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return null;
            var bytes = new byte[size];
            Marshal.Copy(buf, bytes, 0, size);
            return bytes;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static long? QueryInt(uint handle, int type, int size) =>
        QueryBytes(handle, type, size) is byte[] b ? (size >= 8 ? BitConverter.ToInt64(b, 0) : BitConverter.ToUInt32(b, 0)) : null;

    private static string? QueryText(uint handle, int type)
    {
        if (QueryBytes(handle, type, 4096 * 2) is not byte[] b) return null;
        string s = System.Text.Encoding.Unicode.GetString(b);
        int end = s.IndexOf('\0');
        s = (end >= 0 ? s[..end] : s).Trim();
        return s.Length > 0 ? s : null;
    }

    /// <summary>Alle Instanzen eines Zählers mit gültigem Wert.</summary>
    private static List<(string Name, double Value)> Values(IntPtr counter)
    {
        var result = new List<(string, double)>();
        if (counter == IntPtr.Zero) return result;
        const uint Format = 0x200 /* DOUBLE */ | 0x8000 /* NOCAP100 */;
        uint size = 0, count = 0;
        PdhGetFormattedCounterArrayW(counter, Format, ref size, ref count, IntPtr.Zero);
        if (size == 0) return result;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, Format, ref size, ref count, buf) != 0) return result;
            for (int i = 0; i < count; i++)
            {
                IntPtr item = buf + i * 24;   // PDH_FMT_COUNTERVALUE_ITEM_W: Name-Zeiger, CStatus (+4 Füllung), double
                if (Marshal.ReadInt32(item + 8) != 0) continue;
                result.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "", BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + 16))));
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] private struct EnumAdapters3 { public ulong Filter; public int NumAdapters; public IntPtr Adapters; }
    [StructLayout(LayoutKind.Sequential)] private struct QueryAdapterInfo { public uint Handle; public int Type; public IntPtr Data; public uint Size; }
    [StructLayout(LayoutKind.Sequential)] private struct CloseAdapter { public uint Handle; }

    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters3(ref EnumAdapters3 e);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref QueryAdapterInfo q);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref CloseAdapter c);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr buffer);
}

// =====================================================================================================================
// Linux: Prozessor aus /proc/cpuinfo und hwmon (k10temp/coretemp), Leistung aus powercap (RAPL, oft nur für root
// lesbar – dann ohne Watt). AMD-Grafik (amdgpu) aus /sys/class/drm/card*/device: gpu_busy_percent, mem_info_vram_*
// (iGPU: der zugewiesene Speicher), hwmon temp1_input / power1_average. NPU-Auslastung gibt es unter Linux nicht.
// =====================================================================================================================
internal static class LinuxSensors
{
    private static string? cpuName;
    private static long lastEnergy;
    private static DateTime lastEnergyAt;

    public static SensorReading Read()
    {
        cpuName ??= Sensors.CpuName(File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2).ElementAtOrDefault(1));
        int? cpuTemp = null;
        foreach (string hw in Dirs("/sys/class/hwmon"))
            if (ReadText(Path.Combine(hw, "name")) is "k10temp" or "coretemp" or "zenpower" && ReadLong(Path.Combine(hw, "temp1_input")) is long mc)
            { cpuTemp = (int)Math.Round(mc / 1000.0); break; }

        double? watt = null;
        if (ReadLong("/sys/class/powercap/intel-rapl:0/energy_uj") is long uj)   // auch AMD (Kernel-Treiber intel_rapl)
        {
            if (lastEnergy > 0 && uj > lastEnergy) watt = (uj - lastEnergy) / 1e6 / (DateTime.Now - lastEnergyAt).TotalSeconds;
            lastEnergy = uj;
            lastEnergyAt = DateTime.Now;
        }

        var gpus = new List<GpuInfo>();
        foreach (string card in Dirs("/sys/class/drm").Where(d => Regex.IsMatch(Path.GetFileName(d), @"^card\d+$")))
        {
            string dev = Path.Combine(card, "device");
            if (ReadText(Path.Combine(dev, "vendor")) != "0x1002" || ReadLong(Path.Combine(dev, "gpu_busy_percent")) is not long busy) continue;
            long used = (ReadLong(Path.Combine(dev, "mem_info_vram_used")) ?? 0) / 1048576;
            long total = (ReadLong(Path.Combine(dev, "mem_info_vram_total")) ?? 0) / 1048576;
            int? temp = null; double? power = null;
            foreach (string hw in Dirs(Path.Combine(dev, "hwmon")))
            {
                if (ReadLong(Path.Combine(hw, "temp1_input")) is long t) temp = (int)Math.Round(t / 1000.0);
                if ((ReadLong(Path.Combine(hw, "power1_average")) ?? ReadLong(Path.Combine(hw, "power1_input"))) is long p) power = p / 1e6;
            }
            string name = Hardware.Gpus.FirstOrDefault(g => g.Amd)?.Name ?? "AMD Radeon";
            gpus.Add(new GpuInfo(name, (int)busy, (int)used, (int)total, temp, power));
        }
        return new SensorReading(cpuName, cpuTemp, watt, null, gpus);
    }

    private static IEnumerable<string> Dirs(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path).Concat(Directory.GetFiles(path).Where(Directory.Exists)).Distinct() : Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    private static string? ReadText(string file)
    {
        try { return File.Exists(file) ? File.ReadAllText(file).Trim() : null; }
        catch { return null; }
    }

    private static long? ReadLong(string file) => long.TryParse(ReadText(file), out long v) ? v : null;
}
