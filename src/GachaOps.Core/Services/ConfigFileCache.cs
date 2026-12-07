using System.Text.Json;

namespace GachaOps.Core.Services;

internal readonly record struct ConfigFileStamp(long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc)
{
    public static ConfigFileStamp Read(FileInfo file) =>
        new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);

    public static ConfigFileStamp Read(FileStream stream) =>
        new(stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle), File.GetCreationTimeUtc(stream.SafeFileHandle));
}

internal sealed class ConfigFileCache<T>(
    int capacity,
    Func<JsonElement, T> summarize,
    JsonDocumentOptions options = default,
    Predicate<T>? canCache = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (ConfigFileStamp Stamp, T Summary)> _entries = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public T Read(string path)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var stamp = ConfigFileStamp.Read(stream);
            lock (_gate)
            {
                if (_entries.TryGetValue(fullPath, out var entry) && entry.Stamp == stamp)
                    return entry.Summary;
            }

            using var document = JsonDocument.Parse(stream, options);
            var summary = summarize(document.RootElement);
            var afterRead = ConfigFileStamp.Read(stream);
            lock (_gate)
            {
                if ((canCache is null || canCache(summary)) && stamp == afterRead)
                {
                    if (_entries.Count >= capacity && !_entries.ContainsKey(fullPath))
                        _entries.Remove(_entries.Keys.First());
                    _entries[fullPath] = (stamp, summary);
                }
                else
                {
                    _entries.Remove(fullPath);
                }
            }
            return summary;
        }
        catch
        {
            lock (_gate) _entries.Remove(fullPath);
            throw;
        }
    }
}
