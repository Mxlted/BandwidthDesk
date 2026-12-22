using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using BandwidthDesk.Core.Models;
using Serilog;

namespace BandwidthDesk.Core.Processes;

[SupportedOSPlatform("windows")]
public sealed class ProcessService
{
    private sealed record Executable(string Path, string? Description, string? CompanyName, bool IsMicrosoft);

    // Reading a module list and version resource is most of the cost of a scan, and neither changes while
    // a process runs. Each process is read once and forgotten after the first scan it is missing from.
    private readonly object _gate = new();
    private Dictionary<(int ProcessId, string Image), Executable> _executables = new();

    /// <summary>
    /// Enumerates running processes that look like user-facing apps or services we might want to limit.
    /// Skips System Idle Process (PID 0). Best-effort: some processes refuse even limited access.
    /// </summary>
    public IReadOnlyList<ProcessInfo> GetProcesses(bool includeSystem = false)
    {
        lock (_gate) return ScanProcesses(includeSystem);
    }

    private List<ProcessInfo> ScanProcesses(bool includeSystem)
    {
        var result = new List<ProcessInfo>(256);
        var executables = new Dictionary<(int ProcessId, string Image), Executable>(_executables.Count);
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == 0)
                    continue;

                string name;
                try { name = p.ProcessName; }
                catch { name = $"pid-{p.Id}"; }

                if (!includeSystem && IsSystemProcess(name))
                {
                    continue;
                }

                Executable? executable = null;
                if (ProcessImage.GetPath(p.Id) is { } image)
                {
                    // The image path is part of the key so a recycled PID is read again.
                    if (!_executables.TryGetValue((p.Id, image), out executable))
                        executable = ReadExecutable(p, image);
                    executables[(p.Id, image)] = executable;
                }

                long ws = 0;
                try { ws = p.WorkingSet64; } catch { /* ignore */ }

                result.Add(new ProcessInfo(p.Id, name, executable?.Path, executable?.Description,
                    executable?.CompanyName, ws, executable?.IsMicrosoft ?? false));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Skipping process pid={Pid}", SafePid(p));
            }
            finally
            {
                p.Dispose();
            }
        }

        _executables = executables;
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static Executable ReadExecutable(Process process, string image)
    {
        // Prefer the path the process was started with, because a saved path rule may hold one that goes
        // through a junction. Protected processes refuse it, so fall back to the resolved image path.
        string path = image;
        try { path = process.MainModule?.FileName ?? image; }
        catch (Exception) { /* access denied, or the process just exited */ }

        FileVersionInfo? version = null;
        try { version = FileVersionInfo.GetVersionInfo(path); }
        catch (Exception) { /* the file may be gone or unreadable */ }

        return new Executable(path, version?.FileDescription, version?.CompanyName,
            IsMicrosoftProcess(path, version?.CompanyName));
    }

    /// <summary>
    /// Returns the executable file name (without extension) for a given pid, or null if unavailable.
    /// </summary>
    public string? GetProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch { return null; }
    }

    private static int SafePid(Process p)
    {
        try { return p.Id; } catch { return -1; }
    }

    private static bool IsSystemProcess(string name)
    {
        // Very conservative blocklist; only the obvious ones the user can never limit usefully.
        return name.Equals("System", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Registry", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Memory Compression", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Secure System", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Heuristic: a process is "Microsoft / system" if its EXE lives under %SystemRoot%
    /// or its FileVersionInfo CompanyName starts with "Microsoft". This filters out the long
    /// tail of svchost / dllhost / system service processes a typical user never wants to cap.
    /// </summary>
    private static bool IsMicrosoftProcess(string? path, string? company)
    {
        if (!string.IsNullOrEmpty(company)
            && company.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                var sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(sysRoot))
                {
                    var fullPath = Path.GetFullPath(path);
                    var fullRoot = Path.GetFullPath(sysRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
                        || fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || fullPath.StartsWith(fullRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Invalid or inaccessible paths are treated as non-Microsoft by this heuristic.
            }
        }

        return false;
    }
}
