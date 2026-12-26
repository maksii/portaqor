using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Portaqor.TestKit;

/// <summary>Stops a process in the middle of whatever it does, and lets it go on. The system still accepts its connections.</summary>
internal static partial class ProcessFreezer
{
    /// <summary>.NET has no name for this signal, but accepts the number of the platform.</summary>
    private static PosixSignal Stop => (PosixSignal)(OperatingSystem.IsMacOS() ? 17 : 19);

    public static void Freeze(Process process)
    {
        if (OperatingSystem.IsWindows()) Check(NtSuspendProcess(process.SafeHandle));
        else process.SafeHandle.Signal(Stop);
    }

    public static void Resume(Process process)
    {
        if (OperatingSystem.IsWindows()) Check(NtResumeProcess(process.SafeHandle));
        else process.SafeHandle.Signal(PosixSignal.SIGCONT);
    }

    /// <summary>
    /// A process and every process that it has started, and theirs. They are found by their parent and not by name: on Linux .NET calls a
    /// Node process "node-MainThread". The caller disposes them.
    /// </summary>
    public static Process[] Tree(int root)
    {
        var parents = OperatingSystem.IsMacOS() ? MacParents() : null;
        var candidates = Process.GetProcesses().Select(process => (Process: process,
            Parent: parents is null ? ParentOf(process) : parents.GetValueOrDefault(process.Id))).ToList();
        List<Process> found = [Process.GetProcessById(root)];
        for (var next = 0; next < found.Count; next++)
        {
            var parent = found[next];
            // Windows keeps the ID of a parent that has ended, and gives it to another process: a child is never older than its parent.
            found.AddRange(candidates.Where(candidate => candidate.Parent == parent.Id && candidate.Process.StartTime >= parent.StartTime).Select(candidate => candidate.Process));
        }
        foreach (var (process, _) in candidates.Where(candidate => !found.Contains(candidate.Process))) process.Dispose();
        return [.. found];
    }

    // macOS has no /proc. Ask for the two numeric columns once, without names or command lines.
    private static Dictionary<int, int> MacParents()
    {
        using var ps = Process.Start(new ProcessStartInfo("/bin/ps", ["-axo", "pid=,ppid="]) { RedirectStandardOutput = true })!;
        var parents = new Dictionary<int, int>();
        while (ps.StandardOutput.ReadLine() is { } line)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            parents[int.Parse(fields[0], CultureInfo.InvariantCulture)] = int.Parse(fields[1], CultureInfo.InvariantCulture);
        }
        ps.WaitForExit();
        if (ps.ExitCode != 0) throw new InvalidOperationException("ps could not list process parents.");
        return parents;
    }

    /// <summary>Null when it cannot be asked, for example a process of another user.</summary>
    private static int? ParentOf(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var information = new Information();
                return NtQueryInformationProcess(process.SafeHandle, 0, ref information, Marshal.SizeOf<Information>(), out _) < 0 ? null : (int)information.Parent;
            }

            // "pid (name) state parent …", and the name can hold spaces and brackets.
            var stat = File.ReadAllText($"/proc/{process.Id}/stat");
            return int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Check(int status)
    {
        if (status < 0) throw new InvalidOperationException($"Windows refused with 0x{status:x8}.");
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(SafeHandle process, int kind, ref Information information, int length, out int written);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(SafeHandle process);

    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(SafeHandle process);

    /// <summary>PROCESS_BASIC_INFORMATION of Windows.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Information
    {
        public nint ExitStatus;
        public nint Peb;
        public nint Affinity;
        public nint Priority;
        public nint Id;
        public nint Parent;
    }
}
