using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GachaOps.Core.Adapters;

internal static class ProcessSnapshot
{
    private const uint SnapshotProcesses = 2;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;
    private const int NoMoreFiles = 18;
    private const int InvalidParameter = 87;
    private const int InsufficientBuffer = 122;

    internal readonly record struct Match(int Id, DateTimeOffset? StartedAt)
    {
        // A name match with unknown identity can block an update, but cannot authorize a close.
        public bool CouldHaveStartedAfter(DateTimeOffset cutoff) => StartedAt is not { } startedAt || startedAt >= cutoff;
    }

    public static bool IsAnyProcessNameRunning(string? configuredName, string? defaultName)
    {
        if (string.IsNullOrWhiteSpace(configuredName) && string.IsNullOrWhiteSpace(defaultName))
            return false;

        var configured = StripExe(configuredName.AsSpan()).ToString();
        var fallback = StripExe(defaultName.AsSpan()).ToString();
        if (!OperatingSystem.IsWindows())
        {
            return ScanManaged(process =>
            {
                if (!NameMatches(StripExe(process.ProcessName), configured, fallback)) return false;
                try { return !process.HasExited; }
                catch (Win32Exception) { return true; }
            });
        }

        var maxNameLength = Math.Max(configured.Length, fallback.Length) + ".exe".Length;
        return ScanWindows(maxNameLength, (id, name) =>
        {
            if (!NameMatches(StripExe(name), configured, fallback)) return false;
            using var handle = OpenProcess(QueryLimitedInformation, false, id);
            // ERROR_ACCESS_DENIED and other unknown outcomes must not allow a duplicate launch.
            return handle.IsInvalid ? Marshal.GetLastWin32Error() != InvalidParameter : IsPossiblyAlive(handle);
        });
    }

    public static IReadOnlyList<Match> FindProcessesByPaths(IReadOnlyCollection<string> candidatePaths)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidatePaths)
        {
            if (!string.IsNullOrWhiteSpace(path)) paths.Add(Path.GetFullPath(path));
        }

        var names = new HashSet<string>(paths.Select(path => Path.GetFileName(path)), StringComparer.OrdinalIgnoreCase);
        var matches = new List<Match>();
        if (paths.Count == 0) return matches;

        if (!OperatingSystem.IsWindows())
        {
            ScanManaged(process =>
            {
                if (!names.Contains(process.ProcessName)) return false;
                try
                {
                    if (!process.HasExited && process.MainModule?.FileName is { } path && paths.Contains(Path.GetFullPath(path)))
                        matches.Add(new Match(process.Id, process.StartTime.ToUniversalTime()));
                }
                catch (Win32Exception)
                {
                    matches.Add(new Match(process.Id, null));
                }
                return false;
            });
            return matches;
        }

        ScanWindows(names.Max(static name => name.Length), (id, name) =>
        {
            if (!names.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name)) return false;

            using var handle = OpenProcess(QueryLimitedInformation, false, id);
            if (handle.IsInvalid)
            {
                if (Marshal.GetLastWin32Error() != InvalidParameter) matches.Add(new Match(id, null));
                return false;
            }
            if (!IsPossiblyAlive(handle)) return false;

            var path = ReadImagePath(handle);
            if (path is not null && !paths.Contains(Path.GetFullPath(path))) return false;
            var hasTimes = GetProcessTimes(handle, out var creationTime, out _, out _, out _);
            if (IsPossiblyAlive(handle))
            {
                var startedAt = hasTimes && path is not null
                    ? (DateTimeOffset?)DateTimeOffset.FromFileTime(creationTime).ToUniversalTime()
                    : null;
                matches.Add(new Match(id, startedAt));
            }
            return false;
        });
        return matches;
    }

    private static string? ReadImagePath(SafeProcessHandle process)
    {
        var length = 260;
        var buffer = new StringBuilder(length);
        if (QueryFullProcessImageNameW(process, 0, buffer, ref length)) return buffer.ToString();
        if (Marshal.GetLastWin32Error() != InsufficientBuffer) return null;

        length = 32_768;
        buffer.EnsureCapacity(length);
        return QueryFullProcessImageNameW(process, 0, buffer, ref length) ? buffer.ToString() : null;
    }

    private static bool IsPossiblyAlive(SafeProcessHandle process) =>
        !GetExitCodeProcess(process, out var exitCode) || exitCode == StillActive;

    private static ReadOnlySpan<char> StripExe(ReadOnlySpan<char> name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static bool NameMatches(ReadOnlySpan<char> name, string configured, string fallback) =>
        (configured.Length > 0 && name.Equals(configured, StringComparison.OrdinalIgnoreCase))
        || (fallback.Length > 0 && name.Equals(fallback, StringComparison.OrdinalIgnoreCase));

    private delegate bool VisitProcess(int id, ReadOnlySpan<char> name);

    private static bool ScanWindows(int maxNameLength, VisitProcess visit)
    {
        if (!WTSEnumerateProcessesW(nint.Zero, 0, 1, out var processes, out var count))
            return ScanToolhelp(visit);

        try
        {
            // WTS_PROCESS_INFOW contains two DWORDs followed by two native pointers.
            const int processIdOffset = sizeof(uint);
            const int processNameOffset = 2 * sizeof(uint);
            var entrySize = processNameOffset + 2 * IntPtr.Size;
            Span<char> name = maxNameLength <= 260 ? stackalloc char[maxNameLength] : new char[maxNameLength];
            var entry = processes;
            for (var index = 0u; index < count; index++, entry += entrySize)
            {
                var processName = Marshal.ReadIntPtr(entry, processNameOffset);
                if (processName == nint.Zero) continue;

                // Only inspect names up to the longest candidate, plus its null terminator.
                for (var length = 0; length <= name.Length; length++)
                {
                    var character = unchecked((char)Marshal.ReadInt16(processName, length * sizeof(char)));
                    if (character == '\0')
                    {
                        if (length > 0 && visit(Marshal.ReadInt32(entry, processIdOffset), name[..length]))
                            return true;
                        break;
                    }
                    if (length == name.Length) break;
                    name[length] = character;
                }
            }

            return false;
        }
        finally
        {
            if (processes != nint.Zero) WTSFreeMemory(processes);
        }
    }

    private static bool ScanToolhelp(VisitProcess visit)
    {
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());

        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        var found = Process32FirstW(snapshot, ref entry);
        while (found)
        {
            ReadOnlySpan<ushort> image = entry.ExecutableName;
            var name = MemoryMarshal.Cast<ushort, char>(image);
            var terminator = name.IndexOf('\0');
            if (visit(entry.ProcessId, terminator >= 0 ? name[..terminator] : name)) return true;
            found = Process32NextW(snapshot, ref entry);
        }

        var error = Marshal.GetLastWin32Error();
        if (error != NoMoreFiles) throw new Win32Exception(error);
        return false;
    }

    private static bool ScanManaged(Func<Process, bool> visit)
    {
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                try { if (visit(process)) return true; }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public int ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int Priority;
        public uint Flags;
        public ExecutableNameBuffer ExecutableName;
    }

    [InlineArray(260)]
    private struct ExecutableNameBuffer
    {
        private ushort _element;
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateProcessesW(nint server, uint reserved, uint version,
        out nint processes, out uint count);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(nint memory);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);
}
