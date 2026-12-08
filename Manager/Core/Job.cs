using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Local_AI_Manager;

/// <summary>
/// Windows-Job-Objekt: llama-swap (und alles, was es startet) gehoert zum Local AI Manager.
/// Endet der Local AI Manager - auch hart per Task-Manager oder durch einen Absturz -, schliesst Windows
/// den Job und beendet dabei alle Prozesse darin (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE).
/// Linux: kein Gegenstück nötig – beim normalen Beenden stoppt der Manager llama-swap selbst (SIGTERM, siehe
/// Platform.Terminate); nach einem Absturz übernimmt der nächste Start ein noch laufendes llama-swap.
/// </summary>
internal static class Job
{
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;      // Programme, die ausdruecklich raus wollen, duerfen
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint cbInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    // Bewusst nie geschlossen: Windows schliesst das Handle erst, wenn dieser Prozess endet.
    private static IntPtr handle = IntPtr.Zero;

    public static void Record(Process p)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (handle == IntPtr.Zero)
            {
                IntPtr h = CreateJobObject(IntPtr.Zero, null);
                if (h == IntPtr.Zero) return;
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK;
                if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info,
                                             (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                    return;
                handle = h;
            }
            AssignProcessToJobObject(handle, p.Handle);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Job-Objekt: " + ex.Message);
        }
    }
}
