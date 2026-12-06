using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GachaOps.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace GachaOps.Core.Services;

public sealed class LogMonitor
{
    private const int ReadBufferCharacters = 8 * 1024;
    private const int MaxBufferedLineCharacters = 64 * 1024;
    private const int LongLineOverlapCharacters = 512;
    private const int MaxExcerptLines = 20;
    private const int MaxInternalErrorDetails = 8;
    private const int MaxInternalErrorDetailCharacters = 240;
    private const int ContinuityWindowBytes = 64;
    private readonly TimeSpan _pollInterval;

    public LogMonitor(TimeSpan? pollInterval = null)
    {
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(750);
    }

    public LogCheckpoint Capture(LogSource source)
    {
        var offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var fileStates = new Dictionary<string, LogCheckpoint.FileState>(StringComparer.OrdinalIgnoreCase);
        var unreadableExistingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in EnumerateLogFiles(source, out _))
        {
            long? knownLength = null;
            try
            {
                knownLength = new FileInfo(file).Length;
                using var stream = OpenLogFile(file);
                var offset = stream.Length;
                var fileState = CaptureFileState(stream, offset);
                offsets[file] = offset;
                fileStates[file] = fileState;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // The file disappeared while the snapshot was taken; do not record a stale offset.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the baseline of an existing unreadable/locked file so later scans
                // never re-read pre-launch log evidence from byte 0.
                if (knownLength is { } length)
                {
                    offsets[file] = length;
                }
                else
                {
                    unreadableExistingFiles.Add(file);
                }
            }
        }

        return new LogCheckpoint(offsets)
        {
            FileStates = fileStates,
            UnreadableExistingFiles = unreadableExistingFiles
        };
    }

    public async Task<RunResult> MonitorAsync(
        Process process,
        DateTimeOffset startedAt,
        LogSource source,
        LogCheckpoint checkpoint,
        Func<string, LogObservation> observeLine,
        TimeSpan noLogTimeout,
        TimeSpan hardTimeout,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        CompletionFinalizationPolicy completionFinalizationPolicy = CompletionFinalizationPolicy.CompleteOnEvidence)
    {
        return await MonitorCoreAsync(
            () => SafeHasExited(process),
            () => SafeExitCode(process),
            startedAt,
            source,
            checkpoint,
            observeLine,
            noLogTimeout,
            hardTimeout,
            progress,
            cancellationToken,
            completionFinalizationPolicy).ConfigureAwait(false);
    }

    public async Task<RunResult> MonitorCoreAsync(
        Func<bool> hasExited,
        Func<int?> getExitCode,
        DateTimeOffset startedAt,
        LogSource source,
        LogCheckpoint checkpoint,
        Func<string, LogObservation> observeLine,
        TimeSpan noLogTimeout,
        TimeSpan hardTimeout,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        CompletionFinalizationPolicy completionFinalizationPolicy = CompletionFinalizationPolicy.CompleteOnEvidence)
    {
        var offsets = new Dictionary<string, long>(checkpoint.Offsets, StringComparer.OrdinalIgnoreCase);
        var carries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var decodeStates = new Dictionary<string, Utf8FileDecodeState>(StringComparer.OrdinalIgnoreCase);
        var fileStates = new Dictionary<string, LogCheckpoint.FileState>(
            checkpoint.FileStates,
            StringComparer.OrdinalIgnoreCase);
        var unreadableExistingFiles = new HashSet<string>(
            checkpoint.UnreadableExistingFiles,
            StringComparer.OrdinalIgnoreCase);
        var pendingRotatedCarryBackups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var recentExcerpt = new Queue<LogExcerptEntry>();
        var evidenceExcerpt = new Queue<LogExcerptEntry>();
        var criticalExcerpt = new Queue<LogExcerptEntry>();
        var startedWorkItems = new HashSet<string>(StringComparer.Ordinal);
        var succeededWorkItems = new HashSet<string>(StringComparer.Ordinal);
        var failedWorkItems = new HashSet<string>(StringComparer.Ordinal);
        var internalErrorDetails = new List<string>();
        var internalErrorDetailSet = new HashSet<string>(StringComparer.Ordinal);
        var completionEvidenceObserved = false;
        var internalErrorObserved = false;
        var blockingFailureObserved = false;
        var logReadFailed = false;
        var monitorStartTimestamp = Stopwatch.GetTimestamp();
        var initialElapsed = DateTimeOffset.Now - startedAt;
        if (initialElapsed < TimeSpan.Zero)
        {
            initialElapsed = TimeSpan.Zero;
        }
        var lastActivityTimestamp = monitorStartTimestamp;
        var lastActivityInitialElapsed = initialElapsed;
        long nextLogLineSequence = 0;

        void ProcessLine(string line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = observeLine(line);
            cancellationToken.ThrowIfCancellationRequested();
            var excerptEntry = CreateExcerptEntry(nextLogLineSequence++, line);
            AddExcerpt(recentExcerpt, excerptEntry);
            if (observation.HasEvidence)
            {
                AddExcerpt(evidenceExcerpt, excerptEntry);
            }
            if (observation.HasCriticalEvidence)
            {
                AddExcerpt(criticalExcerpt, excerptEntry);
            }

            progress?.Report(line);
            cancellationToken.ThrowIfCancellationRequested();
            completionEvidenceObserved |= observation.RunCompleted;
            internalErrorObserved |= observation.InternalError;
            blockingFailureObserved |= observation.BlockingFailure;
            AddInternalErrorDetail(observation.InternalErrorDetail);
            AddWorkItem(startedWorkItems, observation.StartedWorkItemId);
            AddWorkItem(succeededWorkItems, observation.SucceededWorkItemId);
            AddWorkItem(failedWorkItems, observation.FailedWorkItemId);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var scan = ReadNewLines(
                source,
                offsets,
                carries,
                decodeStates,
                fileStates,
                unreadableExistingFiles,
                pendingRotatedCarryBackups,
                cancellationToken,
                ProcessLine);
            cancellationToken.ThrowIfCancellationRequested();
            logReadFailed = scan.ReadFailed;
            if (scan.BytesRead > 0)
            {
                lastActivityTimestamp = Stopwatch.GetTimestamp();
                lastActivityInitialElapsed = TimeSpan.Zero;
            }

            if (blockingFailureObserved)
            {
                return new RunResult(
                    RunState.Failed,
                    "日志报告无法继续的运行失败。",
                    getExitCode(),
                    CreateExcerpt());
            }

            if (hasExited())
            {
                var finalScan = ReadNewLines(
                    source,
                    offsets,
                    carries,
                    decodeStates,
                    fileStates,
                    unreadableExistingFiles,
                    pendingRotatedCarryBackups,
                    cancellationToken,
                    ProcessLine,
                    flushCarries: true);
                cancellationToken.ThrowIfCancellationRequested();
                logReadFailed = finalScan.ReadFailed;

                if (blockingFailureObserved)
                {
                    return new RunResult(
                        RunState.Failed,
                        "进程退出前报告无法继续的运行失败。",
                        getExitCode(),
                        CreateExcerpt());
                }

                var exitCode = getExitCode();
                if (exitCode != 0)
                {
                    return new RunResult(
                        RunState.Failed,
                        exitCode is null
                            ? "程序已经退出，但无法确认正常退出。"
                            : $"程序异常退出（退出码 {exitCode}）。",
                        exitCode,
                        CreateExcerpt());
                }

                if (completionEvidenceObserved || AllStartedWorkItemsHaveTerminalState())
                {
                    return CreateCompletedResult(exitCode, CompletionMessage());
                }

                return new RunResult(
                    RunState.Failed,
                    LogReadFailureOr("程序已经退出，但没有检测到本次任务的完成标记。"),
                    exitCode,
                    CreateExcerpt());
            }

            if (completionEvidenceObserved
                && completionFinalizationPolicy == CompletionFinalizationPolicy.CompleteOnEvidence)
            {
                var exitCode = getExitCode();
                if (exitCode is not null and not 0)
                {
                    return new RunResult(
                        RunState.Failed,
                        $"程序异常退出（退出码 {exitCode}）。",
                        exitCode,
                        CreateExcerpt());
                }

                return CreateCompletedResult(exitCode, CompletionMessage());
            }

            var nowTimestamp = Stopwatch.GetTimestamp();
            var elapsedSinceStart = initialElapsed + Stopwatch.GetElapsedTime(monitorStartTimestamp, nowTimestamp);
            if (elapsedSinceStart >= hardTimeout)
            {
                return new RunResult(RunState.TimedOut, $"运行超过 {hardTimeout.TotalMinutes:0} 分钟。", getExitCode(), CreateExcerpt());
            }

            var elapsedSinceActivity = lastActivityInitialElapsed + Stopwatch.GetElapsedTime(lastActivityTimestamp, nowTimestamp);
            if (elapsedSinceActivity >= noLogTimeout)
            {
                return new RunResult(
                    RunState.TimedOut,
                    LogReadFailureOr($"连续 {noLogTimeout.TotalMinutes:0} 分钟没有新日志。"),
                    getExitCode(),
                    CreateExcerpt());
            }

            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }

        bool AllStartedWorkItemsHaveTerminalState() => startedWorkItems.Count > 0
            && startedWorkItems.All(workItemId =>
                succeededWorkItems.Contains(workItemId) || failedWorkItems.Contains(workItemId));

        string CompletionMessage() =>
            completionFinalizationPolicy == CompletionFinalizationPolicy.RequireProcessExit
                ? "任务已完成，且程序已正常退出。"
                : "任务已完成。";

        string LogReadFailureOr(string fallback) =>
            logReadFailed ? "日志读取失败，无法确认任务状态。" : fallback;

        RunResult CreateCompletedResult(int? exitCode, string successMessage)
        {
            var completedWithErrors = internalErrorObserved || failedWorkItems.Count > 0;
            return new RunResult(
                completedWithErrors ? RunState.CompletedWithErrors : RunState.Succeeded,
                completedWithErrors
                    ? CreateInternalErrorMessage()
                    : successMessage,
                exitCode,
                CreateExcerpt());
        }

        IReadOnlyList<string> CreateExcerpt() =>
            BuildExcerpt(recentExcerpt, evidenceExcerpt, criticalExcerpt);

        void AddInternalErrorDetail(string? detail)
        {
            if (string.IsNullOrWhiteSpace(detail))
            {
                return;
            }

            var compact = detail.Trim();
            if (compact.Length > MaxInternalErrorDetailCharacters)
            {
                compact = string.Concat(
                    compact.AsSpan(0, MaxInternalErrorDetailCharacters - 3),
                    "...");
            }

            if (internalErrorDetailSet.Add(compact)
                && internalErrorDetails.Count < MaxInternalErrorDetails)
            {
                internalErrorDetails.Add(compact);
            }
        }

        string CreateInternalErrorMessage()
        {
            var lines = internalErrorDetails
                .Select(detail => $"• {detail}")
                .ToList();
            var overflowCount = internalErrorDetailSet.Count - internalErrorDetails.Count;
            if (overflowCount > 0)
            {
                lines.Add($"• 另有 {overflowCount} 项执行异常");
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    private static LogReadResult ReadNewLines(
        LogSource source,
        IDictionary<string, long> offsets,
        IDictionary<string, string> carries,
        IDictionary<string, Utf8FileDecodeState> decodeStates,
        IDictionary<string, LogCheckpoint.FileState> fileStates,
        HashSet<string> unreadableExistingFiles,
        IDictionary<string, string> pendingRotatedCarryBackups,
        CancellationToken cancellationToken,
        Action<string> processLine,
        bool flushCarries = false)
    {
        long totalBytes = 0;
        var files = EnumerateLogFiles(source, out var enumerationFailed);
        var readFailed = enumerationFailed;
        var activeFiles = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byteBuffer = new byte[ReadBufferCharacters];
        var characterBuffer = new char[ReadBufferCharacters];

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var stream = OpenLogFile(file);
                if (unreadableExistingFiles.Contains(file))
                {
                    var baselineOffset = stream.Length;
                    var baselineState = CaptureFileState(stream, baselineOffset);
                    offsets[file] = baselineOffset;
                    fileStates[file] = baselineState;
                    unreadableExistingFiles.Remove(file);
                    continue;
                }

                var inheritedCarry = string.Empty;
                Utf8FileDecodeState? inheritedDecodeState = null;
                LogCheckpoint.FileState? inheritedFileState = null;
                var inheritedFromRotatedSource = false;
                string? rotatedSourcePath = null;
                string? previousCarryBackupPath = null;
                string? consumedCarryBackupPath = null;
                long offset;
                if (source.FollowRotatedFiles
                    && !offsets.ContainsKey(file)
                    && TryGetRotatedSourcePath(file, out var candidateRotatedSourcePath))
                {
                    if (unreadableExistingFiles.Contains(candidateRotatedSourcePath))
                    {
                        var baselineOffset = stream.Length;
                        var baselineState = CaptureFileState(stream, baselineOffset);
                        offsets[file] = baselineOffset;
                        fileStates[file] = baselineState;
                        continue;
                    }

                    if (offsets.TryGetValue(candidateRotatedSourcePath, out var sourceOffset))
                    {
                        fileStates.TryGetValue(candidateRotatedSourcePath, out var sourceFileState);
                        if (sourceFileState is not null && stream.Length >= sourceOffset
                            && IsContinuous(stream, sourceOffset, sourceFileState, compareIdentity: false))
                        {
                            inheritedFromRotatedSource = true;
                            rotatedSourcePath = candidateRotatedSourcePath;
                            offset = sourceOffset;
                            inheritedFileState = sourceFileState;
                            if (pendingRotatedCarryBackups.TryGetValue(candidateRotatedSourcePath, out var priorBackup))
                            {
                                previousCarryBackupPath = priorBackup;
                                if (carries.TryGetValue(priorBackup, out var priorCarry))
                                {
                                    inheritedCarry = priorCarry;
                                }
                                if (decodeStates.TryGetValue(priorBackup, out var priorDecodeState))
                                {
                                    inheritedDecodeState = priorDecodeState;
                                }
                            }
                            else
                            {
                                if (carries.TryGetValue(candidateRotatedSourcePath, out var sourceCarry))
                                {
                                    inheritedCarry = sourceCarry;
                                }
                                if (decodeStates.TryGetValue(candidateRotatedSourcePath, out var sourceDecodeState))
                                {
                                    inheritedDecodeState = sourceDecodeState;
                                }
                            }
                        }
                        else
                        {
                            // A non-continuous backup cannot be proven free of pre-launch evidence,
                            // and must neither import pre-launch lines nor reset the active log cursor.
                            var baselineOffset = stream.Length;
                            var baselineState = CaptureFileState(stream, baselineOffset);
                            offsets[file] = baselineOffset;
                            fileStates[file] = baselineState;
                            continue;
                        }
                    }
                    else
                    {
                        offset = 0;
                    }
                }
                else
                {
                    offset = offsets.TryGetValue(file, out var knownOffset) ? knownOffset : 0;
                    fileStates.TryGetValue(file, out inheritedFileState);
                    if (inheritedFileState is null && stream.Length < offset)
                    {
                        // A length-only checkpoint cannot prove continuity across a truncation.
                        var baselineOffset = stream.Length;
                        var baselineState = CaptureFileState(stream, baselineOffset);
                        offsets[file] = baselineOffset;
                        fileStates[file] = baselineState;
                        continue;
                    }

                    if (stream.Length < offset
                        || !IsContinuous(stream, offset, inheritedFileState, compareIdentity: true))
                    {
                        // Active file was truncated or replaced; leave any pending rotated carry
                        // with the backup file and start fresh from byte 0.
                        pendingRotatedCarryBackups.Remove(file);
                        offset = 0;
                        inheritedCarry = string.Empty;
                        inheritedDecodeState = null;
                        carries.Remove(file);
                        decodeStates.Remove(file);
                        fileStates.Remove(file);
                    }
                    else if (pendingRotatedCarryBackups.TryGetValue(file, out var sourceBackupPath))
                    {
                        // Active file has not been truncated after a continuous copy-backup:
                        // hand over the backup's partial line / UTF-8 decoder state so subsequent
                        // writes to the active file complete without losing or duplicating prefixes.
                        consumedCarryBackupPath = sourceBackupPath;
                        if (carries.TryGetValue(sourceBackupPath, out var backupCarry))
                        {
                            inheritedCarry = backupCarry;
                        }
                        if (decodeStates.TryGetValue(sourceBackupPath, out var backupDecodeState))
                        {
                            inheritedDecodeState = backupDecodeState;
                        }
                    }
                    else
                    {
                        if (carries.TryGetValue(file, out var carry))
                        {
                            inheritedCarry = carry;
                        }
                        if (decodeStates.TryGetValue(file, out var knownDecodeState))
                        {
                            inheritedDecodeState = knownDecodeState;
                        }
                    }
                }

                var decodeState = inheritedDecodeState
                    ?? new Utf8FileDecodeState(stripLeadingBom: offset == 0);
                stream.Seek(offset, SeekOrigin.Begin);
                var builder = new StringBuilder(inheritedCarry);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytesRead = stream.Read(byteBuffer, 0, byteBuffer.Length);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    var bytesConsumed = 0;
                    while (bytesConsumed < bytesRead)
                    {
                        decodeState.Decoder.Convert(
                            byteBuffer,
                            bytesConsumed,
                            bytesRead - bytesConsumed,
                            characterBuffer,
                            0,
                            characterBuffer.Length,
                            flush: false,
                            out var bytesUsed,
                            out var charactersUsed,
                            out _);
                        bytesConsumed += bytesUsed;
                        AppendDecodedCharacters(
                            characterBuffer,
                            charactersUsed,
                            decodeState,
                            builder,
                            processLine);
                    }
                }

                var newOffset = stream.Position;
                if (consumedCarryBackupPath is not null && newOffset == offset && !flushCarries)
                {
                    continue;
                }

                var newFileState = CaptureFileState(stream, newOffset);
                offsets[file] = newOffset;
                fileStates[file] = newFileState;
                decodeStates[file] = decodeState;
                carries[file] = builder.ToString();
                totalBytes += Math.Max(0, newOffset - offset);

                if (consumedCarryBackupPath is not null)
                {
                    pendingRotatedCarryBackups.Remove(file);
                    carries[consumedCarryBackupPath] = string.Empty;
                    decodeStates.Remove(consumedCarryBackupPath);
                }

                if (inheritedFromRotatedSource && rotatedSourcePath is not null)
                {
                    if (previousCarryBackupPath is not null)
                    {
                        carries[previousCarryBackupPath] = string.Empty;
                        decodeStates.Remove(previousCarryBackupPath);
                    }

                    // Advance the active log cursor to the backup's consumed end while keeping its file identity.
                    // If the active file has not been truncated yet, it stays continuous and takes over any
                    // partial line / UTF-8 decoder state on its next check; once truncated or replaced, it resets to 0.
                    offsets[rotatedSourcePath] = newOffset;
                    fileStates[rotatedSourcePath] = new LogCheckpoint.FileState(
                        newOffset,
                        inheritedFileState?.Identity,
                        newFileState.ContinuityWindow);
                    carries.Remove(rotatedSourcePath);
                    decodeStates.Remove(rotatedSourcePath);
                    pendingRotatedCarryBackups[rotatedSourcePath] = file;
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // Tool-side cleanup may remove a file after enumeration.
            }
            catch (IOException)
            {
                readFailed = true;
            }
            catch (UnauthorizedAccessException)
            {
                readFailed = true;
            }
        }

        // Flush after scanning all files so the active file can first complete a backup's tail.
        foreach (var file in carries.Keys.Where(file => flushCarries
                     || (!source.FollowRotatedFiles && !enumerationFailed && !activeFiles.Contains(file))).ToArray())
        {
            var builder = new StringBuilder(carries[file]);
            if (decodeStates.TryGetValue(file, out var decodeState))
            {
                decodeState.Decoder.Convert(
                    Array.Empty<byte>(), 0, 0, characterBuffer, 0, characterBuffer.Length,
                    flush: true, out _, out var charactersUsed, out _);
                AppendDecodedCharacters(characterBuffer, charactersUsed, decodeState, builder, processLine);
            }
            EmitLine(builder, processLine, retainOverlap: false);
            carries[file] = string.Empty;
        }

        if (!source.FollowRotatedFiles && !enumerationFailed)
        {
            unreadableExistingFiles.RemoveWhere(file => !activeFiles.Contains(file));
            RemoveMissingFiles(offsets, activeFiles);
            RemoveMissingFiles(carries, activeFiles);
            RemoveMissingFiles(decodeStates, activeFiles);
            RemoveMissingFiles(fileStates, activeFiles);
        }

        return new LogReadResult(totalBytes, readFailed);
    }

    private static FileStream OpenLogFile(string file) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static bool IsContinuous(
        FileStream stream,
        long offset,
        LogCheckpoint.FileState? previousState,
        bool compareIdentity = true)
    {
        if (previousState is null)
        {
            return true;
        }

        // MaaFramework copies its backup before truncating the active file. The copied
        // prefix must still match, but its file identity is expected to be different.
        var identity = compareIdentity ? GetFileIdentity(stream.SafeFileHandle) : null;
        return previousState.Offset == offset
            && (previousState.Identity is null || identity is null || previousState.Identity == identity)
            && previousState.ContinuityWindow.AsSpan().SequenceEqual(ReadContinuityWindow(stream, offset));
    }

    private static LogCheckpoint.FileState CaptureFileState(FileStream stream, long offset) =>
        new(offset, GetFileIdentity(stream.SafeFileHandle), ReadContinuityWindow(stream, offset));

    private static byte[] ReadContinuityWindow(FileStream stream, long offset)
    {
        var count = (int)Math.Min(offset, ContinuityWindowBytes);
        var window = new byte[count];
        var bytesRead = 0;
        while (bytesRead < count)
        {
            var read = RandomAccess.Read(
                stream.SafeFileHandle,
                window.AsSpan(bytesRead),
                offset - count + bytesRead);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            bytesRead += read;
        }
        return window;
    }

    private static LogCheckpoint.FileIdentity? GetFileIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
        {
            return null;
        }

        return new LogCheckpoint.FileIdentity(
            information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow);
    }

    private static void AppendDecodedCharacters(
        char[] characters,
        int count,
        Utf8FileDecodeState decodeState,
        StringBuilder builder,
        Action<string> processLine)
    {
        var start = 0;
        if (decodeState.StripLeadingBom && count > 0)
        {
            decodeState.StripLeadingBom = false;
            if (characters[0] == '\uFEFF')
            {
                start = 1;
            }
        }

        for (var index = start; index < count; index++)
        {
            var character = characters[index];
            if (character == '\n')
            {
                EmitLine(builder, processLine, retainOverlap: false);
            }
            else
            {
                builder.Append(character);
                if (builder.Length >= MaxBufferedLineCharacters)
                {
                    EmitLine(builder, processLine, retainOverlap: true);
                }
            }
        }
    }

    private static void EmitLine(StringBuilder builder, Action<string> processLine, bool retainOverlap)
    {
        var length = builder.Length;
        if (!retainOverlap && length > 0 && builder[length - 1] == '\r')
        {
            length--;
        }

        if (length > 0)
        {
            var line = builder.ToString(0, length);
            if (!string.IsNullOrWhiteSpace(line))
            {
                processLine(line);
            }
        }

        if (retainOverlap)
        {
            var overlapStart = Math.Max(0, builder.Length - LongLineOverlapCharacters);
            var overlap = builder.ToString(overlapStart, builder.Length - overlapStart);
            builder.Clear();
            builder.Append(overlap);
        }
        else
        {
            builder.Clear();
        }
    }

    private static void RemoveMissingFiles<T>(IDictionary<string, T> values, ISet<string> activeFiles)
    {
        foreach (var file in values.Keys.Where(file => !activeFiles.Contains(file)).ToArray())
        {
            values.Remove(file);
        }
    }

    private static string[] EnumerateLogFiles(LogSource source, out bool readFailed)
    {
        readFailed = false;
        try
        {
            return Directory.EnumerateFiles(
                    source.DirectoryPath,
                    source.SearchPattern,
                    source.IncludeSubdirectories ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => source.FollowRotatedFiles && IsRotatedFile(path) ? 0 : 1)
                .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            // A tool may create its log directory on startup or remove it on exit.
            return Array.Empty<string>();
        }
        catch (IOException)
        {
            readFailed = true;
            return Array.Empty<string>();
        }
        catch (UnauthorizedAccessException)
        {
            readFailed = true;
            return Array.Empty<string>();
        }
    }

    private static bool IsRotatedFile(string path) =>
        Path.GetFileName(path).Contains(".bak.", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetRotatedSourcePath(string path, out string sourcePath)
    {
        var fileName = Path.GetFileName(path);
        var backupMarkerIndex = fileName.IndexOf(".bak.", StringComparison.OrdinalIgnoreCase);
        if (backupMarkerIndex <= 0)
        {
            sourcePath = string.Empty;
            return false;
        }

        var extension = Path.GetExtension(fileName);
        var sourceFileName = fileName[..backupMarkerIndex] + extension;
        sourcePath = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, sourceFileName);
        return true;
    }

    private static void AddWorkItem(ISet<string> workItems, string? workItemId)
    {
        if (!string.IsNullOrWhiteSpace(workItemId))
        {
            workItems.Add(workItemId);
        }
    }

    private static LogExcerptEntry CreateExcerptEntry(long sequence, string line)
    {
        var compact = line.Length <= 600 ? line : string.Concat(line.AsSpan(0, 597), "...");
        return new LogExcerptEntry(sequence, compact);
    }

    private static void AddExcerpt(Queue<LogExcerptEntry> excerpt, LogExcerptEntry entry)
    {
        excerpt.Enqueue(entry);
        while (excerpt.Count > MaxExcerptLines)
        {
            excerpt.Dequeue();
        }
    }

    private static IReadOnlyList<string> BuildExcerpt(
        Queue<LogExcerptEntry> recentExcerpt,
        Queue<LogExcerptEntry> evidenceExcerpt,
        Queue<LogExcerptEntry> criticalExcerpt)
    {
        var selected = new Dictionary<long, LogExcerptEntry>();
        AddNewest(criticalExcerpt);
        AddNewest(evidenceExcerpt);
        AddNewest(recentExcerpt);
        return selected.Values
            .OrderBy(entry => entry.Sequence)
            .Select(entry => entry.Text)
            .ToArray();

        void AddNewest(IEnumerable<LogExcerptEntry> source)
        {
            foreach (var entry in source.Reverse())
            {
                if (selected.Count >= MaxExcerptLines)
                {
                    return;
                }

                selected.TryAdd(entry.Sequence, entry);
            }
        }
    }

    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    private sealed record LogExcerptEntry(long Sequence, string Text);

    private sealed record LogReadResult(long BytesRead, bool ReadFailed);

    private sealed class Utf8FileDecodeState(bool stripLeadingBom)
    {
        public Decoder Decoder { get; } = new UTF8Encoding(false, false).GetDecoder();

        public bool StripLeadingBom { get; set; } = stripLeadingBom;
    }
}
