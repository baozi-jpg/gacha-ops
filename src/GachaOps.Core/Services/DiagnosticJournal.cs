using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace GachaOps.Core.Services;

internal static class DiagnosticJournal
{
    private static readonly ConcurrentDictionary<string, string> MutexNames = new(StringComparer.Ordinal);

    public static void Append(string path, string line) =>
        WithExclusiveAccess(path, () => File.AppendAllText(path, line));

    // The scheduled reminder and the main window can write the same journal from different processes.
    public static void WithExclusiveAccess(string path, Action write)
    {
        var fullPath = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) fullPath = fullPath.ToUpperInvariant();
        var name = MutexNames.GetOrAdd(fullPath, static path =>
            $"GachaOps-Log-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))}");
        using var mutex = OpenMutex(name);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("诊断日志正忙");
        }
        catch (AbandonedMutexException)
        {
            // The writer exited. This thread now owns the mutex.
        }
        try { write(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static Mutex OpenMutex(string name)
    {
        try
        {
            return new Mutex(false, name, new NamedWaitHandleOptions
            {
                CurrentUserOnly = true,
                CurrentSessionOnly = false
            });
        }
        catch (WaitHandleCannotBeOpenedException exception)
        {
            throw new IOException("无法打开诊断日志锁", exception);
        }
    }
}
