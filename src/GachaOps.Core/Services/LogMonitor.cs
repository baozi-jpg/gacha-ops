using System.Buffers;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using GachaOps.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace GachaOps.Core.Services;

public sealed class LogMonitor
{
    private const int ReadBufferSize = 64 * 1024;
    private const int MaxBufferedLineCharacters = 64 * 1024;
    private const int LongLineOverlapCharacters = 512;
    private const int MaxExcerptLines = 20;
    private const int MaxInternalErrorDetails = 8;
    private const int MaxInternalErrorDetailCharacters = 240;
    private const int ContinuityWindowBytes = 64;
    private static readonly TimeSpan OpenWriterProbeInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan VerificationInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MissingFileFlushGrace = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(750);
    private readonly TimeSpan _pollInterval;

    public LogMonitor(TimeSpan? pollInterval = null)
    {
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    public LogCheckpoint Capture(LogSource source)
    {
        var offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var fileStates = new Dictionary<string, LogCheckpoint.FileState>(StringComparer.OrdinalIgnoreCase);
        var files = new List<LogFile>();
        EnumerateLogFiles(source, files, out var readFailed);
        if (readFailed)
        {
            throw new IOException($"无法读取日志目录，已取消启动。请检查目录权限或占用情况：{source.DirectoryPath}");
        }

        foreach (var file in files)
        {
            try
            {
                using var stream = OpenLogFile(file.Path);
                var offset = stream.Length;
                var fileState = CaptureFileState(stream, offset);
                offsets[file.Path] = offset;
                fileStates[file.Path] = fileState;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // The file disappeared while the snapshot was taken; do not record a stale offset.
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the baseline of an existing unreadable/locked file so later scans
                // never re-read pre-launch log evidence from byte 0.
                offsets[file.Path] = file.Metadata.Length;
            }
        }

        return new LogCheckpoint(offsets)
        {
            FileStates = fileStates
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
        return await MonitorSessionAsync(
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
            completionFinalizationPolicy,
            process).ConfigureAwait(false);
    }

    public Task<RunResult> MonitorCoreAsync(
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
        CompletionFinalizationPolicy completionFinalizationPolicy = CompletionFinalizationPolicy.CompleteOnEvidence) =>
        MonitorSessionAsync(hasExited, getExitCode, startedAt, source, checkpoint, observeLine, noLogTimeout,
            hardTimeout, progress, cancellationToken, completionFinalizationPolicy, process: null);

    private async Task<RunResult> MonitorSessionAsync(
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
        CompletionFinalizationPolicy completionFinalizationPolicy,
        Process? process)
    {
        using var files = new LogScanState(source, checkpoint);
        using var wakeup = new LogWakeup(source, process);
        var recentExcerpt = new Queue<LogExcerptEntry>();
        var evidenceExcerpt = new Queue<LogExcerptEntry>();
        var criticalExcerpt = new Queue<LogExcerptEntry>();
        if (progress is RunProgress runProgress)
            runProgress.UseMonitorExcerpt(() => recentExcerpt.Select(static entry => entry.Text).ToArray());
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
        var lastVerification = monitorStartTimestamp;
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

        Action<string> processLine = ProcessLine;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var scanTimestamp = Stopwatch.GetTimestamp();
            var firstScan = files.Generation == 0;
            var verificationDue = files.Generation == 1
                || Stopwatch.GetElapsedTime(lastVerification, scanTimestamp) >= VerificationInterval;
            var forceVerification = firstScan || wakeup.PrepareScan(verificationDue);
            if (forceVerification) lastVerification = scanTimestamp;

            var scan = ReadNewLines(source, files, wakeup, forceVerification, cancellationToken, processLine);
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
                var finalScan = ReadNewLines(source, files, wakeup, forceVerification: true, cancellationToken,
                    processLine, flushCarries: true);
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

            // Arm after the first scan and verify on the first wake to cover writes before arming.
            if (firstScan) wakeup.EnsureArmed();
            var probeOpenWriter = files.SingleFile is not null && files.Files.Count != 0;
            var waitInterval = (firstScan || probeOpenWriter || scan.HasDeferredCheck)
                && _pollInterval > OpenWriterProbeInterval
                ? OpenWriterProbeInterval : _pollInterval;
            await wakeup.WaitAsync(waitInterval, cancellationToken).ConfigureAwait(false);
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
        LogScanState scan,
        LogWakeup wakeup,
        bool forceVerification,
        CancellationToken cancellationToken,
        Action<string> processLine,
        bool flushCarries = false)
    {
        long totalBytes = 0;
        var directoryFound = scan.SingleFile is { } singleFile
            ? StatSingleFile(singleFile, scan.Files, out var enumerationFailed)
            : EnumerateLogFiles(source, scan.Files, out enumerationFailed, scan.GetLogFile);
        if (!directoryFound) wakeup.DirectoryMissing();
        var readFailed = enumerationFailed;
        var hasDeferredCheck = enumerationFailed;
        var cursors = scan.Cursors;
        var carries = scan.Carries;
        var decodeStates = scan.DecodeStates;
        var byteBuffer = scan.ByteBuffer;
        var characterBuffer = scan.CharacterBuffer;
        var generation = ++scan.Generation;

        scan.UpdateFileOrder(source.FollowRotatedFiles ? RotatedFileOrder : FileOrder);
        foreach (var index in scan.FileOrder)
        {
            var entry = scan.Files[index];
            cancellationToken.ThrowIfCancellationRequested();
            var file = entry.Path;
            if (!cursors.TryGetValue(file, out var cursor))
            {
                cursor = new FileCursor(file);
                cursors.Add(file, cursor);
            }
            cursor.SeenInScan = generation;
            cursor.MissingSinceTimestamp = 0;
            if (!forceVerification && !flushCarries && cursor.Metadata == entry.Metadata && !wakeup.Changed(file))
            {
                continue;
            }

            cursor.Metadata = entry.Metadata;
            try
            {
                using var stream = OpenLogFile(file);
                if (cursor.UnreadableAtCapture)
                {
                    SetBaseline(cursor, stream);
                    cursor.UnreadableAtCapture = false;
                    continue;
                }

                string? inheritedCarry = null;
                Utf8FileDecodeState? inheritedDecodeState = null;
                LogCheckpoint.FileState? inheritedFileState = null;
                FileCursor? rotatedSource = null;
                string? rotatedSourcePath = null;
                string? consumedCarryBackupPath = null;
                long offset;
                if (source.FollowRotatedFiles && cursor.Offset is null
                    && TryGetRotatedSourcePath(file, out var candidateRotatedSourcePath)
                    && cursors.TryGetValue(candidateRotatedSourcePath, out var sourceCursor))
                {
                    if (sourceCursor.UnreadableAtCapture && cursor.PendingSourceState is null)
                    {
                        SetBaseline(cursor, stream);
                        continue;
                    }

                    var candidateOffset = cursor.PendingSourceOffset ?? sourceCursor.Offset;
                    var candidateState = cursor.PendingSourceState ?? sourceCursor.State;
                    offset = candidateOffset ?? 0;
                    if (candidateOffset.HasValue)
                    {
                        inheritedFileState = candidateState;
                        var length = stream.Length;
                        if (inheritedFileState is not null && length < offset && !flushCarries)
                        {
                            // A copy may still be in progress. Snapshot the source continuity state and retry shortly.
                            cursor.PendingSourceOffset ??= candidateOffset;
                            cursor.PendingSourceState ??= inheritedFileState;
                            cursor.Metadata = null;
                            hasDeferredCheck = true;
                            continue;
                        }

                        cursor.PendingSourceOffset = null;
                        cursor.PendingSourceState = null;

                        if (inheritedFileState is null || length < offset
                            || !IsContinuous(stream, offset, inheritedFileState, compareIdentity: false))
                        {
                            // Active log may have been replaced while this backup was still being copied/locked.
                            if (sourceCursor.PreviousOffset is { } prevOffset
                                && sourceCursor.PreviousState is { } prevState
                                && length >= prevOffset
                                && IsContinuous(stream, prevOffset, prevState, compareIdentity: false))
                            {
                                offset = prevOffset;
                                inheritedFileState = prevState;
                                rotatedSource = null;
                                rotatedSourcePath = candidateRotatedSourcePath;
                            }
                            else
                            {
                                // A non-continuous backup may contain pre-launch evidence.
                                SetBaseline(cursor, stream);
                                continue;
                            }
                        }
                        else
                        {
                            rotatedSource = ReferenceEquals(sourceCursor.State, inheritedFileState) ? sourceCursor : null;
                            rotatedSourcePath = candidateRotatedSourcePath;
                            var carryPath = sourceCursor.PendingCarryBackupPath ?? candidateRotatedSourcePath;
                            carries.TryGetValue(carryPath, out inheritedCarry);
                            decodeStates.TryGetValue(carryPath, out inheritedDecodeState);
                        }
                    }
                }
                else
                {
                    offset = cursor.Offset ?? 0;
                    inheritedFileState = cursor.State;
                    if (inheritedFileState is null && stream.Length < offset)
                    {
                        // A length-only checkpoint cannot prove continuity across a truncation.
                        SetBaseline(cursor, stream);
                        continue;
                    }

                    if (stream.Length < offset
                        || !IsContinuous(stream, offset, inheritedFileState, compareIdentity: true))
                    {
                        // If a rotated backup grew past the active file's length while the active file
                        // itself is still completely untouched at its pre-backup offset, do not treat
                        // the untouched active file as truncated or re-read its pre-launch prefix.
                        if (cursor.PreBackupOffset is { } preBackupOffset
                            && cursor.PreBackupState is { } preBackupState
                            && stream.Length == preBackupOffset
                            && IsContinuous(stream, preBackupOffset, preBackupState, compareIdentity: true))
                        {
                            continue;
                        }

                        // Preserve pre-replacement continuity state so a backup copied right before replacement can still match.
                        if (source.FollowRotatedFiles && inheritedFileState is not null)
                        {
                            cursor.PreviousOffset = offset;
                            cursor.PreviousState = inheritedFileState;
                        }

                        // Keep any pending rotated carry with its backup and start the active file fresh.
                        cursor.PendingCarryBackupPath = null;
                        cursor.PreBackupOffset = null;
                        cursor.PreBackupState = null;
                        offset = 0;
                        inheritedFileState = null;
                        carries.Remove(file);
                        decodeStates.Remove(file);
                        cursor.State = null;
                    }
                    else
                    {
                        consumedCarryBackupPath = cursor.PendingCarryBackupPath;
                        var carryPath = consumedCarryBackupPath ?? file;
                        carries.TryGetValue(carryPath, out inheritedCarry);
                        decodeStates.TryGetValue(carryPath, out inheritedDecodeState);
                    }
                }

                var newOffset = offset;
                var decodeState = inheritedDecodeState;
                StringBuilder? builder = null;
                if (stream.Length > offset)
                {
                    decodeState ??= new Utf8FileDecodeState(stripLeadingBom: offset == 0);
                    stream.Seek(offset, SeekOrigin.Begin);
                    if (!string.IsNullOrEmpty(inheritedCarry)) builder = new StringBuilder(inheritedCarry);
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var bytesRead = stream.Read(byteBuffer, 0, ReadBufferSize);
                        if (bytesRead == 0) break;

                        var bytesConsumed = 0;
                        while (bytesConsumed < bytesRead)
                        {
                            decodeState.Decoder.Convert(
                                byteBuffer, bytesConsumed, bytesRead - bytesConsumed,
                                characterBuffer, 0, ReadBufferSize, flush: false,
                                out var bytesUsed, out var charactersUsed, out _);
                            bytesConsumed += bytesUsed;
                            AppendDecodedCharacters(characterBuffer, charactersUsed, decodeState, ref builder, processLine);
                        }
                    }
                    newOffset = stream.Position;
                }

                if (consumedCarryBackupPath is not null && newOffset == offset && !flushCarries)
                {
                    continue;
                }

                var newFileState = newOffset == offset && rotatedSource is null && inheritedFileState is not null
                    ? inheritedFileState
                    : CaptureFileState(stream, newOffset);
                cursor.Offset = newOffset;
                cursor.State = newFileState;
                if (decodeState is not null) decodeStates[file] = decodeState;
                carries[file] = builder?.ToString() ?? inheritedCarry ?? string.Empty;
                totalBytes += Math.Max(0, newOffset - offset);

                if (consumedCarryBackupPath is not null)
                {
                    cursor.PendingCarryBackupPath = null;
                    carries[consumedCarryBackupPath] = string.Empty;
                    decodeStates.Remove(consumedCarryBackupPath);
                }

                if (rotatedSource is not null && rotatedSourcePath is not null)
                {
                    if (rotatedSource.PendingCarryBackupPath is { } previousBackup)
                    {
                        carries[previousBackup] = string.Empty;
                        decodeStates.Remove(previousBackup);
                    }

                    // A continuous copy advances the source cursor while keeping the source file's identity.
                    if (newOffset > offset && inheritedFileState is not null)
                    {
                        rotatedSource.PreBackupOffset = offset;
                        rotatedSource.PreBackupState = inheritedFileState;
                    }
                    rotatedSource.Offset = newOffset;
                    rotatedSource.State = new LogCheckpoint.FileState(newOffset, inheritedFileState?.Identity,
                        newFileState.ContinuityWindow);
                    rotatedSource.Metadata = null;
                    carries.Remove(rotatedSourcePath);
                    decodeStates.Remove(rotatedSourcePath);
                    rotatedSource.PendingCarryBackupPath = file;
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // Tool-side cleanup may remove a file after enumeration.
                cursor.Metadata = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                cursor.Metadata = null;
                readFailed = true;
                hasDeferredCheck = true;
            }
        }

        // Flush after scanning all files so the active file can first complete its backup's tail.
        var paths = scan.ScratchPaths;
        var removeMissingFiles = !source.FollowRotatedFiles && !enumerationFailed && cursors.Count != scan.Files.Count;
        if (removeMissingFiles)
        {
            var missingCheckTimestamp = flushCarries ? 0 : Stopwatch.GetTimestamp();
            foreach (var (file, cursor) in cursors)
            {
                if (cursor.SeenInScan == generation) continue;
                if (flushCarries)
                {
                    paths.Add(file);
                }
                else if (cursor.MissingSinceTimestamp == 0)
                {
                    cursor.MissingSinceTimestamp = missingCheckTimestamp;
                }
                else if (Stopwatch.GetElapsedTime(cursor.MissingSinceTimestamp, missingCheckTimestamp) >= MissingFileFlushGrace)
                {
                    paths.Add(file);
                }
            }
        }

        if (flushCarries)
        {
            foreach (var (file, carry) in carries)
            {
                FlushCarry(file, carry);
            }
        }
        else if (paths.Count > 0)
        {
            foreach (var file in paths)
            {
                if (carries.TryGetValue(file, out var carry))
                {
                    FlushCarry(file, carry);
                }
            }
        }

        if (paths.Count > 0)
        {
            foreach (var file in paths)
            {
                cursors.Remove(file);
                carries.Remove(file);
                decodeStates.Remove(file);
            }
            paths.Clear();
        }

        void FlushCarry(string file, string carry)
        {
            decodeStates.TryGetValue(file, out var decodeState);
            if (carry.Length == 0 && decodeState is null) return;
            var builder = carry.Length > 0 ? new StringBuilder(carry) : null;
            if (decodeState is not null)
            {
                decodeState.Decoder.Convert(
                    Array.Empty<byte>(), 0, 0, characterBuffer, 0, ReadBufferSize,
                    flush: true, out _, out var charactersUsed, out _);
                AppendDecodedCharacters(characterBuffer, charactersUsed, decodeState, ref builder, processLine);
            }
            if (builder is not null) EmitLine(builder, processLine, retainOverlap: false);
        }

        return new LogReadResult(totalBytes, readFailed, hasDeferredCheck);
    }

    private static void SetBaseline(FileCursor cursor, FileStream stream)
    {
        var offset = stream.Length;
        cursor.Offset = offset;
        cursor.State = CaptureFileState(stream, offset);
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
        if (previousState.Offset != offset) return false;
        var identity = compareIdentity && previousState.Identity is not null
            ? GetFileIdentity(stream.SafeFileHandle)
            : null;
        if (identity is not null && previousState.Identity != identity) return false;

        Span<byte> window = stackalloc byte[ContinuityWindowBytes];
        window = window[..(int)Math.Min(offset, ContinuityWindowBytes)];
        ReadContinuityWindow(stream, offset, window);
        return previousState.ContinuityWindow.AsSpan().SequenceEqual(window);
    }

    private static LogCheckpoint.FileState CaptureFileState(FileStream stream, long offset)
    {
        var window = new byte[(int)Math.Min(offset, ContinuityWindowBytes)];
        ReadContinuityWindow(stream, offset, window);
        return new LogCheckpoint.FileState(offset, GetFileIdentity(stream.SafeFileHandle), window);
    }

    private static void ReadContinuityWindow(FileStream stream, long offset, Span<byte> window)
    {
        if (window.IsEmpty) return;
        var handle = stream.SafeFileHandle;
        var bytesRead = 0;
        while (bytesRead < window.Length)
        {
            var read = RandomAccess.Read(handle, window[bytesRead..], offset - window.Length + bytesRead);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            bytesRead += read;
        }
    }

    private static LogCheckpoint.FileIdentity? GetFileIdentity(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows() || !GetFileInformationByHandle(handle, out var information))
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
        ref StringBuilder? builder,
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

        var remaining = characters.AsSpan(start, count - start);
        while (!remaining.IsEmpty)
        {
            var separator = remaining.IndexOf('\n');
            var line = separator < 0 ? remaining : remaining[..separator];
            if (separator >= 0 && (builder is null || builder.Length == 0) && line.Length < MaxBufferedLineCharacters)
            {
                if (!line.IsEmpty && line[^1] == '\r') line = line[..^1];
                if (!line.IsWhiteSpace()) processLine(line.ToString());
            }
            else
            {
                builder ??= new StringBuilder();
                var available = MaxBufferedLineCharacters - builder.Length;
                while (line.Length >= available)
                {
                    builder.Append(line[..available]);
                    EmitLine(builder, processLine, retainOverlap: true);
                    line = line[available..];
                    available = MaxBufferedLineCharacters - builder.Length;
                }
                builder.Append(line);
                if (separator >= 0) EmitLine(builder, processLine, retainOverlap: false);
            }

            if (separator < 0) break;
            remaining = remaining[(separator + 1)..];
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

    private static bool EnumerateLogFiles(
        LogSource source,
        List<LogFile> files,
        out bool readFailed,
        FileSystemEnumerable<LogFile>.FindTransform? transform = null)
    {
        files.Clear();
        readFailed = false;
        try
        {
            var pattern = FileSystemName.TranslateWin32Expression(Path.GetFileName(source.SearchPattern));
            var directory = Path.Combine(source.DirectoryPath, Path.GetDirectoryName(source.SearchPattern) ?? string.Empty);
            var paths = new FileSystemEnumerable<LogFile>(directory,
                transform ?? CreateLogFile,
                new EnumerationOptions
                {
                    RecurseSubdirectories = source.IncludeSubdirectories,
                    IgnoreInaccessible = false,
                    AttributesToSkip = 0,
                    BufferSize = ReadBufferSize
                })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
                    && FileSystemName.MatchesWin32Expression(pattern, entry.FileName, OperatingSystem.IsWindows())
            };
            foreach (var file in paths) files.Add(file);
            if (transform is null && files.Count > 1) files.Sort(source.FollowRotatedFiles ? RotatedFileOrder : FileOrder);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            // A tool may create its log directory on startup or remove it on exit.
            files.Clear();
            return false;
        }
        catch (IOException)
        {
            readFailed = true;
        }
        catch (UnauthorizedAccessException)
        {
            readFailed = true;
        }
        files.Clear();
        return true;
    }

    private static LogFile CreateLogFile(ref FileSystemEntry entry) =>
        new(entry.ToSpecifiedFullPath(), ReadFileMetadata(ref entry));

    private static FileMetadata ReadFileMetadata(ref FileSystemEntry entry) =>
        new(entry.Length, entry.LastWriteTimeUtc, entry.CreationTimeUtc);

    private static bool StatSingleFile(FileInfo file, List<LogFile> files, out bool readFailed)
    {
        files.Clear();
        readFailed = false;
        try
        {
            // NTFS can defer directory-entry updates and watcher notifications until an open writer closes.
            // Query the exact path directly when the whole source is one known file.
            file.Refresh();
            var length = file.Length;
            files.Add(new LogFile(file.ToString(), new FileMetadata(length, file.LastWriteTimeUtc, file.CreationTimeUtc)));
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            readFailed = true;
        }
        return true;
    }

    private static readonly Comparison<LogFile> FileOrder = static (left, right) => CompareFiles(left, right, false);
    private static readonly Comparison<LogFile> RotatedFileOrder = static (left, right) => CompareFiles(left, right, true);

    private static int CompareFiles(LogFile left, LogFile right, bool followRotatedFiles)
    {
        var comparison = Path.GetDirectoryName(left.Path.AsSpan())
            .CompareTo(Path.GetDirectoryName(right.Path.AsSpan()), StringComparison.OrdinalIgnoreCase);
        if (comparison != 0) return comparison;

        var leftName = Path.GetFileName(left.Path.AsSpan());
        var rightName = Path.GetFileName(right.Path.AsSpan());
        if (followRotatedFiles)
        {
            comparison = rightName.Contains(".bak.", StringComparison.OrdinalIgnoreCase)
                .CompareTo(leftName.Contains(".bak.", StringComparison.OrdinalIgnoreCase));
            if (comparison != 0) return comparison;
        }
        return leftName.CompareTo(rightName, StringComparison.OrdinalIgnoreCase);
    }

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

    private readonly record struct LogExcerptEntry(long Sequence, string Text);

    internal sealed class RunProgress(Action<string> report) : IProgress<string>
    {
        private readonly object _gate = new();
        private Queue<string>? _fallback;
        private Func<IReadOnlyList<string>>? _monitorExcerpt;

        public void UseMonitorExcerpt(Func<IReadOnlyList<string>> getExcerpt) => _monitorExcerpt = getExcerpt;

        public void Report(string line)
        {
            if (_monitorExcerpt is null)
            {
                lock (_gate)
                {
                    var fallback = _fallback ??= new Queue<string>(MaxExcerptLines);
                    if (fallback.Count == MaxExcerptLines) fallback.Dequeue();
                    fallback.Enqueue(CreateExcerptEntry(0, line).Text);
                }
            }
            report(line);
        }

        public IReadOnlyList<string> GetFallbackExcerpt()
        {
            if (_monitorExcerpt is { } getExcerpt) return getExcerpt();
            lock (_gate) return _fallback?.ToArray() ?? [];
        }
    }

    private readonly record struct LogReadResult(long BytesRead, bool ReadFailed, bool HasDeferredCheck);

    private readonly record struct LogFile(string Path, FileMetadata Metadata);

    private readonly record struct FileMetadata(long Length, DateTimeOffset LastWriteTimeUtc, DateTimeOffset CreationTimeUtc);

    private sealed class FileCursor(string path)
    {
        public string Path { get; } = path;
        public long? Offset { get; set; }
        public LogCheckpoint.FileState? State { get; set; }
        public FileMetadata? Metadata { get; set; }
        public int SeenInScan { get; set; }
        public long MissingSinceTimestamp { get; set; }
        public bool UnreadableAtCapture { get; set; }
        public string? PendingCarryBackupPath { get; set; }
        public long? PendingSourceOffset { get; set; }
        public LogCheckpoint.FileState? PendingSourceState { get; set; }
        public long? PreviousOffset { get; set; }
        public LogCheckpoint.FileState? PreviousState { get; set; }
        public long? PreBackupOffset { get; set; }
        public LogCheckpoint.FileState? PreBackupState { get; set; }
    }

    private sealed class LogScanState : IDisposable
    {
        private readonly List<string> _previousPaths = [];
        private readonly bool _fullyQualified;

        public LogScanState(LogSource source, LogCheckpoint checkpoint)
        {
            _fullyQualified = Path.IsPathFullyQualified(source.DirectoryPath);
            GetLogFile = ResolveLogFile;
            if (OperatingSystem.IsWindows() && source.GetSingleFilePath() is { } path)
                SingleFile = new FileInfo(path);
            foreach (var (file, offset) in checkpoint.Offsets)
            {
                checkpoint.FileStates.TryGetValue(file, out var state);
                Cursors.Add(file, new FileCursor(file) { Offset = offset, State = state });
            }
            foreach (var file in checkpoint.UnreadableExistingFiles)
            {
                if (Cursors.TryGetValue(file, out var cursor)) cursor.UnreadableAtCapture = true;
                else Cursors.Add(file, new FileCursor(file) { UnreadableAtCapture = true });
            }
        }

        public Dictionary<string, FileCursor> Cursors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public FileInfo? SingleFile { get; }
        public FileSystemEnumerable<LogFile>.FindTransform GetLogFile { get; }
        public Dictionary<string, string> Carries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Utf8FileDecodeState> DecodeStates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<LogFile> Files { get; } = [];
        public List<int> FileOrder { get; } = [];
        public List<string> ScratchPaths { get; } = [];
        public byte[] ByteBuffer { get; } = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        public char[] CharacterBuffer { get; } = ArrayPool<char>.Shared.Rent(ReadBufferSize);
        public int Generation { get; set; }

        private LogFile ResolveLogFile(ref FileSystemEntry entry)
        {
            if (_fullyQualified)
            {
                Span<char> path = stackalloc char[512];
                if (Path.TryJoin(entry.Directory, entry.FileName, path, out var length)
                    && Cursors.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(path[..length], out var cursor))
                {
                    return new LogFile(cursor.Path, ReadFileMetadata(ref entry));
                }
            }
            return CreateLogFile(ref entry);
        }

        public void UpdateFileOrder(Comparison<LogFile> compare)
        {
            if (_previousPaths.Count == Files.Count)
            {
                var index = 0;
                while (index < Files.Count && ReferenceEquals(_previousPaths[index], Files[index].Path)) index++;
                if (index == Files.Count) return;
            }

            _previousPaths.Clear();
            FileOrder.Clear();
            for (var index = 0; index < Files.Count; index++)
            {
                _previousPaths.Add(Files[index].Path);
                FileOrder.Add(index);
            }
            if (FileOrder.Count > 1)
            {
                FileOrder.Sort((left, right) =>
                {
                    var order = compare(Files[left], Files[right]);
                    return order != 0 ? order : left.CompareTo(right);
                });
            }
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(ByteBuffer);
            ArrayPool<char>.Shared.Return(CharacterBuffer);
        }
    }

    private sealed class LogWakeup : IDisposable
    {
        private readonly LogSource _source;
        private readonly Process? _process;
        private readonly object _gate = new();
        private readonly SemaphoreSlim _signal = new(0, 1);
        private HashSet<string> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _changes = new(StringComparer.OrdinalIgnoreCase);
        private FileSystemWatcher? _watcher;
        private DateTime _directoryCreationUtc;
        private bool _forceVerification;
        private bool _restartWatcher;
        private bool _disposed;

        public LogWakeup(LogSource source, Process? process)
        {
            _source = source;
            _process = process;
            if (process is null) return;
            process.Exited += ProcessExited;
            try { process.EnableRaisingEvents = true; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The polling loop still handles processes without an exit notification.
            }
        }

        public bool PrepareScan(bool verificationDue)
        {
            bool restart;
            bool verify;
            lock (_gate)
            {
                _changes.Clear();
                (_changes, _pendingChanges) = (_pendingChanges, _changes);
                restart = _restartWatcher;
                verify = _forceVerification;
                _restartWatcher = false;
                _forceVerification = false;
            }

            if (restart || (_watcher is not null
                && Directory.GetCreationTimeUtc(_source.DirectoryPath) != _directoryCreationUtc))
            {
                DirectoryMissing();
            }

            return EnsureArmed() || verify || verificationDue || _watcher is null;
        }

        public bool EnsureArmed()
        {
            if (_watcher is not null || !Directory.Exists(_source.DirectoryPath)) return false;

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(_source.DirectoryPath);
                watcher.IncludeSubdirectories = _source.IncludeSubdirectories;
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime;
                watcher.InternalBufferSize = 65536;
                watcher.Changed += FileChanged;
                watcher.Created += TopologyChanged;
                watcher.Renamed += TopologyChanged;
                watcher.Error += WatcherError;
                _directoryCreationUtc = Directory.GetCreationTimeUtc(_source.DirectoryPath);
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            {
                watcher?.Dispose();
                return false;
            }
        }

        public bool Changed(string path) => _changes.Count > 0 && _changes.Contains(Path.GetFullPath(path));

        public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            _signal.WaitAsync(timeout, cancellationToken);

        public void DirectoryMissing()
        {
            _watcher?.Dispose();
            _watcher = null;
        }

        private void FileChanged(object sender, FileSystemEventArgs args)
        {
            if (MatchesLogPattern(args.Name)) Signal(args.FullPath);
        }

        private void TopologyChanged(object sender, FileSystemEventArgs args)
        {
            if (MatchesLogPattern(args.Name))
            {
                Signal(args.FullPath);
            }
            else if (_source.IncludeSubdirectories && Directory.Exists(args.FullPath))
            {
                Signal(verify: true);
            }
        }

        private bool MatchesLogPattern(string? relativeName)
        {
            if (string.IsNullOrEmpty(relativeName)) return true;
            var fileName = Path.GetFileName(relativeName.AsSpan());
            return FileSystemName.MatchesSimpleExpression(
                _source.SearchPattern, fileName, ignoreCase: OperatingSystem.IsWindows());
        }
        private void WatcherError(object sender, ErrorEventArgs args) => Signal(verify: true, restart: true);
        private void ProcessExited(object? sender, EventArgs args) => Signal();

        private void Signal(string? path = null, bool verify = false, bool restart = false)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _forceVerification |= verify;
                _restartWatcher |= restart;
                if (path is not null && !_forceVerification)
                {
                    _pendingChanges.Add(path);
                    _forceVerification = _pendingChanges.Count >= 256;
                }
                if (_signal.CurrentCount == 0) _signal.Release();
            }
        }

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            if (_process is not null) _process.Exited -= ProcessExited;
            DirectoryMissing();
            _signal.Dispose();
        }
    }

    private sealed class Utf8FileDecodeState(bool stripLeadingBom)
    {
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();

        public bool StripLeadingBom { get; set; } = stripLeadingBom;
    }
}
