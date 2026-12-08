using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Local_AI_Manager;

internal sealed record GpuInfo(string Name, int Last, int VramUsedMb, int VramTotalMb, int? Temperature, double? Watt);

/// <summary>RAM und CPU über die Windows-API bzw. unter Linux aus /proc, Grafikkarte über nvidia-smi.</summary>
internal static class SystemInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    private static long prevIdle, prevKernel, prevUser;
    private static bool nvidiaMissing;

    /// <summary>Belegter und gesamter Arbeitsspeicher in GB.</summary>
    public static (double Used, double Total) Ram()
    {
        if (!OperatingSystem.IsWindows()) return LinuxRam();
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return (0, 0);
        const double gb = 1024.0 * 1024 * 1024;
        return ((m.ullTotalPhys - m.ullAvailPhys) / gb, m.ullTotalPhys / gb);
    }

    /// <summary>CPU-Last in Prozent seit dem letzten Aufruf.</summary>
    public static double? Cpu()
    {
        long idle, kernel, user;
        if (!OperatingSystem.IsWindows())
        {
            if (!LinuxCpuTimes(out idle, out kernel, out user)) return null;
        }
        else if (!GetSystemTimes(out idle, out kernel, out user)) return null;
        long dIdle = idle - prevIdle, dTotal = (kernel - prevKernel) + (user - prevUser);   // kernel enthält idle
        bool firstOne = prevKernel == 0;
        prevIdle = idle; prevKernel = kernel; prevUser = user;
        if (firstOne || dTotal <= 0) return null;
        return Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
    }

    /// <summary>Linux: MemTotal und MemAvailable aus /proc/meminfo (Angaben in kB).</summary>
    private static (double Used, double Total) LinuxRam()
    {
        try
        {
            long total = 0, available = 0;
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) total = KiloBytes(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) available = KiloBytes(line);
            }
            const double gb = 1024.0 * 1024;
            return total > 0 ? ((total - available) / gb, total / gb) : (0, 0);
        }
        catch { return (0, 0); }
    }

    private static long KiloBytes(string line) =>
        long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), out long v) ? v : 0;

    /// <summary>
    /// Linux: Summen aus der ersten Zeile von /proc/stat (user nice system idle iowait irq softirq steal), so aufbereitet
    /// wie GetSystemTimes unter Windows: kernel enthält idle.
    /// </summary>
    private static bool LinuxCpuTimes(out long idle, out long kernel, out long user)
    {
        idle = kernel = user = 0;
        try
        {
            string? first = File.ReadLines("/proc/stat").FirstOrDefault();
            if (first == null || !first.StartsWith("cpu ", StringComparison.Ordinal)) return false;
            long[] v = first.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
                            .Select(x => long.TryParse(x, out long n) ? n : 0).ToArray();
            if (v.Length < 5) return false;
            long Value(int i) => i < v.Length ? v[i] : 0;
            idle = Value(3) + Value(4);                               // idle + iowait
            user = Value(0) + Value(1);                               // user + nice
            kernel = Value(2) + Value(5) + Value(6) + Value(7) + idle;  // system + irq + softirq + steal + idle
            return true;
        }
        catch { return false; }
    }

    public static bool NvidiaMissing => nvidiaMissing;

    public static async Task<GpuInfo?> GpuAsync()
    {
        if (nvidiaMissing) return null;
        string exe = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(exe)) exe = "nvidia-smi";
        Process? p = null;
        try
        {
            p = Process.Start(new ProcessStartInfo(exe,
                "--query-gpu=name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            });
            if (p == null) return null;
            using var cts = new CancellationTokenSource(4000);
            string text = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);

            string? textLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (textLine == null) return null;
            string[] t = textLine.Split(',', StringSplitOptions.TrimEntries);
            if (t.Length < 6) return null;
            return new GpuInfo(t[0], Whole(t[1]) ?? 0, Whole(t[2]) ?? 0, Whole(t[3]) ?? 0, Whole(t[4]), Comma(t[5]));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            nvidiaMissing = true;   // nvidia-smi nicht vorhanden
            return null;
        }
        catch
        {
            try { if (p is { HasExited: false }) p.Kill(); } catch { }
            return null;
        }
        finally
        {
            p?.Dispose();
        }
    }

    /// <summary>
    /// Höchste CUDA-Version, die der NVIDIA-Treiber kann (Zeile "CUDA Version: 13.0" bzw. "CUDA UMD Version: 13.4" von nvidia-smi), z. B. (13, 0).
    /// null = keine NVIDIA-Karte bzw. nvidia-smi fehlt.
    /// </summary>
    public static async Task<(int Major, int Minor)?> DriverCudaAsync()
    {
        try
        {
            string exe = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (!OperatingSystem.IsWindows() || !File.Exists(exe)) exe = "nvidia-smi";
            using Process p = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            }) ?? throw new Exception();
            using var cts = new CancellationTokenSource(8000);
            string text = await p.StandardOutput.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            // ältere Treiber: "CUDA Version: 13.0", neuere (ab 6xx): "CUDA UMD Version: 13.4"
            var m = System.Text.RegularExpressions.Regex.Match(text, @"CUDA(?: \w+)? Version:\s*(\d+)\.(\d+)");
            return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : null;
        }
        catch { return null; }
    }

    private static int? Whole(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? (int)Math.Round(d) : null;

    private static double? Comma(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;
}
