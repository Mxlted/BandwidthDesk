using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace BandwidthDesk.Core.Processes;

/// <summary>
/// Reads a process's executable with limited query access. Windows grants that for many protected and
/// SYSTEM processes that refuse <see cref="System.Diagnostics.Process.MainModule"/>, and refusal returns
/// null instead of raising an exception.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ProcessImage
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_NAME_NATIVE = 1;
    private const int MaxPathLength = 32767;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] path, ref uint length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Returns the full path of the executable where it is now, with links resolved, or null if the process
    /// is gone or refuses access.
    /// </summary>
    public static string? GetPath(int processId) => Query(processId, 0);

    /// <summary>
    /// Returns the file name the process was started from, or null as for <see cref="GetPath"/>. Programs
    /// that update themselves while running rename their file. This name stays the one process lists show.
    /// </summary>
    public static string? GetFileName(int processId) => Path.GetFileName(Query(processId, PROCESS_NAME_NATIVE));

    private static string? Query(int processId, uint flags)
    {
        if (processId <= 0) return null;
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == IntPtr.Zero) return null;
        try
        {
            // Almost every path fits the first buffer. Long-path executables get the documented maximum.
            foreach (int capacity in stackalloc[] { 512, MaxPathLength })
            {
                var buffer = new char[capacity];
                uint length = (uint)capacity;
                if (QueryFullProcessImageNameW(process, flags, buffer, ref length))
                    return length > 0 ? new string(buffer, 0, (int)length) : null;
            }
            return null;
        }
        finally { CloseHandle(process); }
    }
}
