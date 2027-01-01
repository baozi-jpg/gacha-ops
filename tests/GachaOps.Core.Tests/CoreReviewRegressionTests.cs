using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GachaOps.Core.Abstractions;
using GachaOps.Core.Adapters;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

internal static class CoreReviewRegressionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static async Task HistoryStoreInvalidatesAndRepairsAcrossStoresAsync()
    {
        using var area = TestArea.Create();
        var now = new DateTimeOffset(2026, 8, 29, 4, 0, 0, TimeSpan.Zero);
        var clock = new HistoryTestClock(now);
        var first = new HistoryStore(area.Root, clock);
        var second = new HistoryStore(area.Root, clock);
        var old = CreateRecord("old", now.AddDays(-7));
        var recent = CreateRecord("recent", now.AddMinutes(-2));
        var tail = CreateRecord("tail", now.AddMinutes(-1));

        await first.AppendAsync(old);
        Check((await first.ReadLatestAsync(1)).Single().Id == old.Id, "保留边界上的历史记录应可读。");
        await second.AppendAsync(recent);
        Check((await first.ReadLatestAsync(1)).Single().Id == recent.Id, "另一实例追加后应立即更新缓存。");

        var tailJson = JsonSerializer.Serialize(tail, GachaOpsJsonContext.Default.RunRecord);
        await File.AppendAllTextAsync(second.HistoryPath, "{broken" + Environment.NewLine + tailJson);
        var repaired = await second.ReadAllAsync();
        Check(repaired.Select(record => record.Id).SequenceEqual([tail.Id, recent.Id, old.Id]),
            "应清理损坏行并保留末尾无换行的有效记录。");
        Check((await first.ReadLatestAsync(1)).Single().Id == tail.Id, "另一实例重写后应立即更新缓存。");

        clock.UtcNow = now.AddTicks(1);
        var retained = await first.ReadAllAsync();
        Check(retained.Select(record => record.Id).SequenceEqual([tail.Id, recent.Id]), "已缓存的历史也应按七天保留期过期。");
        var persisted = await File.ReadAllTextAsync(first.HistoryPath);
        Check(persisted.EndsWith(Environment.NewLine, StringComparison.Ordinal)
            && !persisted.Contains("{broken", StringComparison.Ordinal)
            && File.ReadLines(first.HistoryPath).Count() == 2, "修复后的 JSONL 应只保留有效记录及完整换行。");

        static RunRecord CreateRecord(string message, DateTimeOffset endedAt) => new()
        {
            ToolId = ToolId.Maa, ToolName = "MAA", State = RunState.Succeeded, Message = message,
            StartedAt = endedAt.AddMinutes(-1), EndedAt = endedAt
        };
    }

    private sealed class HistoryTestClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    public static async Task LogMonitorWakesForRotationAndScansAtExitAsync()
    {
        using var area = TestArea.Create();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var active = area.File("maafw.log");
        var backup = area.File("maafw.bak.2026.12.03-09.00.00.000.log");
        var replacement = area.File("replacement.tmp");
        File.WriteAllText(active, "STALE\n");
        var monitor = new LogMonitor(TimeSpan.FromSeconds(30));
        var source = new LogSource(area.Root, "*.log", FollowRotatedFiles: true);
        var checkpoint = monitor.Capture(source);
        var woke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        var exited = false;
        var run = monitor.MonitorCoreAsync(
            () =>
            {
                if (!seen.Contains("REPLACED!!") || !seen.Contains("BACKUP")) return false;
                File.AppendAllText(active, "FINAL");
                return exited = true;
            },
            () => exited ? 0 : null,
            DateTimeOffset.Now, source, checkpoint, line => new LogObservation(RunCompleted: line == "FINAL"),
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20),
            new CallbackProgress<string>(line =>
            {
                seen.Add(line);
                if (line == "WAKE") woke.TrySetResult();
            }), stop.Token, CompletionFinalizationPolicy.RequireProcessExit);
        try
        {
            await File.AppendAllTextAsync(active, "WAKE\n", stop.Token);
            await woke.Task.WaitAsync(TestTimeout);
            File.Copy(active, backup);
            File.AppendAllText(backup, "BACKUP\n");
            File.WriteAllText(replacement, "REPLACED!!\n");
            Check(new FileInfo(active).Length == new FileInfo(replacement).Length, "替换文件必须与活动日志等长。");
            File.Move(replacement, active, overwrite: true);

            var result = await run.WaitAsync(TestTimeout);
            Check(result.State == RunState.Succeeded && result.ExitCode == 0
                && seen.Count == 4 && !seen.Contains("STALE") && seen[^1] == "FINAL",
                "应处理唤醒、轮换尾行、等长替换，并在进程退出时读取无换行的完成标记。");
        }
        finally
        {
            await stop.CancelAsync();
            try { await run; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    public static Task ToolConfigCachesObserveFileAndDirectoryChangesAsync()
    {
        using var area = TestArea.Create();
        var executable = area.File("MAA.exe");
        var config = area.File("config/gui.new.json");
        Directory.CreateDirectory(area.File("config"));
        const string original = """{"Configurations":{"Daily":{"Gui":{"StartUpSettings":{"RunDirectly":true},"PostActions":"ExitSelf"}}}}""";
        File.WriteAllText(config, original);
        var stamp = File.GetLastWriteTimeUtc(config);
        var adapter = new MaaAdapter();
        var finalize = typeof(MaaAdapter).GetMethod("GetCompletionFinalizationPolicy", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AppSettings, CompletionFinalizationPolicy>>(adapter);
        var settings = new AppSettings { MaaPath = executable, MaaProfile = "Daily" };
        Check(ToolDiscoveryService.DiscoverMaaProfiles(executable) is DiscoveryOutcome.Success
            && finalize(settings) == CompletionFinalizationPolicy.RequireProcessExit, "发现与完成策略应共享有效配置。");

        File.WriteAllText(config, original.Replace("ExitSelf", "ExitNone", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(config, stamp.AddSeconds(2));
        Check(finalize(settings) == CompletionFinalizationPolicy.CompleteOnEvidence, "等长改写应使缓存失效。");
        File.WriteAllText(config, "!");
        Check(ToolDiscoveryService.DiscoverMaaProfiles(executable) is DiscoveryOutcome.Failure { Error: "MAA 配置文件已损坏。" },
            "损坏配置应保留原有提示。");
        File.WriteAllText(config, original);
        Check(finalize(settings) == CompletionFinalizationPolicy.RequireProcessExit, "修复后的配置应立即重新读取。");

        var groups = area.File("User/ScriptGroup");
        Directory.CreateDirectory(groups);
        var daily = Path.Combine(groups, "Daily.json");
        var weekly = Path.Combine(groups, "Weekly.json");
        File.WriteAllText(daily, "{}");
        var list = ToolDiscoveryService.DiscoverBetterGiProfiles(executable, "ScriptGroups");
        Check(list is DiscoveryOutcome.Success first && first.Candidates.SequenceEqual(["Daily"]), "应发现现有配置组。");
        var directoryStamp = Directory.GetLastWriteTimeUtc(groups);
        File.Move(daily, weekly);
        Directory.SetLastWriteTimeUtc(groups, directoryStamp);
        list = ToolDiscoveryService.DiscoverBetterGiProfiles(executable, "ScriptGroups");
        Check(list is DiscoveryOutcome.Success next && next.Candidates.SequenceEqual(["Weekly"]),
            "目录时间戳相同时也应发现配置组改名。");
        return Task.CompletedTask;
    }

    public static Task MaaEndObserverLoadsTaskLabelsOnlyOnFailureAsync()
    {
        using var area = TestArea.Create();
        var adapter = new MaaEndAdapter();
        var create = typeof(MaaEndAdapter).GetMethod("CreateLogObserver", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<AppSettings, Func<string, LogObservation>>>(adapter);
        var observe = create(new AppSettings { MaaEndPath = area.File("MaaEnd.exe") });
        Check(observe("kind: tasks-completed").RunCompleted, "无任务文件时仍应识别正常完成。");

        Directory.CreateDirectory(area.File("tasks"));
        Directory.CreateDirectory(area.File("locales/interface"));
        File.WriteAllText(area.File("tasks/tasks.json"), """{"task":[{"entry":"Task099","label":"$Task099"}]}""");
        File.WriteAllText(area.File("locales/interface/zh_cn.json"), """{"Task099":"★ 每日任务"}""", Encoding.UTF8);
        var failure = observe("""[Px4321] [msg=Tasker.Task.Failed] [details={"task_id":99,"entry":"Task099"}]""");
        Check(failure.FailedWorkItemId == "Px4321:99" && failure.InternalErrorDetail == "每日任务",
            "首次任务失败应加载当前本地化标签并去除装饰。");
        return Task.CompletedTask;
    }

    public static Task ProcessSnapshotDetectsCurrentProcessAsync()
    {
        using var area = TestArea.Create();
        using var current = Process.GetCurrentProcess();
        var adapter = new MaaAdapter();
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定测试进程路径。");
        var settings = new AppSettings { MaaPath = executable };
        Check(adapter.IsProcessRunning(settings), "适配器应识别当前测试进程。");
        var fixture = area.File(Path.GetFileName(executable));
        File.WriteAllBytes(fixture, []);
        var issues = adapter.Validate(new AppSettings { MaaPath = fixture }).Issues;
        Check(issues.Any(issue => issue.Contains("已经在运行")) && issues.Contains("找不到 MAA 配置文件。"),
            "有效路径应同时报告运行中的同名进程和缺失的配置文件。");
        Check(!ProcessSnapshot.IsAnyProcessNameRunning($"gachaops-missing-{Guid.NewGuid():N}", null),
            "随机生成且未启动的进程名不应被识别为运行中。");
        settings.MaaPath = area.File($"gachaops-missing-{Guid.NewGuid():N}.exe");
        if (!ProcessSnapshot.IsAnyProcessNameRunning(ToolCatalog.Get(ToolId.Maa).Name, null))
        {
            Check(!adapter.IsProcessRunning(settings), "配置名和默认名均不存在时，适配器应返回未运行。");
            Check(adapter.Validate(new AppSettings()).Issues is ["MAA 尚未选择程序位置。"]
                && adapter.Validate(new AppSettings { MaaProfile = string.Empty }).Issues is ["MAA 尚未选择程序位置。"],
                "未选择路径时，无论配置名是否为空都只应报告路径问题。");
            Check(adapter.Validate(settings).Issues is [var missing] && missing.Contains(settings.MaaPath),
                "路径不存在时不应派生配置文件错误。");
        }

        Check(ProcessSnapshot.FindProcessesByPaths([settings.MaaPath, executable]).Any(match => match.Id == current.Id
            && match.StartedAt == new DateTimeOffset(current.StartTime.ToUniversalTime())),
            "同一快照应匹配测试进程的完整路径和启动时间。");
        return Task.CompletedTask;
    }

    public static async Task ScheduledPipeBuffersFramesAndAcknowledgesEachRequestAsync()
    {
        var name = $"gachaops-regression-{Guid.NewGuid():N}";
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var received = new ConcurrentQueue<ScheduledRequest>();
        var errors = new ConcurrentQueue<Exception>();
        var listener = ScheduledInstancePipe.ListenAsync(name, received.Enqueue, stop.Token, errors.Enqueue);
        var now = DateTimeOffset.UtcNow;
        ScheduledRequest[] requests =
        [
            new("08:17", false, now),
            new("09:18", false, now.AddSeconds(1)),
            new("10:19", false, now.AddSeconds(2))
        ];
        try
        {
            using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                       PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await pipe.ConnectAsync(stop.Token);
                var payload = JsonSerializer.SerializeToUtf8Bytes(requests[0], GachaOpsJsonContext.CaseSensitive.ScheduledRequest);
                await pipe.WriteAsync(payload.AsMemory(0, 7), stop.Token);
                await pipe.WriteAsync(payload.AsMemory(7), stop.Token);
                await pipe.WriteAsync("\n"u8.ToArray(), stop.Token);
                var ack = new byte[1];
                Check(await pipe.ReadAsync(ack, stop.Token) == 1 && ack[0] == 1, "分段写入的请求应收到 ACK。");
            }

            foreach (var request in requests.Skip(1))
            {
                Check(await ScheduledInstancePipe.ForwardAsync(name, request, stop.Token), "每个请求都应收到 ACK。");
            }
            Check(received.SequenceEqual(requests) && errors.IsEmpty, "缓冲读取应保留完整请求和顺序。");
        }
        finally
        {
            await stop.CancelAsync();
            await listener;
        }
    }

    public static async Task LogMonitorCopyBeforeTruncateDoesNotRereadOldLogAsync()
    {
        using var area = TestArea.Create();
        var activeLog = area.File("maafw.log");
        var backupLog = area.File("maafw.bak.2026.12.03-09.00.00.000.log");
        var nonContinuousBackup = area.File("maafw.bak.2026.12.03-09.00.01.000.log");
        var probeLog = area.File("z-probe.log");
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(activeLog, "OLD-FAILURE" + Environment.NewLine, utf8NoBom);
        await File.WriteAllTextAsync(probeLog, string.Empty, utf8NoBom);

        var monitor = new LogMonitor(TimeSpan.FromMilliseconds(15));
        var source = new LogSource(area.Root, "*.log", FollowRotatedFiles: true);
        var checkpoint = monitor.Capture(source);

        var seenLines = new ConcurrentQueue<string>();
        var firstScanDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var splitLineObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postTruncateObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = 0;

        // Write a partial line ending mid-UTF-8 character ("完成" = E5 AE 8C E6 88 90; write first 2 bytes E5 AE).
        var fullChineseBytes = utf8NoBom.GetBytes("完成");
        var partialPrefix = utf8NoBom.GetBytes("HALF-").Concat(fullChineseBytes.Take(2)).ToArray();
        var partialSuffix = fullChineseBytes.Skip(2).Concat(utf8NoBom.GetBytes(Environment.NewLine)).ToArray();
        await using (var fs = new FileStream(activeLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            await fs.WriteAsync(partialPrefix);
            await fs.FlushAsync();
        }
        // Copy without truncating activeLog yet: reproduces copy-before-truncate with half-line & split UTF-8 char.
        File.Copy(activeLog, backupLog);
        await File.AppendAllTextAsync(probeLog, "PROBE-1" + Environment.NewLine, utf8NoBom);

        var monitorTask = monitor.MonitorCoreAsync(
            () => Volatile.Read(ref exited) == 1,
            () => Volatile.Read(ref exited) == 1 ? 0 : null,
            DateTimeOffset.Now,
            source,
            checkpoint,
            line => new LogObservation(
                RunCompleted: line == "AFTER-TRUNCATE-DONE",
                BlockingFailure: line == "OLD-FAILURE"),
            TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(5),
            new CallbackProgress<string>(line =>
            {
                seenLines.Enqueue(line);
                if (line == "PROBE-1")
                {
                    firstScanDone.TrySetResult();
                }

                if (line == "HALF-完成")
                {
                    splitLineObserved.TrySetResult();
                }

                if (line == "AFTER-TRUNCATE-DONE")
                {
                    postTruncateObserved.TrySetResult();
                }
            }),
            CancellationToken.None);

        await firstScanDone.Task.WaitAsync(TestTimeout);

        // Complete the partial line + UTF-8 character on the still-untruncated activeLog.
        await using (var fs = new FileStream(activeLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            await fs.WriteAsync(partialSuffix);
            await fs.FlushAsync();
        }
        await splitLineObserved.Task.WaitAsync(TestTimeout);

        // Introduce a non-continuous backup containing a pre-launch completion marker: must neither
        // import its completion marker nor reset activeLog to byte 0.
        await File.WriteAllTextAsync(nonContinuousBackup, "AFTER-TRUNCATE-DONE" + Environment.NewLine, utf8NoBom);
        await Task.Delay(60);
        Check(!monitorTask.IsCompleted, "非连续备份中的旧完成标记不得导入本轮");

        // Now truncate the active log and write the real post-rotation completion line.
        await File.WriteAllTextAsync(activeLog, "AFTER-TRUNCATE-DONE" + Environment.NewLine, utf8NoBom);
        await postTruncateObserved.Task.WaitAsync(TestTimeout);
        Volatile.Write(ref exited, 1);

        var result = await monitorTask.WaitAsync(TestTimeout);
        Check(result.State == RunState.Succeeded, $"复制后未截断窗口不应重读旧失败，实际：{result.State} / {result.Message}");
        Check(!seenLines.Contains("OLD-FAILURE"), "旧日志内容绝不能在轮换窗口中被从头重读");
        Check(seenLines.Count(line => line == "HALF-完成") == 1,
            "复制备份含半行与 UTF-8 半字符且活动文件未截断补完时应完整且仅输出一次");
    }

    public static async Task LogMonitorKeepsBackupTailAfterIdleScanAsync()
    {
        using var area = TestArea.Create();
        var active = area.File("maafw.log");
        var backup = area.File("maafw.bak.2026.12.03-09.00.00.000.log");
        File.WriteAllBytes(active, "OLD\n"u8.ToArray());
        var monitor = new LogMonitor(TimeSpan.FromMilliseconds(10));
        var source = new LogSource(area.Root, "*.log", FollowRotatedFiles: true);
        var checkpoint = monitor.Capture(source);
        var tail = "完成"u8.ToArray();
        using (var stream = File.Open(active, FileMode.Append))
        {
            stream.Write("TAIL-"u8);
            stream.Write(tail.AsSpan(0, 2));
        }
        File.Copy(active, backup);

        var scans = 0;
        var seen = new List<string>();
        bool HasExited()
        {
            if (++scans != 1) return true;
            // Both files have been scanned, but the active log contained no new bytes.
            File.WriteAllBytes(active, "NEW\n"u8.ToArray());
            using var stream = File.Open(backup, FileMode.Append);
            stream.Write(tail.AsSpan(2));
            return false;
        }

        var result = await monitor.MonitorCoreAsync(HasExited, () => 0, DateTimeOffset.Now, source, checkpoint,
            line => new LogObservation(RunCompleted: line == "TAIL-完成"),
            TestTimeout, TestTimeout, new CallbackProgress<string>(seen.Add), CancellationToken.None);
        Check(result.State == RunState.Succeeded && seen.SequenceEqual(["NEW", "TAIL-完成"]),
            "空扫后截断活动日志，备份仍应保留未换行文本和 UTF-8 解码状态，并且只输出一次");
    }

    public static async Task LogMonitorLockedFileAtCaptureDoesNotRereadOldEvidenceAsync()
    {
        using var area = TestArea.Create();
        var log = area.File("locked.log");
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(log, "OLD-COMPLETED" + Environment.NewLine, utf8NoBom);

        var monitor = new LogMonitor(TimeSpan.FromMilliseconds(15));
        var source = new LogSource(area.Root, "*.log", FollowRotatedFiles: true);
        LogCheckpoint checkpoint;
        await using (new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            checkpoint = monitor.Capture(source);
        }

        await File.WriteAllTextAsync(area.File("locked.bak.2026.12.03-09.00.00.000.log"),
            "UNRELATED-OLD-LINE\nOLD-COMPLETED\n", utf8NoBom);

        // After the lock clears, append only a non-completion line: old marker must not be re-read from byte 0.
        await File.AppendAllTextAsync(log, "CURRENT-PROGRESS" + Environment.NewLine, utf8NoBom);
        var noCompletionResult = await monitor.MonitorCoreAsync(
            () => true,
            () => 0,
            DateTimeOffset.Now,
            source,
            checkpoint,
            line => new LogObservation(RunCompleted: line is "OLD-COMPLETED" or "NEW-COMPLETED"),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            null,
            CancellationToken.None);
        Check(noCompletionResult.State == RunState.Failed,
            $"Capture 时暂时打不开的已存在文件在解锁后不得从零重读旧完成标记，实际：{noCompletionResult.State}");
        Check(noCompletionResult.LogExcerpt is not null
              && !noCompletionResult.LogExcerpt.Any(line => line.Contains("OLD-COMPLETED", StringComparison.Ordinal)),
            "解锁后摘录不得包含启动前旧日志");

        await File.AppendAllTextAsync(log, "NEW-COMPLETED" + Environment.NewLine, utf8NoBom);
        var completedResult = await monitor.MonitorCoreAsync(
            () => true,
            () => 0,
            DateTimeOffset.Now,
            source,
            checkpoint,
            line => new LogObservation(RunCompleted: line is "OLD-COMPLETED" or "NEW-COMPLETED"),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            null,
            CancellationToken.None);
        Check(completedResult.State == RunState.Succeeded, "解锁后新增的本轮完成标记应正常识别");
    }

    public static async Task LogMonitorCompleteOnEvidenceRejectsNonZeroExitAsync()
    {
        using var area = TestArea.Create();
        var log = area.File("runtime.log");
        await File.WriteAllTextAsync(log, string.Empty, Encoding.UTF8);
        var monitor = new LogMonitor(TimeSpan.FromMilliseconds(10));
        var source = new LogSource(area.Root, "*.log");
        var checkpoint = monitor.Capture(source);
        await File.AppendAllTextAsync(log, "DONE" + Environment.NewLine, Encoding.UTF8);

        var result = await monitor.MonitorCoreAsync(
            () => false,
            () => 7,
            DateTimeOffset.Now,
            source,
            checkpoint,
            line => new LogObservation(RunCompleted: line == "DONE"),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(3),
            null,
            CancellationToken.None,
            CompletionFinalizationPolicy.CompleteOnEvidence);

        Check(result.State == RunState.Failed && result.ExitCode == 7,
            $"CompleteOnEvidence 在进程已非零退出时必须判失败，实际：{result.State} / {result.ExitCode}");
    }

    public static async Task QueueCancellationBeforeChannelsRecordsSkippedAsync()
    {
        using var cts = new CancellationTokenSource();
        var queue = new AutomationQueueService();
        var recorded = new ConcurrentQueue<RunRecord>();
        var statuses = new ConcurrentQueue<ToolStatusUpdate>();
        queue.RunRecorded += recorded.Enqueue;
        queue.StatusChanged += update =>
        {
            statuses.Enqueue(update);
            if (update.State == RunState.Queued)
            {
                cts.Cancel();
            }
        };

        var workflowId = Guid.NewGuid();
        var tasks = new[]
        {
            new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 },
            new WorkflowTaskSetting { ToolId = ToolId.Maa, IsEnabled = true, Channel = 2 }
        };
        IAutomationAdapter[] adapters =
        [
            new StubAdapter(ToolId.BetterGi),
            new StubAdapter(ToolId.Maa)
        ];

        var result = await queue.RunAsync(adapters, tasks, new AppSettings(), cts.Token, workflowId);
        Check(result == QueueRunResult.NotAllPlannedTasksCompleted, "启动前取消不得计为全部完成");
        var skippedRecords = recorded.ToArray();
        Check(skippedRecords.Length == 2
              && skippedRecords.All(r => r.State == RunState.Skipped && r.WorkflowRunId == workflowId),
            "通道启动前取消应为全部已排队任务保存 Skipped 记录并保留工作流身份");
        Check(statuses.Count(s => s.State == RunState.Skipped && s.WorkflowRunId == workflowId) == 2,
            "通道启动前取消应发布全部 Skipped 状态更新");
    }

    public static async Task QueueStopAfterCurrentDrainsSkippedPublishBeforeReturnAsync()
    {
        var queue = new AutomationQueueService();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var skippedPublishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSkippedPublish = new ManualResetEventSlim();
        var skippedObservedBeforeReturn = 0;

        void OnRecord(RunRecord record)
        {
            if (record.State == RunState.Skipped)
            {
                skippedPublishEntered.TrySetResult();
                if (!releaseSkippedPublish.Wait(TestTimeout))
                    throw new TimeoutException("等待释放 Skipped 回调超时");
                Interlocked.Increment(ref skippedObservedBeforeReturn);
            }
        }

        queue.RunRecorded += OnRecord;
        var first = new StubAdapter(ToolId.BetterGi)
        {
            MonitorAsyncHandler = async _ =>
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
                return new RunResult(RunState.Succeeded, "ok");
            }
        };
        var second = new StubAdapter(ToolId.Maa);
        var runTask = queue.RunAsync(
            [first, second],
            [
                new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 },
                new WorkflowTaskSetting { ToolId = ToolId.Maa, IsEnabled = true, Channel = 1 }
            ],
            new AppSettings());

        await firstEntered.Task.WaitAsync(TestTimeout);
        var stopTask = Task.Run(queue.StopAfterCurrent);
        await skippedPublishEntered.Task.WaitAsync(TestTimeout);
        releaseFirst.SetResult();
        try
        {
            await Task.Delay(100);
            Check(queue.IsRunning && !runTask.IsCompleted, "Skipped 发布尚未收尾时队列应保持运行状态");
        }
        finally
        {
            releaseSkippedPublish.Set();
        }

        var result = await runTask.WaitAsync(TestTimeout);
        queue.RunRecorded -= OnRecord;
        await stopTask.WaitAsync(TestTimeout);

        Check(result == QueueRunResult.NotAllPlannedTasksCompleted, "停止后续应计为未全部完成");
        Check(Volatile.Read(ref skippedObservedBeforeReturn) == 1,
            "RunAsync 必须等待 StopAfterCurrent 的锁外 Skipped 发布完成后再返回");
    }

    public static async Task WorkflowRunHistoryIsolatesCallbackErrorsAsync()
    {
        using var area = TestArea.Create();
        var history = new HistoryStore(area.Root);
        var crash = new CrashLogStore(area.Root);
        var runHistory = new WorkflowRunHistory(
            history,
            crash,
            onRecordSaved: _ => throw new TaskCanceledException("dispatcher shutting down"));

        var record = new RunRecord
        {
            ToolId = ToolId.BetterGi,
            ToolName = "原神 · BetterGI",
            StartedAt = DateTimeOffset.Now,
            EndedAt = DateTimeOffset.Now,
            State = RunState.Succeeded,
            Message = "ok",
            WorkflowRunId = Guid.NewGuid(),
            TaskExecutionId = Guid.NewGuid(),
            Channel = 1
        };

        runHistory.BeginRun(null);
        runHistory.Record(record);
        Check(await runHistory.WaitForWritesAsync().WaitAsync(TestTimeout),
            "历史已落盘成功时，UI 回调取消不得将持久化误报为失败");
        Check((await history.ReadAllAsync()).Count == 1, "历史记录应真实写入磁盘");

        var unwritableHistory = new HistoryStore(area.File("unwritable"));
        Directory.CreateDirectory(unwritableHistory.HistoryPath);
        var failingHistory = new WorkflowRunHistory(
            unwritableHistory,
            crash,
            onSaveFailed: () => throw new TaskCanceledException("dispatcher shutting down"));
        failingHistory.BeginRun(null);
        failingHistory.Record(record);

        Check(!await failingHistory.WaitForWritesAsync().WaitAsync(TestTimeout),
            "写入失败应返回 false 且不得因 onSaveFailed 取消而抛出未处理异常");
        await failingHistory.WaitForShutdownAsync(Task.CompletedTask).WaitAsync(TestTimeout);
    }

    public static async Task WorkflowRunHistoryPersistsInRecordOrderAsync()
    {
        using var area = TestArea.Create();
        var history = new HistoryStore(area.Root);
        var firstSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new ConcurrentQueue<string>();
        var runHistory = new WorkflowRunHistory(history, new CrashLogStore(area.Root), async record =>
        {
            if (record.Message == "first")
            {
                firstSaved.SetResult();
                await releaseFirst.Task;
            }
            callbacks.Enqueue(record.Message);
        });
        var first = new RunRecord
        {
            ToolId = ToolId.BetterGi, ToolName = "BetterGI", State = RunState.Succeeded,
            Message = "first", StartedAt = DateTimeOffset.Now, EndedAt = DateTimeOffset.Now
        };
        runHistory.BeginRun(null);
        runHistory.Record(first);
        await firstSaved.Task.WaitAsync(TestTimeout);
        runHistory.Record(first with { Id = Guid.NewGuid(), Message = "second" });
        try
        {
            await Task.Delay(100);
            Check((await history.ReadAllAsync()).Count == 1 && callbacks.IsEmpty,
                "上一条记录回调收尾前，下一条不得抢先写入或回调");
        }
        finally
        {
            releaseFirst.SetResult();
        }

        Check(await runHistory.WaitForWritesAsync().WaitAsync(TestTimeout)
            && callbacks.SequenceEqual(["first", "second"]),
            "保存和回调应按照 Record 的先后顺序完成");
    }

    public static async Task WorkflowRunnerCancellationAndScheduledFailureRecoveryAsync()
    {
        // A: preparation exception must clear _preparationCancellation before Dispose so CancelPreparation never throws.
        using (var area = TestArea.Create())
        {
            using var monitoring = new CancellationTokenSource();
            var host = new StubWorkflowHost();
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runHistory = new WorkflowRunHistory(history, crash);
            var notifications = new NotificationService(new HttpClient(new StubNotificationHandler()));
            // Duplicate adapters cause PrepareAsync to throw InvalidOperationException inside WorkflowRunner's try block.
            var runner = new WorkflowRunner(
                host,
                [new StubAdapter(ToolId.BetterGi), new StubAdapter(ToolId.BetterGi)],
                new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                runHistory,
                history,
                crash,
                notifications,
                area.Root,
                monitoring.Token);
            host.CurrentSettings = new AppSettings
            {
                WorkflowTasks = [new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 }]
            };
            await runner.RunManualAsync().WaitAsync(TestTimeout);
            Check(!runner.CanCancelPreparation && !runner.CancelPreparation(),
                "准备异常退出后 CancelPreparation 不得抛出 ObjectDisposedException");
        }

        // B: countdown throwing OperationCanceledException must not falsely report history persistence failure.
        using (var area = TestArea.Create())
        {
            using var monitoring = new CancellationTokenSource();
            var host = new StubWorkflowHost
            {
                CountdownHandler = () => throw new OperationCanceledException("cancelled")
            };
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runHistory = new WorkflowRunHistory(history, crash);
            var notifications = new NotificationService(new HttpClient(new StubNotificationHandler()));
            var runner = new WorkflowRunner(
                host,
                [new StubAdapter(ToolId.BetterGi)],
                new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                runHistory,
                history,
                crash,
                notifications,
                area.Root,
                monitoring.Token);
            host.CurrentSettings = new AppSettings
            {
                RunWorkflowOnStartup = true,
                WorkflowTasks = [new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 }]
            };
            await runner.RunStartupIfEnabledAsync().WaitAsync(TestTimeout);
            Check(runner.LastSummary is not null && !runner.LastSummary.Body.Contains("历史保存失败", StringComparison.Ordinal),
                "取消异常分支不得误报历史保存失败");
            Check(host.Warnings.Count == 0, "取消异常分支不得误弹运行提醒");
        }

        // C: scheduled-runs.jsonl failing during finally must show exactly one warning without duplicating popups.
        using (var area = TestArea.Create())
        {
            using var monitoring = new CancellationTokenSource();
            var clock = new FixedTestClock(new DateTimeOffset(2026, 12, 3, 8, 17, 2, TimeSpan.Zero));
            var host = new StubWorkflowHost();
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runHistory = new WorkflowRunHistory(history, crash);
            var notifications = new NotificationService(new HttpClient(new StubNotificationHandler()));
            var adapter = new StubAdapter(ToolId.BetterGi)
            {
                MonitorAsyncHandler = _ =>
                {
                    var scheduledRunsPath = Path.Combine(area.Root, "scheduled-runs.jsonl");
                    File.Delete(scheduledRunsPath);
                    Directory.CreateDirectory(scheduledRunsPath);
                    return Task.FromResult(new RunResult(RunState.Succeeded, "ok"));
                }
            };
            var runner = new WorkflowRunner(
                host,
                [adapter],
                new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                runHistory,
                history,
                crash,
                notifications,
                area.Root,
                monitoring.Token,
                clock);
            host.CurrentSettings = new AppSettings
            {
                ScheduledLaunchEnabled = true,
                DailySchedules = [new DailySchedule("08:17", true)],
                WorkflowTasks = [new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 }],
                ExitAfterWorkflowCompletes = true
            };
            await runner.HandleScheduledRequestAsync(
                new ScheduledRequest("08:17", false, clock.GetUtcNow()),
                foregroundBlock: null,
                initialized: true,
                registered: true).WaitAsync(TestTimeout);
            Check(host.Warnings.Count == 1, $"定时结果写入失败应只弹出一次运行提醒，实际：{host.Warnings.Count}");
            Check(host.Warnings[0].Contains("定时结果保存失败", StringComparison.Ordinal),
                "运行提醒应保留定时结果保存失败说明");
            Check(host.CloseCount == 0, "定时结果保存失败时不得自动退出");
            Check(!host.Warnings[0].Contains("历史保存失败", StringComparison.Ordinal),
                "仅诊断日志写入失败时不得误报任务历史保存失败");
        }

        // C2: cancellation during a scheduled countdown must not offer a rerun on a journal failure.
        using (var area = TestArea.Create())
        {
            using var monitoring = new CancellationTokenSource();
            var clock = new FixedTestClock(new DateTimeOffset(2026, 12, 3, 8, 17, 2, TimeSpan.Zero));
            var host = new StubWorkflowHost
            {
                CountdownHandler = () =>
                {
                    var journal = area.File("scheduled-runs.jsonl");
                    File.Delete(journal);
                    Directory.CreateDirectory(journal);
                    return Task.FromResult(false);
                }
            };
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runner = new WorkflowRunner(host, [new StubAdapter(ToolId.BetterGi)],
                new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                new WorkflowRunHistory(history, crash), history, crash,
                new NotificationService(new HttpClient(new StubNotificationHandler())), area.Root, monitoring.Token, clock);
            host.CurrentSettings = new AppSettings
            {
                ScheduledLaunchEnabled = true,
                DailySchedules = [new DailySchedule("08:17", true)],
                WorkflowTasks = [new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 }]
            };
            await runner.HandleScheduledRequestAsync(
                new ScheduledRequest("08:17", false, clock.GetUtcNow()),
                foregroundBlock: null, initialized: true, registered: true).WaitAsync(TestTimeout);
            Check(host.Warnings.Count == 0 && host.CloseCount == 0, "用户取消后不得弹出补做提醒或自动退出");
            Check(runner.LastSummary is { } summary
                && summary.Details.Contains("定时结果保存失败", StringComparison.Ordinal)
                && !summary.Details.Contains("历史保存失败", StringComparison.Ordinal),
                "本轮详情应保留诊断写入失败，并准确显示任务历史已保存");
        }

        // D: StopAfterCurrent on the last task when it succeeds must not show misleading "请检查工具" warning.
        using (var area = TestArea.Create())
        {
            using var monitoring = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new StubWorkflowHost();
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runHistory = new WorkflowRunHistory(history, crash);
            var notifHandler = new StubNotificationHandler();
            var notifications = new NotificationService(new HttpClient(notifHandler));
            var adapter = new StubAdapter(ToolId.BetterGi)
            {
                MonitorAsyncHandler = async _ =>
                {
                    entered.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                    return new RunResult(RunState.Succeeded, "ok");
                }
            };
            var runner = new WorkflowRunner(
                host,
                [adapter],
                new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                runHistory,
                history,
                crash,
                notifications,
                area.Root,
                monitoring.Token);
            host.CurrentSettings = new AppSettings
            {
                WorkflowTasks = [new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 }],
                ExitAfterWorkflowCompletes = true,
                NotificationsEnabled = true,
                NotifyRunResult = true,
                Bark = new BarkNotificationSettings { IsEnabled = true, ServerAddress = "https://example.invalid", DeviceKey = "key" }
            };
            var run = runner.RunManualAsync();
            await entered.Task.WaitAsync(TestTimeout);
            Check(host.CanStop, "队列运行中应允许停止后续任务");
            runner.StopAfterCurrent();
            release.SetResult();
            await run.WaitAsync(TestTimeout);

            Check(host.CloseCount == 0, "点击停止后续后仍不得自动退出");
            Check(runner.LastSummary?.Title == "GachaOps · 任务已完成", "唯一任务成功结束后，摘要应与实际记录一致");
            Check(host.Warnings.Count == 0, "唯一任务全部成功时点击停止后续不应弹出误导性的请检查工具弹窗");
            Check(notifHandler.SendCount == 0, "主动停止后续不发送结果通知");
        }

        // E: monitoringCancellation without host.IsClosing must still suppress external result notification.
        using (var area = TestArea.Create())
        {
            using var monitoring = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new StubWorkflowHost();
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runHistory = new WorkflowRunHistory(history, crash);
            var notifHandler = new StubNotificationHandler();
            var notifications = new NotificationService(new HttpClient(notifHandler));
            var adapter = new StubAdapter(ToolId.BetterGi)
            {
                MonitorAsyncHandler = async token =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    return new RunResult(RunState.Succeeded, "ok");
                }
            };
            var runner = new WorkflowRunner(
                host,
                [adapter],
                new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                runHistory,
                history,
                crash,
                notifications,
                area.Root,
                monitoring.Token);
            host.CurrentSettings = new AppSettings
            {
                WorkflowTasks = [new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 }],
                NotificationsEnabled = true,
                NotifyRunResult = true,
                Bark = new BarkNotificationSettings { IsEnabled = true, ServerAddress = "https://example.invalid", DeviceKey = "key" }
            };
            var run = runner.RunManualAsync();
            await entered.Task.WaitAsync(TestTimeout);
            monitoring.Cancel();
            await run.WaitAsync(TestTimeout);

            Check(notifHandler.SendCount == 0, "监控取消后即使 IsClosing 尚未置位也不得外发结果通知");
        }

        using (var area = TestArea.Create())
        {
            var host = new StubWorkflowHost { CurrentSettings = new() { WorkflowTasks = [new() { ToolId = ToolId.Maa }] } };
            host.OnSave = () => host.LifecycleLocked = true;
            var validated = false;
            var adapter = new StubAdapter(ToolId.Maa)
            {
                ValidateHandler = () => { validated = true; return ValidationResult.Success(); }
            };
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var runner = new WorkflowRunner(host, [adapter], new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                new WorkflowRunHistory(history, crash), history, crash, new NotificationService(new HttpClient(new StubNotificationHandler())),
                area.Root, CancellationToken.None);
            await runner.RunManualAsync().WaitAsync(TestTimeout);
            Check(host.IsStartBlocked && !host.IsClosePending && host.Rounds == 0 && !validated,
                "保存期间进入关闭确认时不得开始新轮次或预检");
        }

        foreach (var closing in new[] { false, true })
        {
            using var area = TestArea.Create();
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new StubWorkflowHost
            {
                CurrentSettings = new()
                {
                    WorkflowTasks = [new() { ToolId = ToolId.Maa }],
                    NotificationsEnabled = true, NotifyRunResult = true,
                    Bark = new() { IsEnabled = true, ServerAddress = "https://example.invalid", DeviceKey = "key" }
                },
                CloseConfirmation = () => { waiting.TrySetResult(); return decision.Task; },
                AcceptRerun = true
            };
            var attempts = 0;
            var adapter = new StubAdapter(ToolId.Maa)
            {
                MonitorAsyncHandler = _ =>
                {
                    if (++attempts == 1)
                    {
                        host.LifecycleLocked = true;
                        return Task.FromResult(new RunResult(RunState.CompletedWithErrors, "执行异常"));
                    }
                    return Task.FromResult(new RunResult(RunState.Succeeded, "ok"));
                }
            };
            var history = new HistoryStore(area.Root);
            var crash = new CrashLogStore(area.Root);
            var delivery = new StubNotificationHandler();
            var runner = new WorkflowRunner(host, [adapter], new ToolUpdateCoordinator([], new ToolUpdateStateStore(area.Root)),
                new WorkflowRunHistory(history, crash), history, crash, new NotificationService(new HttpClient(delivery)),
                area.Root, CancellationToken.None);
            var run = runner.RunManualAsync();
            await waiting.Task.WaitAsync(TestTimeout);
            Check(delivery.SendCount == 1 && host.Messages.Count == 0 && !run.IsCompleted,
                "关闭确认期间应先发送结果通知并暂缓弹窗");
            host.IsClosing = host.LifecycleLocked = closing;
            decision.SetResult();
            await run.WaitAsync(TestTimeout);
            if (closing)
                Check(host.Messages.Count == 0 && attempts == 1, "确认关闭后不应再弹窗或补做");
            else
                Check(host.Messages is [("运行提醒", true)] && attempts == 2
                    && (await history.ReadAllAsync()).Any(record => record.State == RunState.Succeeded && record.ParentWorkflowRunId is not null),
                    "取消关闭后应能通过运行提醒完成临时补做");
        }
    }

    public static async Task BetterGiScriptGroupsAndTaskRunnerEdgeCasesAsync()
    {
        using var area = TestArea.Create();
        var exe = area.File("BetterGI.exe");
        await File.WriteAllBytesAsync(exe, [0x4D, 0x5A]);
        var adapter = new BetterGiAdapter(new LogMonitor(TimeSpan.FromMilliseconds(10)));

        var separatorOnly = adapter.Validate(new AppSettings
        {
            BetterGiPath = exe,
            BetterGiMode = "ScriptGroups",
            BetterGiProfile = " ; | "
        });
        Check(!separatorOnly.IsValid, "ScriptGroups 纯分隔符配置必须校验失败");

        var pathTraversal = adapter.Validate(new AppSettings
        {
            BetterGiPath = exe,
            BetterGiMode = "OneDragon",
            BetterGiProfile = @"..\secret"
        });
        Check(!pathTraversal.IsValid, "包含路径穿越的配置名必须校验失败");

        var profileRoot = Path.Combine(area.Root, "User", "OneDragon");
        Directory.CreateDirectory(profileRoot);
        await File.WriteAllTextAsync(Path.Combine(profileRoot, "日常..测试.json"), "{}");
        var legalProfile = new AppSettings { BetterGiPath = exe, BetterGiMode = "OneDragon", BetterGiProfile = " 日常..测试 " };
        Check(adapter.Validate(legalProfile).IsValid && adapter.BuildStartInfo(legalProfile).ArgumentList[1] == "日常..测试",
            "文件名中的连续点应被接受，启动参数与校验应使用相同名称");

        // Duplicate group name "日常;日常" must wait for two completions, not finish after one.
        var logDir = area.File("dup-log");
        Directory.CreateDirectory(logDir);
        var logFile = Path.Combine(logDir, "better-genshin-impact.log");
        await File.WriteAllTextAsync(logFile, string.Empty, Encoding.UTF8);
        var monitor = new LogMonitor(TimeSpan.FromMilliseconds(10));
        var dupAdapter = new BetterGiAdapter(monitor);
        var source = new LogSource(logDir, "*.log");
        var checkpoint = monitor.Capture(source);
        await File.AppendAllTextAsync(logFile, "[INF] 配置组 \"日常\" 执行结束" + Environment.NewLine, Encoding.UTF8);
        using (var exited = await StartExitedProcessAsync(0))
        using (var handle = new AutomationRunHandle(exited, DateTimeOffset.Now, source, checkpoint))
        {
            var singleDone = await dupAdapter.MonitorAsync(
                handle,
                new AppSettings { BetterGiMode = "ScriptGroups", BetterGiProfile = "日常;日常" },
                null,
                CancellationToken.None);
            Check(singleDone.State == RunState.Failed, "重复配置组仅结束一次时不得判成功");
        }

        await File.AppendAllTextAsync(logFile, "[INF] 配置组 \"日常\" 执行结束" + Environment.NewLine, Encoding.UTF8);
        using (var exited = await StartExitedProcessAsync(0))
        using (var handle = new AutomationRunHandle(exited, DateTimeOffset.Now, source, checkpoint))
        {
            var bothDone = await dupAdapter.MonitorAsync(
                handle,
                new AppSettings { BetterGiMode = "ScriptGroups", BetterGiProfile = "日常;日常" },
                null,
                CancellationToken.None);
            Check(bothDone.State == RunState.Succeeded, "重复配置组结束达到期望次数后应判成功");
        }

        // Empty TaskRunner error body followed immediately by a normal [INF] header must not misclassify as error.
        var trDir = area.File("tr-log");
        Directory.CreateDirectory(trDir);
        var trLog = Path.Combine(trDir, "better-genshin-impact.log");
        await File.WriteAllTextAsync(trLog, string.Empty, Encoding.UTF8);
        var trSource = new LogSource(trDir, "*.log");
        var trCheckpoint = monitor.Capture(trSource);
        await File.AppendAllLinesAsync(trLog,
        [
            "[14:41:41.064] [ERR] [Primary:S1:P55856:T1] BetterGenshinImpact.GameTask.TaskRunner   ",
            "[14:41:42.000] [INF] [Primary:S1:P55856:T1] NormalNextEntry",
            "[14:41:43.000] [INF] 一条龙任务结束"
        ]);
        using (var exited = await StartExitedProcessAsync(0))
        using (var handle = new AutomationRunHandle(exited, DateTimeOffset.Now, trSource, trCheckpoint))
        {
            var trResult = await dupAdapter.MonitorAsync(
                handle,
                new AppSettings { BetterGiMode = "OneDragon", BetterGiProfile = "默认配置" },
                null,
                CancellationToken.None);
            Check(trResult.State == RunState.Succeeded,
                $"TaskRunner 空错误体后紧接普通日志头不应误判执行异常，实际：{trResult.State} / {trResult.Message}");
        }
    }

    public static async Task MaaEndNestedDetailsJsonParsingAsync()
    {
        using var area = TestArea.Create();
        var exe = area.File("MaaEnd.exe");
        var tasksDir = Path.Combine(area.Root, "tasks");
        var debugDir = Path.Combine(area.Root, "debug");
        Directory.CreateDirectory(tasksDir);
        Directory.CreateDirectory(debugDir);
        await File.WriteAllBytesAsync(exe, [0x4D, 0x5A]);
        await File.WriteAllTextAsync(
            Path.Combine(tasksDir, "daily.json"),
            """{"task":[{"entry":"DailyTask","label":"日常收菜"}]}""",
            Encoding.UTF8);
        var logFile = Path.Combine(debugDir, "maafw.log");
        await File.WriteAllTextAsync(logFile, string.Empty, Encoding.UTF8);

        var monitor = new LogMonitor(TimeSpan.FromMilliseconds(10));
        var adapter = new MaaEndAdapter(monitor);
        var source = new LogSource(debugDir, "*.log", IncludeSubdirectories: true, FollowRotatedFiles: true);
        var checkpoint = monitor.Capture(source);
        await File.AppendAllLinesAsync(logFile,
        [
            "[2026-12-03 09:00:00.000][INF][Px219252][Tx1] msg=Tasker.Task.Starting [details={\"entry\":\"DailyTask\",\"items\":[{\"task_id\":7,\"k\":\"v\"}],\"task_id\":200000099}]",
            "[2026-12-03 09:00:01.000][INF][Px219252][Tx1] msg=Tasker.Task.Failed [details={\"entry\":\"DailyTask\",\"items\":[{\"k\":\"v\"}],\"task_id\":200000099}]",
            "[2026-12-03 09:00:02.000][INF][Px219252][Tx1] msg=Tasker.Task.Failed [details=[{}]]"
        ]);

        using var exited = await StartExitedProcessAsync(0);
        using var handle = new AutomationRunHandle(exited, DateTimeOffset.Now, source, checkpoint);
        var result = await adapter.MonitorAsync(
            handle,
            new AppSettings { MaaEndPath = exe, MaaEndInstance = "快速日常" },
            null,
            CancellationToken.None);

        Check(result.State == RunState.CompletedWithErrors,
            $"嵌套数组对象 details JSON 应正确识别任务终态，实际：{result.State} / {result.Message}");
        Check(result.Message.Contains("日常收菜", StringComparison.Ordinal),
            $"应从嵌套 details JSON 提取 entry 并映射中文标签，实际：{result.Message}");
    }

    public static async Task MaaProgramThenResourceCheckFailurePreservesNewProgramAsync()
    {
        foreach (var failure in new[] { "check", "cancel", "write" })
        {
            using var area = TestArea.Create();
            using var cts = new CancellationTokenSource();
            var maaPath = CreateValidMaaFixture(area);
            var oldFingerprint = new ToolVersionFingerprint("1.0.0", "OLDHASH", 10, DateTimeOffset.UtcNow);
            var newFingerprint = new ToolVersionFingerprint("2.0.0", "NEWHASH", 20, DateTimeOffset.UtcNow);
            var currentFingerprint = oldFingerprint;
            var resourceCheckCalls = 0;

            var resourceModule = new StubMaaResourceModule
            {
                CheckHandler = token =>
                {
                    resourceCheckCalls++;
                    if (resourceCheckCalls == 1)
                    {
                        return Task.FromResult(new MaaResourceUpdatePlan(
                            new string('a', 40),
                            "2026-09-01 00:00:00.000",
                            "2026-09-02 00:00:00.000",
                            true));
                    }

                    if (failure == "cancel")
                    {
                        cts.Cancel();
                        token.ThrowIfCancellationRequested();
                    }

                    if (failure == "write")
                        return Task.FromResult(new MaaResourceUpdatePlan(
                            new string('b', 40), "2026-09-01 00:00:00.000", "2026-09-03 00:00:00.000", true));

                    throw new HttpRequestException("simulated resource check failure");
                },
                UpdateResult = MaaResourceUpdateResult.Failure("MAA 官方资源写入失败")
            };
            var programOps = new StubMaaProgramOps
            {
                CheckResult = new ToolUpdateCheckResult(ToolId.Maa, oldFingerprint, "2.0.0", true),
                CurrentFingerprintProvider = () => currentFingerprint,
                OnUpdate = () =>
                {
                    currentFingerprint = newFingerprint;
                    return ToolUpdateExecutionResult.Success("MAA 已更新到 2.0.0", newFingerprint, ["MAA 程序"]);
                }
            };

            var provider = new MaaUpdateProvider(null, null, resourceModule, programOps);
            var store = new ToolUpdateStateStore(area.File("state"));
            var coordinator = new ToolUpdateCoordinator([provider], store);
            var settings = new AppSettings
            {
                MaaPath = maaPath,
                MaaProfile = "Default",
                UpdateToolsBeforeLaunch = true
            };
            var result = await coordinator.PrepareAsync(
                [new StubAdapter(ToolId.Maa)],
                [new WorkflowTaskSetting { ToolId = ToolId.Maa, IsEnabled = true, Channel = 1 }],
                settings,
                cts.Token);

            var persisted = await store.LoadAsync();
            Check(persisted.PendingUpdates.Count == 0,
                "MAA 程序已安全升级后，资源检查失败或取消不得因旧指纹比对遗留脏恢复记录");
            Check(result.UpdatedItems.SequenceEqual(["MAA 程序"]), "资源阶段失败或取消仍应保留程序更新成功的记录");
            if (failure == "cancel")
            {
                Check(result.Cancelled, "资源检查阶段取消应返回 Cancelled");
            }
            else
            {
                Check(result.Succeeded, $"资源阶段安全失败应以已升级程序放行，实际阻断：{result.BlockReason}");
                Check(result.Warnings.Count == 1 && result.Warnings[0].Message == "部分更新已完成，其余更新失败",
                    "资源检查或写入失败时应准确报告部分更新");
            }
        }
    }

    public static async Task DisabledToolUpdateOmitsStaleSessionWarningsAsync()
    {
        using var area = TestArea.Create();
        var provider = new StubUpdateProvider(ToolId.BetterGi)
        {
            CheckHandler = _ => throw new IOException("offline")
        };
        var coordinator = new ToolUpdateCoordinator([provider], new ToolUpdateStateStore(area.Root));
        var adapter = new StubAdapter(ToolId.BetterGi);
        var workflow = new[] { new WorkflowTaskSetting { ToolId = ToolId.BetterGi, IsEnabled = true, Channel = 1 } };

        var first = await coordinator.PrepareAsync([adapter], workflow, new AppSettings { UpdateToolsBeforeLaunch = true });
        Check(first.Succeeded && first.Warnings.Count == 1, "开启自动更新且检查失败应记录会话警告");

        var disabled = await coordinator.PrepareAsync([adapter], workflow, new AppSettings { UpdateToolsBeforeLaunch = false });
        Check(disabled.Succeeded && disabled.Warnings.Count == 0,
            "关闭自动更新后准备结果不得继续附带旧会话更新警告");

        var reenabled = await coordinator.PrepareAsync([adapter], workflow, new AppSettings { UpdateToolsBeforeLaunch = true });
        Check(reenabled.Succeeded && reenabled.Warnings.Count == 1,
            "重新开启自动更新后仍应保留该会话未解决的更新警告");
    }

    public static async Task MaaResourceStreamLimitAndRollbackCleanupAsync()
    {
        using (var source = new MemoryStream([1, 2, 3, 4]))
        using (var destination = new MemoryStream())
        {
            try
            {
                await MaaResourceUpdateModule.CopyArchiveEntryAsync(source, destination, 3, new byte[2], CancellationToken.None);
                throw new InvalidOperationException("数据超过声明长度时应拒绝写入");
            }
            catch (InvalidDataException) { }
            Check(destination.ToArray().SequenceEqual(new byte[] { 1, 2 }), "超过剩余长度的块不得写入");
        }

        // 2) Non-transient 404 must not trigger a second retry attempt.
        using (var area = TestArea.Create())
        {
            var (maaPath, _) = CreateMaaResourceInstall(area);
            var handler = new StubResourceHttpHandler(new string('d', 40), "2026-09-02 00:00:00.000", [])
            {
                BranchStatusCode = HttpStatusCode.NotFound
            };
            using var client = new HttpClient(handler);
            var module = new MaaResourceUpdateModule(client, area.File("appdata-404"));
            var threw = false;
            try
            {
                _ = await module.CheckAsync(maaPath, CancellationToken.None);
            }
            catch (HttpRequestException)
            {
                threw = true;
            }

            Check(threw && handler.BranchRequests == 1,
                $"404 非瞬态错误不应重试，实际请求次数：{handler.BranchRequests}");
        }

        // Rollback removes its temporary file while preserving pre-existing parent directories.
        using (var area = TestArea.Create())
        {
            var (maaPath, resourceRoot) = CreateMaaResourceInstall(area);
            Directory.CreateDirectory(Path.Combine(resourceRoot, "nested"));
            var commit = new string('e', 40);
            var archiveBytes = CreateSmallResourceZip("2026-09-02 00:00:00.000", extraFiles: new Dictionary<string, string>
            {
                ["nested/level1/level2/new.txt"] = "hello"
            });
            var handler = new StubResourceHttpHandler(commit, "2026-09-02 00:00:00.000", archiveBytes);
            using var client = new HttpClient(handler);
            var appData = area.File("appdata-rollback");
            var module = new MaaResourceUpdateModule(client, appData, point =>
            {
                if (point == MaaResourceUpdateFaultPoint.BeforeVerification)
                {
                    var txPath = Directory.EnumerateFiles(appData, "transaction.json", SearchOption.AllDirectories).Single();
                    using var doc = JsonDocument.Parse(File.ReadAllText(txPath));
                    var txId = doc.RootElement.GetProperty("TransactionId").GetString()!;
                    var nestedTarget = Path.Combine(resourceRoot, "nested", "level1", "level2", "new.txt");
                    File.WriteAllText(nestedTarget + $".gachaops-{txId}.tmp", "stale-temp");
                    throw new IOException("simulated verification failure");
                }
            });

            var plan = await module.CheckAsync(maaPath, CancellationToken.None);
            var result = await module.UpdateAsync(maaPath, plan, CancellationToken.None);
            Check(!result.Succeeded && !result.RecoveryRequired, "失败应完整回滚");
            Check(!Directory.EnumerateFiles(resourceRoot, "*.tmp", SearchOption.AllDirectories).Any(),
                "回滚必须清理残留的 .gachaops-<txid>.tmp 文件");
            Check(Directory.Exists(Path.Combine(resourceRoot, "nested")),
                "回滚应保留安装中原有的上级目录");
            Check(Directory.Exists(resourceRoot), "回滚不得删除 resource 根目录");
        }
    }

    public static async Task ToolUpdateStateStoreUsesIndependentTemporaryFileAsync()
    {
        using var area = TestArea.Create();
        var store = new ToolUpdateStateStore(area.Root);
        await store.SaveAsync(new ToolUpdatePersistentState());
        var legacyTemporaryPath = store.StatePath + ".tmp";
        await File.WriteAllTextAsync(legacyTemporaryPath, "旧临时文件");
        var state = new ToolUpdatePersistentState();
        state.PendingUpdates[ToolId.Maa] = new ToolUpdatePendingState
        {
            ToolId = ToolId.Maa,
            TargetVersion = "2.0.0",
            StartedAt = DateTimeOffset.Now,
            BeforeFingerprint = new ToolVersionFingerprint("1.0.0", new string('a', 64), 1, DateTimeOffset.Now)
        };
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await store.SaveAsync(state, cancelled.Token);
            throw new InvalidOperationException("取消保存应抛出 OperationCanceledException");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
        {
            Check((await store.LoadAsync()).PendingUpdates.Count == 0, "取消时保留旧的恢复状态");
        }

        await store.SaveAsync(state);
        Check((await store.LoadAsync()).PendingUpdates.Count == 1, "后续保存应成功替换更新状态");
        Check(await File.ReadAllTextAsync(legacyTemporaryPath) == "旧临时文件"
            && Directory.GetFiles(area.Root, "*.tmp").Length == 1,
            "保存应只使用并清理自己创建的临时文件");
    }

    public static async Task UpdaterJsonAndDiscoverySafetyAsync()
    {
        // ToolDiscoveryService rejects empty or bare executable names instead of probing CWD.
        Check(ToolDiscoveryService.DiscoverBetterGiProfiles(string.Empty, "OneDragon") is DiscoveryOutcome.Failure,
            "空路径不得回退当前目录");
        Check(ToolDiscoveryService.DiscoverMaaProfiles("MAA.exe") is DiscoveryOutcome.Failure,
            "裸文件名不得回退当前目录");
        Check(ToolDiscoveryService.DiscoverMaaEndInstances("MaaEnd.exe") is DiscoveryOutcome.Failure,
            "MaaEnd 裸文件名不得回退当前目录");
        Check(!ToolDiscoveryService.HasEnabledMaaEndSelfExitTask("MaaEnd.exe", "快速日常"),
            "MaaEnd 裸文件名自退出检测应安全返回 false");

        // Malformed JSON value kinds in external updater configs must not throw InvalidOperationException.
        using var area = TestArea.Create();
        var maaEndDir = area.File("maaend");
        Directory.CreateDirectory(Path.Combine(maaEndDir, "config"));
        var maaEndExe = Path.Combine(maaEndDir, "MaaEnd.exe");
        await File.WriteAllBytesAsync(maaEndExe, [0x4D, 0x5A]);
        await File.WriteAllTextAsync(
            Path.Combine(maaEndDir, "interface.json"),
            """{"version":123,"github":true}""",
            Encoding.UTF8);
        await File.WriteAllTextAsync(
            Path.Combine(maaEndDir, "config", "mxu-MaaEnd.json"),
            """{"settings":null}""",
            Encoding.UTF8);

        var maaEndValidation = new MaaEndUpdateProvider().ValidateUpdate(new AppSettings { MaaEndPath = maaEndExe });
        Check(!maaEndValidation.IsValid, "interface.json 非字符串 github 应返回校验失败而不抛异常");

        var maaDir = area.File("maa");
        Directory.CreateDirectory(Path.Combine(maaDir, "config"));
        Directory.CreateDirectory(Path.Combine(maaDir, "resource"));
        var maaExe = Path.Combine(maaDir, "MAA.exe");
        await File.WriteAllBytesAsync(maaExe, [0x4D, 0x5A]);
        await File.WriteAllTextAsync(
            Path.Combine(maaDir, "config", "gui.new.json"),
            """{"Update":null}""",
            Encoding.UTF8);
        await File.WriteAllTextAsync(
            Path.Combine(maaDir, "resource", "version.json"),
            """{"last_updated":12345}""",
            Encoding.UTF8);
        var maaValidation = new MaaUpdateProvider(appDataRoot: area.Root).ValidateUpdate(new AppSettings { MaaPath = maaExe });
        Check(!maaValidation.IsValid, "gui.new.json Update 为 null 且 version.json 类型错误应返回校验失败");

        // GitHubReleaseClient rejects malformed repo names and non-string tag_name.
        using var ghHttp = new HttpClient(new StaticJsonHandler("""{"tag_name":123}"""));
        var ghClient = new GitHubReleaseClient(ghHttp);
        foreach (var badRepo in new[] { "/repo", "owner/", "owner/repo?x=1", "../repo" })
        {
            var threwArg = false;
            try
            {
                _ = await ghClient.GetLatestVersionAsync(badRepo);
            }
            catch (ArgumentException)
            {
                threwArg = true;
            }

            Check(threwArg, $"非法 GitHub 仓库名必须被拒绝：{badRepo}");
        }

        var threwInvalidData = false;
        try
        {
            _ = await ghClient.GetLatestVersionAsync("owner/repo");
        }
        catch (InvalidDataException)
        {
            threwInvalidData = true;
        }

        Check(threwInvalidData, "非字符串 tag_name 应抛 InvalidDataException 而非 InvalidOperationException");

        // ToolUpdateProviderBase rejects leading '+' in version and refuses lexicographic fallback on recovery.
        var versionExe = area.File("ver.exe");
        await File.WriteAllBytesAsync(versionExe, [0x4D, 0x5A]);
        var plusProvider = new StubVersionProvider("+1.0.0", "2.0.0", versionExe);
        var threwVersionFormat = false;
        try
        {
            _ = await plusProvider.CheckAsync(new AppSettings { BetterGiPath = versionExe }, CancellationToken.None);
        }
        catch (ToolVersionFormatException)
        {
            threwVersionFormat = true;
        }

        Check(threwVersionFormat, "版本号前导 '+' 不得被 int.TryParse 接受");

        var unparseableRecovery = new StubVersionProvider("unparseable-9", "10.0.0", versionExe);
        var pending = new ToolUpdatePendingState
        {
            ToolId = ToolId.BetterGi,
            TargetVersion = "10.0.0",
            BeforeFingerprint = new ToolVersionFingerprint("1.0.0", "AAA", 2, DateTimeOffset.UtcNow),
            StartedAt = DateTimeOffset.UtcNow,
            InstallationPath = versionExe
        };
        var recovered = await unparseableRecovery.RecoverAsync(
            new AppSettings { BetterGiPath = versionExe },
            pending,
            CancellationToken.None);
        Check(recovered.Kind == ToolUpdateRecoveryKind.Failed,
            $"恢复阶段遇到不可解析版本不得回退字典序误判成功，实际：{recovered.Kind}");
    }

    private static string CreateValidMaaFixture(TestArea area)
    {
        var dir = area.File("maa-install");
        Directory.CreateDirectory(Path.Combine(dir, "config"));
        Directory.CreateDirectory(Path.Combine(dir, "resource"));
        var exe = Path.Combine(dir, "MAA.exe");
        File.WriteAllBytes(exe, [0x4D, 0x5A]);
        File.WriteAllText(
            Path.Combine(dir, "config", "gui.new.json"),
            """{"Update":{"CheckOnStartup":true,"AutoDownloadUpdatePackage":true,"AutoInstallUpdatePackage":true}}""",
            Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(dir, "resource", "version.json"),
            """{"last_updated":"2026-09-01 00:00:00.000"}""",
            Encoding.UTF8);
        return exe;
    }

    private static (string MaaPath, string ResourceRoot) CreateMaaResourceInstall(TestArea area)
    {
        var root = area.File("maa-res");
        var resourceRoot = Path.Combine(root, "resource");
        Directory.CreateDirectory(resourceRoot);
        var maaPath = Path.Combine(root, "MAA.exe");
        File.WriteAllBytes(maaPath, [0x4D, 0x5A]);
        foreach (var file in new[] { "battle_data.json", "infrast.json", "item_index.json", "recruitment.json", "stages.json" })
        {
            File.WriteAllText(Path.Combine(resourceRoot, file), "old", Encoding.UTF8);
        }

        File.WriteAllText(
            Path.Combine(resourceRoot, "version.json"),
            """{"last_updated":"2026-09-01 00:00:00.000"}""",
            Encoding.UTF8);
        return (maaPath, resourceRoot);
    }

    private static byte[] CreateSmallResourceZip(string version, Dictionary<string, string>? extraFiles = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in new[] { "battle_data.json", "infrast.json", "item_index.json", "recruitment.json", "stages.json" })
            {
                WriteZipEntry(archive, $"MaaResource-main/resource/{file}", "old");
            }

            WriteZipEntry(archive, "MaaResource-main/resource/version.json",
                JsonSerializer.Serialize(new { last_updated = version }));
            if (extraFiles is not null)
            {
                foreach (var (relativePath, content) in extraFiles)
                {
                    WriteZipEntry(archive, $"MaaResource-main/resource/{relativePath}", content);
                }
            }
        }

        return stream.ToArray();
    }

    private static void WriteZipEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static async Task<Process> StartExitedProcessAsync(int exitCode)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("exit");
        startInfo.ArgumentList.Add(exitCode.ToString(CultureInfo.InvariantCulture));
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动离线退出码测试进程。");
        await process.WaitForExitAsync();
        return process;
    }

    private sealed class CallbackProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class StubAdapter(ToolId id) : IAutomationAdapter
    {
        public ToolId Id => id;
        public string DisplayName => ToolCatalog.Get(id).DisplayName;
        public Func<ValidationResult>? ValidateHandler { get; init; }
        public Action? StartHandler { get; init; }
        public Func<CancellationToken, Task<RunResult>>? MonitorAsyncHandler { get; init; }

        public ValidationResult Validate(AppSettings settings) =>
            ValidateHandler?.Invoke() ?? ValidationResult.Success();

        public bool IsProcessRunning(AppSettings settings) => false;

        public ProcessStartInfo BuildStartInfo(AppSettings settings) =>
            throw new InvalidOperationException("No real tool launches in offline tests.");

        public Task<AutomationRunHandle> StartAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            StartHandler?.Invoke();
            return Task.FromResult(new AutomationRunHandle(
                Process.GetCurrentProcess(),
                DateTimeOffset.Now,
                new LogSource(Path.GetTempPath(), "GachaOps-none"),
                LogCheckpoint.Empty));
        }

        public Task<RunResult> MonitorAsync(
            AutomationRunHandle handle,
            AppSettings settings,
            IProgress<string>? progress,
            CancellationToken cancellationToken) =>
            MonitorAsyncHandler is not null
                ? MonitorAsyncHandler(cancellationToken)
                : Task.FromResult(new RunResult(RunState.Succeeded, "ok"));
    }

    private sealed class StubWorkflowHost : IWorkflowRunHost
    {
        public AppSettings CurrentSettings { get; set; } = new();
        public bool LifecycleLocked { get; set; }
        public bool IsStartBlocked => LifecycleLocked || IsClosePending || IsClosing;
        public Action? OnSave { get; set; }
        public Func<Task>? CloseConfirmation { get; init; }
        public int Rounds { get; private set; }
        public bool AcceptRerun { get; init; }
        public List<(string Title, bool OfferRerun)> Messages { get; } = [];
        public bool IsClosePending { get; set; }
        public bool IsClosing { get; set; }
        public bool HasShutdownStarted => false;
        public Func<Task<bool>>? CountdownHandler { get; init; }
        public List<string> Warnings { get; } = [];
        public int CloseCount { get; private set; }

        public Task<AppSettings?> SaveSettingsForRunAsync()
        {
            OnSave?.Invoke();
            return Task.FromResult<AppSettings?>(CurrentSettings);
        }
        public Task WaitForCloseConfirmationAsync() => CloseConfirmation?.Invoke() ?? Task.CompletedTask;
        public AppSettings ReadCurrentRunPreferences() => CurrentSettings;
        public string? CheckDesktop(bool requireIdleForeground) => null;
        public Task<bool> WaitForCountdownAsync(IReadOnlyList<string> toolNames) => CountdownHandler?.Invoke() ?? Task.FromResult(true);
        public void InteractionChanged() { }
        public void RoundStarting() => Rounds++;
        public bool CanStop { get; private set; }
        public void SummaryChanged() => Check(!CanStop, "队列结束后应在发送结果通知前禁用停止按钮");
        public void QueueControlsChanged(bool canStop) => CanStop = canStop;
        public void SetStatus(string message, WorkflowRunTone tone) { }
        public void SetScheduledStatus(string message) { }
        public void OnToolStatus(ToolStatusUpdate update) { }
        public void OnToolLog(ToolId toolId, string message) { }
        public void OnToolUpdateActivity(ToolUpdateActivity activity) { }
        public Task ShowToolUpdateCompletionAsync(IReadOnlyList<string> updatedItems) => Task.CompletedTask;
        public void HideToolUpdateOverlay() { }
        public void LogToolUpdateWarnings(IReadOnlyList<ToolPreparationWarning> warnings) { }
        public Task RefreshHistoryAsync() => Task.CompletedTask;
        public void Minimize() { }
        public void Restore() { }
        public void Close() => CloseCount++;
        public bool ShowMessage(string title, string message, bool warning, bool offerRerun = false)
        {
            Messages.Add((title, offerRerun));
            if (warning) Warnings.Add(message);
            return AcceptRerun && offerRerun;
        }
        public IReadOnlyList<WorkflowTaskSetting> SelectRerunTasks(IReadOnlyList<WorkflowTaskSetting> tasks) => tasks;
    }

    private sealed class FixedTestClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubNotificationHandler : HttpMessageHandler
    {
        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":200}""", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubMaaResourceModule : IMaaResourceUpdateModule
    {
        public required Func<CancellationToken, Task<MaaResourceUpdatePlan>> CheckHandler { get; init; }

        public MaaResourceUpdateResult UpdateResult { get; init; } = MaaResourceUpdateResult.Success("ok");

        public ValidationResult Validate(string maaExecutablePath) => ValidationResult.Success();

        public Task<string> CaptureLocalFingerprintAsync(string maaExecutablePath, CancellationToken cancellationToken) =>
            Task.FromResult(new string('f', 64));

        public Task<MaaResourceUpdatePlan> CheckAsync(string maaExecutablePath, CancellationToken cancellationToken) =>
            CheckHandler(cancellationToken);

        public Task<MaaResourceUpdateResult> UpdateAsync(
            string maaExecutablePath,
            MaaResourceUpdatePlan plan,
            CancellationToken cancellationToken) =>
            Task.FromResult(UpdateResult);

        public Task<MaaResourceRecoveryResult> RecoverAsync(string maaExecutablePath, CancellationToken cancellationToken) =>
            Task.FromResult(MaaResourceRecoveryResult.NoAction());
    }

    private sealed class StubMaaProgramOps : IMaaProgramUpdateOperations
    {
        public required ToolUpdateCheckResult CheckResult { get; init; }
        public required Func<ToolVersionFingerprint> CurrentFingerprintProvider { get; init; }
        public required Func<ToolUpdateExecutionResult> OnUpdate { get; init; }

        public Task<ToolUpdateCheckResult> CheckAsync(AppSettings settings, CancellationToken cancellationToken) =>
            Task.FromResult(CheckResult);

        public Task<ToolUpdateExecutionResult> UpdateAsync(
            AppSettings settings,
            ToolUpdateCheckResult check,
            ToolUpdateExecutionContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(OnUpdate());

        public Task<ToolUpdateRecoveryResult> RecoverAsync(
            AppSettings settings,
            ToolUpdatePendingState pending,
            CancellationToken cancellationToken) =>
            Task.FromResult(ToolUpdateRecoveryResult.Failed("unexpected recover"));

        public Task<ToolVersionFingerprint> CaptureFingerprintAsync(
            AppSettings settings,
            CancellationToken cancellationToken) =>
            Task.FromResult(CurrentFingerprintProvider());
    }

    private sealed class StubUpdateProvider(ToolId id) : IToolUpdateProvider
    {
        public ToolId Id => id;
        public string DisplayName => ToolCatalog.Get(id).DisplayName;
        public Func<CancellationToken, Task<ToolUpdateCheckResult>>? CheckHandler { get; init; }

        public ValidationResult ValidateUpdate(AppSettings settings) => ValidationResult.Success();

        public Task<ToolVersionFingerprint> CaptureInstallationFingerprintAsync(
            AppSettings settings,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ToolVersionFingerprint("1.0.0", "HASH", 10, DateTimeOffset.UtcNow));

        public Task<ToolUpdateCheckResult> CheckAsync(AppSettings settings, CancellationToken cancellationToken) =>
            CheckHandler is not null
                ? CheckHandler(cancellationToken)
                : Task.FromResult(new ToolUpdateCheckResult(
                    id,
                    new ToolVersionFingerprint("1.0.0", "HASH", 10, DateTimeOffset.UtcNow),
                    "1.0.0",
                    false));

        public Task<ToolUpdateExecutionResult> UpdateAsync(
            AppSettings settings,
            ToolUpdateCheckResult check,
            ToolUpdateExecutionContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ToolUpdateExecutionResult.Success(
                "ok",
                new ToolVersionFingerprint("1.0.0", "HASH", 10, DateTimeOffset.UtcNow)));

        public Task<ToolUpdateRecoveryResult> RecoverAsync(
            AppSettings settings,
            ToolUpdatePendingState pending,
            CancellationToken cancellationToken) =>
            Task.FromResult(ToolUpdateRecoveryResult.RetryAllowed("ok"));
    }

    private sealed class StubResourceHttpHandler(string commit, string version, byte[] archiveBytes) : HttpMessageHandler
    {
        private int _branchRequests;
        public int BranchRequests => Volatile.Read(ref _branchRequests);
        public HttpStatusCode? BranchStatusCode { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/branches/main", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _branchRequests);
                if (BranchStatusCode is { } status)
                {
                    return Task.FromResult(new HttpResponseMessage(status));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { commit = new { sha = commit } }),
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (path.EndsWith("/contents/resource/version.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { last_updated = version }),
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (path.Contains("/zipball/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(archiveBytes)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }

    private sealed class StaticReleaseClient(string version) : IGitHubReleaseClient
    {
        public Task<string> GetLatestVersionAsync(string repository, CancellationToken cancellationToken = default) =>
            Task.FromResult(version);
    }

    private sealed class StubVersionProvider(string currentVersion, string latestVersion, string executablePath)
        : ToolUpdateProviderBase(new StaticReleaseClient(latestVersion))
    {
        public override ToolId Id => ToolId.BetterGi;
        public override string DisplayName => ToolCatalog.Get(Id).DisplayName;
        protected override string Repository => "babalae/better-genshin-impact";
        protected override string GetExecutablePath(AppSettings settings) => executablePath;
        protected override string ReadVersion(AppSettings settings) => currentVersion;
        protected override IReadOnlyList<string> GetFingerprintPaths(AppSettings settings) => [executablePath];

        public override ProcessStartInfo BuildUpdateStartInfo(AppSettings settings) => new()
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty,
            UseShellExecute = false
        };
    }
}
