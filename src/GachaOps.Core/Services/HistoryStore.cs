using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

public sealed class HistoryStore
{
    public static IComparer<RunRecord> LatestFirstComparer { get; } =
        Comparer<RunRecord>.Create(static (left, right) =>
        {
            var comparison = right.StartedAt.CompareTo(left.StartedAt);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = right.EndedAt.CompareTo(left.EndedAt);
            return comparison != 0 ? comparison : left.Id.CompareTo(right.Id);
        });

    private const int BufferSize = 64 * 1024;
    private static readonly byte[] NewLine = Encoding.UTF8.GetBytes(Environment.NewLine);
    private static readonly ConcurrentDictionary<string, HistoryFileAccess> Files = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _historyPath;
    private readonly TimeProvider _timeProvider;
    private readonly HistoryFileAccess _fileAccess;
    private ArrayBufferWriter<byte>? _writeBuffer;
    private HistorySnapshot? _snapshot;

    public HistoryStore(string? appDataRoot = null, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        var root = appDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GachaOps");
        _historyPath = Path.Combine(root, "runs", "history.jsonl");
        _fileAccess = Files.GetOrAdd(Path.GetFullPath(_historyPath), static _ => new HistoryFileAccess());
    }

    public string HistoryPath => _historyPath;

    public async Task AppendAsync(RunRecord record, CancellationToken cancellationToken = default)
    {
        await _fileAccess.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cutoff = _timeProvider.GetUtcNow().AddDays(-7);
            var stamp = ReadFileStamp();
            var snapshot = GetSnapshot(stamp, cutoff);
            RunRecord? persistedRecord = null;
            if (record.EndedAt >= cutoff)
            {
                var normalized = WithBoundedLogExcerpt(record);
                persistedRecord = FreezeLogExcerpt(normalized, copy: ReferenceEquals(record, normalized));
            }
            if (snapshot is null)
            {
                if (!stamp.Exists) Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
                var (records, rewriteRequired, scannedStamp) = await ScanAsync(stamp, cutoff, cancellationToken)
                    .ConfigureAwait(false);
                stamp = scannedStamp;
                if (rewriteRequired)
                {
                    if (persistedRecord is not null) records.Add(persistedRecord);
                    await RewriteAsync(records, cancellationToken).ConfigureAwait(false);
                    _snapshot = CreateSnapshot(ReadFileStamp(), records);
                    return;
                }
                snapshot = CreateSnapshot(stamp, records);
                _snapshot = snapshot;
            }
            if (persistedRecord is null) return;

            var line = SerializeLine(persistedRecord);
            _fileAccess.Revision++;
            await using (var stream = new FileStream(_historyPath, FileMode.Append, FileAccess.Write, FileShare.Read,
                             bufferSize: 1, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            }

            var updatedStamp = ReadFileStamp();
            if (updatedStamp.Exists && updatedStamp.Length == stamp.Length + line.Length
                && (!stamp.Exists || updatedStamp.CreationTimeUtc == stamp.CreationTimeUtc))
            {
                snapshot.Add(persistedRecord);
                snapshot.Stamp = updatedStamp;
                snapshot.Revision = _fileAccess.Revision;
            }
            else
            {
                _snapshot = null;
            }
        }
        catch
        {
            _snapshot = null;
            throw;
        }
        finally
        {
            _fileAccess.WriteGate.Release();
        }
    }

    public async Task<IReadOnlyList<RunRecord>> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        return await ReadCoreAsync(maximumCount: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RunRecord>> ReadLatestAsync(
        int maximumCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumCount);
        return await ReadCoreAsync(maximumCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RunRecord>> ReadCoreAsync(
        int? maximumCount,
        CancellationToken cancellationToken)
    {
        await _fileAccess.WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var cutoff = _timeProvider.GetUtcNow().AddDays(-7);
            var stamp = ReadFileStamp();
            if (GetSnapshot(stamp, cutoff) is { } cached) return cached.CopyLatest(maximumCount);

            var (records, rewriteRequired, scannedStamp) = await ScanAsync(stamp, cutoff, cancellationToken)
                .ConfigureAwait(false);
            stamp = scannedStamp;
            if (rewriteRequired)
            {
                try
                {
                    await RewriteAsync(records, cancellationToken).ConfigureAwait(false);
                    stamp = ReadFileStamp();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A read can return the retained snapshot even when pruning must wait.
                    return CreateSnapshot(default, records).CopyLatest(maximumCount);
                }
            }

            var snapshot = CreateSnapshot(stamp, records);
            if (stamp.Exists) _snapshot = snapshot;
            return snapshot.CopyLatest(maximumCount);
        }
        finally
        {
            _fileAccess.WriteGate.Release();
        }
    }

    private FileStamp ReadFileStamp()
    {
        var file = new FileInfo(_historyPath);
        return file.Exists ? new FileStamp(true, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : default;
    }

    private HistorySnapshot? GetSnapshot(FileStamp stamp, DateTimeOffset cutoff)
    {
        if (stamp.Exists && _snapshot is { } snapshot && snapshot.Stamp == stamp
            && snapshot.Revision == _fileAccess.Revision
            && snapshot.EarliestRetainedEndedAt >= cutoff)
        {
            return snapshot;
        }

        _snapshot = null;
        return null;
    }

    private HistorySnapshot CreateSnapshot(FileStamp stamp, List<RunRecord> records)
    {
        var earliest = DateTimeOffset.MaxValue;
        var alreadyOrdered = true;
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            if (record.EndedAt < earliest) earliest = record.EndedAt;
            // Equal keys still need to read back in original file order.
            alreadyOrdered &= index == 0 || LatestFirstComparer.Compare(records[index - 1], record) > 0;
        }

        if (!alreadyOrdered)
        {
            records = records.Order(LatestFirstComparer).ToList();
            records.Reverse();
        }
        return new HistorySnapshot(stamp, records, earliest) { Revision = _fileAccess.Revision };
    }

    private async Task<(List<RunRecord> Records, bool RewriteRequired, FileStamp Stamp)> ScanAsync(
        FileStamp stamp,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (records, rewriteRequired) = await ReadRetainedRecordsAsync(cutoff, cancellationToken)
                .ConfigureAwait(false);
            var currentStamp = ReadFileStamp();
            if (stamp == currentStamp) return (records, rewriteRequired, stamp);
            stamp = currentStamp;
        }
    }

    private async Task<(List<RunRecord> RetainedRecords, bool RewriteRequired)> ReadRetainedRecordsAsync(
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        var retainedRecords = new List<RunRecord>();
        var rewriteRequired = false;
        FileStream stream;
        try
        {
            stream = new FileStream(_historyPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return (retainedRecords, rewriteRequired);
        }
        catch (DirectoryNotFoundException)
        {
            return (retainedRecords, rewriteRequired);
        }

        await using var ownedStream = stream;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var count = await stream.ReadAtLeastAsync(buffer.AsMemory(0, BufferSize), 4, false, cancellationToken)
                .ConfigureAwait(false);
            if (HasLegacyEncodingBom(buffer.AsSpan(0, count)))
            {
                stream.Position = 0;
                using var reader = new StreamReader(stream, leaveOpen: true);
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    try { AddRecord(JsonSerializer.Deserialize(line, GachaOpsJsonContext.Default.RunRecord)); }
                    catch (JsonException) { rewriteRequired = true; }
                }
                // Keep a legacy UTF-16/32 row readable, then rewrite before appending UTF-8.
                return (retainedRecords, true);
            }

            ArrayBufferWriter<byte>? carry = null;
            var firstLine = true;
            var previousWasCr = false;
            var endsWithNewLine = true;
            while (count != 0)
            {
                endsWithNewLine = buffer[count - 1] == (byte)'\n';
                var remaining = buffer.AsSpan(0, count);
                while (!remaining.IsEmpty)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (previousWasCr && remaining[0] == (byte)'\n') remaining = remaining[1..];
                    previousWasCr = false;
                    if (remaining.IsEmpty) break;

                    var separator = remaining.IndexOfAny((byte)'\r', (byte)'\n');
                    if (separator < 0)
                    {
                        (carry ??= new ArrayBufferWriter<byte>()).Write(remaining);
                        break;
                    }

                    var line = remaining[..separator];
                    if (carry is { WrittenCount: > 0 })
                    {
                        carry.Write(line);
                        ReadLine(carry.WrittenSpan, firstLine);
                        carry.ResetWrittenCount();
                    }
                    else
                    {
                        ReadLine(line, firstLine);
                    }

                    firstLine = false;
                    previousWasCr = remaining[separator] == (byte)'\r';
                    remaining = remaining[(separator + 1)..];
                }
                count = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false);
            }
            if (carry is { WrittenCount: > 0 }) ReadLine(carry.WrittenSpan, firstLine);
            rewriteRequired |= !endsWithNewLine;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (retainedRecords, rewriteRequired);

        void ReadLine(ReadOnlySpan<byte> line, bool firstLine)
        {
            if (firstLine && line.StartsWith(Encoding.UTF8.Preamble)) line = line[3..];
            try
            {
                AddRecord(line.IsEmpty ? null : HistoryJsonLine.TryRead(line)
                    ?? JsonSerializer.Deserialize(line, GachaOpsJsonContext.Default.RunRecord));
            }
            catch (JsonException)
            {
                rewriteRequired = true;
            }
        }

        void AddRecord(RunRecord? record)
        {
            if (record is null || record.EndedAt < cutoff)
            {
                rewriteRequired = true;
                return;
            }

            var normalized = WithBoundedLogExcerpt(record);
            rewriteRequired |= !ReferenceEquals(record, normalized);
            retainedRecords.Add(FreezeLogExcerpt(normalized, copy: false));
        }
    }

    private static bool HasLegacyEncodingBom(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(Encoding.Unicode.Preamble)
        || bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)
        || bytes.StartsWith<byte>([0, 0, 0xFE, 0xFF]);

    private ReadOnlyMemory<byte> SerializeLine(RunRecord record)
    {
        var buffer = _writeBuffer ??= new ArrayBufferWriter<byte>();
        buffer.ResetWrittenCount();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            JsonSerializer.Serialize(writer, record, GachaOpsJsonContext.Default.RunRecord);
        }
        buffer.Write(NewLine);
        return buffer.WrittenMemory;
    }

    private async Task RewriteAsync(
        IReadOnlyList<RunRecord> records,
        CancellationToken cancellationToken)
    {
        var temporaryPath = string.Concat(_historyPath, ".", Guid.NewGuid().ToString("N"), ".tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, bufferSize: 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                foreach (var record in records)
                {
                    await stream.WriteAsync(SerializeLine(record), cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
            }

            _fileAccess.Revision++;
            File.Move(temporaryPath, _historyPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static RunRecord WithBoundedLogExcerpt(RunRecord record)
    {
        var excerpt = record.LogExcerpt;
        if (excerpt is null) return record with { LogExcerpt = Array.Empty<string>() };
        if (excerpt.Count == 0) return record;
        if (record.State is not (RunState.Failed or RunState.TimedOut or RunState.CompletedWithErrors))
            return record with { LogExcerpt = Array.Empty<string>() };

        if (excerpt.Count <= 20)
        {
            var clean = true;
            foreach (var line in excerpt)
            {
                if (string.IsNullOrWhiteSpace(line) || line.Length > 600 || line.AsSpan().ContainsAny('\r', '\n'))
                {
                    clean = false;
                    break;
                }
            }
            if (clean) return record;
        }

        return record with
        {
            LogExcerpt = excerpt.Where(line => !string.IsNullOrWhiteSpace(line)).TakeLast(20)
                .Select(line => line.Replace('\r', ' ').Replace('\n', ' '))
                .Select(line => line.Length <= 600 ? line : string.Concat(line.AsSpan(0, 597), "..."))
                .ToArray()
        };
    }

    private static RunRecord FreezeLogExcerpt(RunRecord record, bool copy)
    {
        var original = record.LogExcerpt;
        if (ReferenceEquals(original, Array.Empty<string>())) return record;
        if (original.Count == 0) return record with { LogExcerpt = Array.Empty<string>() };
        var excerpt = !copy && original is IList<string> owned ? owned : original.ToArray();
        return record with { LogExcerpt = new ReadOnlyCollection<string>(excerpt) };
    }

    private readonly record struct FileStamp(bool Exists, long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);

    private sealed class HistoryFileAccess
    {
        public SemaphoreSlim WriteGate { get; } = new(1, 1);
        // Shared by stores targeting the same path, even when a rewrite preserves the file stamp.
        public long Revision { get; set; }
    }

    // Only clean snapshots are cached. The newest end of the list supports amortized O(1) appends.
    private sealed class HistorySnapshot(FileStamp stamp, List<RunRecord> oldestFirst, DateTimeOffset earliestEndedAt)
    {
        public FileStamp Stamp { get; set; } = stamp;
        public long Revision { get; set; }
        public DateTimeOffset EarliestRetainedEndedAt { get; private set; } = earliestEndedAt;

        public void Add(RunRecord record)
        {
            var low = 0;
            var high = oldestFirst.Count;
            if (high == 0 || LatestFirstComparer.Compare(record, oldestFirst[^1]) < 0)
            {
                oldestFirst.Add(record);
            }
            else
            {
                while (low < high)
                {
                    var middle = low + (high - low) / 2;
                    if (LatestFirstComparer.Compare(record, oldestFirst[middle]) < 0) low = middle + 1;
                    else high = middle;
                }
                oldestFirst.Insert(low, record);
            }
            if (record.EndedAt < EarliestRetainedEndedAt) EarliestRetainedEndedAt = record.EndedAt;
        }

        public RunRecord[] CopyLatest(int? maximumCount)
        {
            var result = new RunRecord[Math.Min(maximumCount ?? oldestFirst.Count, oldestFirst.Count)];
            for (var index = 0; index < result.Length; index++)
                result[index] = oldestFirst[oldestFirst.Count - 1 - index];
            return result;
        }
    }
}
