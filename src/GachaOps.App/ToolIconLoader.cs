using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GachaOps.App;

internal static class ToolIconLoader
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint CoInitApartmentThreaded = 0x2;
    private const int MaxCacheEntries = 256;
    private const int RpcChangedMode = unchecked((int)0x80010106);
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheGate = new();
    private static readonly BlockingCollection<(string Path, TaskCompletionSource<ImageSource?> Completion)> StaRequests = new();
    private static readonly Lazy<Thread> StaWorker = new(StartStaWorker);
    private static int _cacheVersion;

    public static ImageSource? Load(string? executablePath)
    {
        var path = executablePath?.Trim();
        if (string.IsNullOrEmpty(path)) return null;
        if (Cache.TryGetValue(path, out var icon)) return icon;

        var version = Volatile.Read(ref _cacheVersion);
        if (!File.Exists(path)) return CacheIcon(path, null, version);
        return Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            ? ExtractIconOnSta(path, version)
            : ExtractOnStaWorkerAsync(path).GetAwaiter().GetResult();
    }

    public static Task<ImageSource?> LoadAsync(string? executablePath)
    {
        var path = executablePath?.Trim();
        if (string.IsNullOrEmpty(path)) return Task.FromResult<ImageSource?>(null);
        return Cache.TryGetValue(path, out var icon) ? Task.FromResult(icon) : ExtractOnStaWorkerAsync(path);
    }

    public static void Invalidate(string? executablePath)
    {
        var path = executablePath?.Trim();
        if (string.IsNullOrEmpty(path)) return;
        lock (CacheGate)
        {
            _cacheVersion++;
            Cache.TryRemove(path, out _);
        }
    }

    private static Task<ImageSource?> ExtractOnStaWorkerAsync(string path)
    {
        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _ = StaWorker.Value;
            StaRequests.Add((path, completion));
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
        return completion.Task;
    }

    private static Thread StartStaWorker()
    {
        var thread = new Thread(StaWorkerLoop) { IsBackground = true, Name = "GachaOps.ToolIconLoader" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    private static void StaWorkerLoop()
    {
        var result = CoInitializeEx(nint.Zero, CoInitApartmentThreaded);
        try
        {
            foreach (var (path, completion) in StaRequests.GetConsumingEnumerable())
            {
                try
                {
                    completion.SetResult(result >= 0 || result == RpcChangedMode ? LoadUncachedOnSta(path) : null);
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            }
        }
        finally
        {
            if (result >= 0) CoUninitialize();
        }
    }

    private static ImageSource? LoadUncachedOnSta(string path)
    {
        var version = Volatile.Read(ref _cacheVersion);
        if (Cache.TryGetValue(path, out var cached)) return cached;
        return File.Exists(path) ? LoadExistingOnSta(path, version) : CacheIcon(path, null, version);
    }

    private static ImageSource? CacheIcon(string path, ImageSource? icon, int version)
    {
        lock (CacheGate)
        {
            // An extraction started before invalidation must not restore an old cache entry.
            if (version != _cacheVersion) return icon;
            if (Cache.TryGetValue(path, out var cached)) return cached;
            if (Cache.Count >= MaxCacheEntries) Cache.Clear();
            Cache[path] = icon;
            return icon;
        }
    }

    private static ImageSource? ExtractIconOnSta(string path, int version)
    {
        var result = CoInitializeEx(nint.Zero, CoInitApartmentThreaded);
        if (result < 0 && result != RpcChangedMode) return null;

        try
        {
            return LoadExistingOnSta(path, version);
        }
        finally
        {
            if (result >= 0) CoUninitialize();
        }
    }

    private static ImageSource? LoadExistingOnSta(string path, int version)
    {
        try
        {
            var icon = ReadShellIcon(path);
            return icon is null ? null : CacheIcon(path, icon, version);
        }
        catch (Exception error) when (error is ArgumentException or ExternalException)
        {
            return null;
        }
    }

    private static ImageSource? ReadShellIcon(string executablePath)
    {
        var result = SHGetFileInfo(
            executablePath,
            0,
            out var info,
            (uint)Marshal.SizeOf<ShFileInfo>(),
            ShgfiIcon | ShgfiLargeIcon);
        if (result == 0 || info.IconHandle == nint.Zero)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                info.IconHandle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            _ = DestroyIcon(info.IconHandle);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(
        string path,
        uint fileAttributes,
        out ShFileInfo fileInfo,
        uint fileInfoSize,
        uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint iconHandle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint IconHandle;
        public int IconIndex;
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string? DisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string? TypeName;
    }
}
