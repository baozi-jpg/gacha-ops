using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GachaOps.Core.Adapters;
using GachaOps.Core.Models;
using GachaOps.Core.Services;
using ResourceModule = GachaOps.Core.Adapters.MaaResourceUpdateModule;

internal static class PerformanceBenchmarks
{
    private const int HistorySize = 10_000;
    private const int LatestCount = 500;
    private const int FixtureSeed = 17342;
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static readonly DateTimeOffset FixtureTime = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MonitorTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] CompletionLines =
    [
        "[12:00:01] [INF] [TaskRunner] 一条龙任务结束",
        "[2026-01-15 12:00:01.000] [INF] AllTasksCompleted",
        "[2026-01-15 12:00:01.000][INF][Px4321] kind: tasks-completed"
    ];

    internal static async Task<int> RunAsync(string[] args)
    {
        string? output = null;
        string? filter = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--perf":
                    break;
                case "--perf-out" when HasValue(args, i):
                    output = args[++i];
                    break;
                case "--perf-filter" when HasValue(args, i):
                    filter = args[++i];
                    break;
                default:
                    Console.Error.WriteLine("Usage: --perf [--perf-out <path>] [--perf-filter <substring>]");
                    return 2;
            }
        }

        (string Name, Func<Task<Result>> Run)[] scenarios =
        [
            ("History_Append_10k", AppendHistoryAsync),
            ("History_ReadLatest500_10k_Cold", () => ReadHistoryAsync(warm: false)),
            ("History_ReadLatest500_10k_Warm", () => ReadHistoryAsync(warm: true)),
            ("LogMonitor_IdlePoll_50Files", IdlePollAsync),
            ("LogMonitor_CompletionLatency", CompletionLatencyAsync),
            ("LogMonitor_BurstIngestion_10MB", BurstIngestionAsync),
            ("ProcessCheck_Batch3Tools", ProcessChecksAsync),
            ("ConfigDiscovery_And_MaaEndObserverInit", ConfigDiscoveryAsync),
            ("MaaResource_DiffSnapshotVerify_500Files", ResourceUpdateAsync),
            ("ToolUpdateWait_UnchangedVersion", UnchangedUpdateAsync),
            ("ScheduledPipe_Roundtrip", PipeRoundtripAsync)
        ];

        var timestamp = DateTimeOffset.UtcNow;
        var results = new List<Result>();
        foreach (var scenario in scenarios)
        {
            if (filter is not null && !scenario.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                results.Add(await scenario.Run());
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Benchmark {scenario.Name} failed.{Environment.NewLine}{error}");
                return 1;
            }
        }

        if (results.Count == 0)
        {
            Console.Error.WriteLine($"No benchmark matches '{filter}'.");
            return 2;
        }

        WriteReport(results, timestamp, output);
        return 0;
    }

    private static bool HasValue(string[] args, int index) =>
        index + 1 < args.Length && !string.IsNullOrWhiteSpace(args[index + 1])
        && !args[index + 1].StartsWith("--", StringComparison.Ordinal);

    private static async Task<Result> AppendHistoryAsync()
    {
        using var area = TestArea.Create();
        var history = new HistoryStore(area.Root, new FixedClock());
        SeedHistory(history);

        return await RunSamplesAsync("History_Append_10k", 24, "append", 1, async index =>
        {
            var record = HistoryRecord(HistorySize + index);
            var measurement = Measurement.Start(processWide: true);
            await history.AppendAsync(record);
            var sample = measurement.Finish();
            var last = File.ReadLines(history.HistoryPath).Last();
            var saved = JsonSerializer.Deserialize<RunRecord>(last, HistoryJsonOptions);
            Check(saved?.Id == record.Id && saved.State == record.State
                && saved.StartedAt == record.StartedAt, "The appended record was not persisted.");
            return sample;
        }, "Starts at 10,000 retained records. One append per sample.");
    }

    private static async Task<Result> ReadHistoryAsync(bool warm)
    {
        using var area = TestArea.Create();
        var clock = new FixedClock();
        var fixtureStore = new HistoryStore(area.Root, clock);
        var records = SeedHistory(fixtureStore);
        var expected = records.Reverse().Take(LatestCount).Select(record => record.Id).ToArray();
        var name = warm ? "History_ReadLatest500_10k_Warm" : "History_ReadLatest500_10k_Cold";

        return await RunSamplesAsync(name, warm ? 30 : 18, "read", 1, async _ =>
        {
            var history = warm ? fixtureStore : new HistoryStore(area.Root, clock);
            var measurement = Measurement.Start(processWide: true);
            var latest = await history.ReadLatestAsync(LatestCount);
            var sample = measurement.Finish();
            Check(latest.Select(record => record.Id).SequenceEqual(expected), "Latest history is incomplete or out of order.");
            return sample;
        }, warm ? "Reuses a warmed store." : "Fresh store per read. OS file cache can be warm.");
    }

    private static readonly JsonSerializerOptions HistoryJsonOptions = CreateHistoryJsonOptions();

    private static JsonSerializerOptions CreateHistoryJsonOptions()
    {
        var options = SettingsStore.CreateJsonOptions();
        options.WriteIndented = false;
        return options;
    }

    private static RunRecord[] SeedHistory(HistoryStore history)
    {
        var records = Enumerable.Range(0, HistorySize).Select(HistoryRecord).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(history.HistoryPath)!);
        File.WriteAllLines(history.HistoryPath,
            records.Select(record => JsonSerializer.Serialize(record, HistoryJsonOptions)));
        return records;
    }

    private static RunRecord HistoryRecord(int index) => new()
    {
        Id = new Guid(index + 1, 0, 0, new byte[8]),
        ToolId = ToolId.Maa,
        ToolName = "MAA",
        StartedAt = FixtureTime.AddDays(-1).AddSeconds(index),
        EndedAt = FixtureTime.AddDays(-1).AddSeconds(index + 1),
        State = RunState.Succeeded,
        Message = "Automation run finished",
        LogExcerpt = ["Task queue started", "AllTasksCompleted"]
    };

    private static async Task<Result> IdlePollAsync()
    {
        const int files = 50;
        const int polls = 100;
        using var area = TestArea.Create();
        var bytes = new byte[4096];
        new Random(FixtureSeed).NextBytes(bytes);
        for (var i = 0; i < files; i++)
        {
            var folder = i % 2 == 0 ? area.Root : area.File("nested");
            Directory.CreateDirectory(folder);
            var name = i % 5 == 0 ? $"tool-{i}.bak.1.log" : $"tool-{i}.log";
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
        }

        var source = new LogSource(area.Root, "*.log", IncludeSubdirectories: true, FollowRotatedFiles: true);
        var monitor = new LogMonitor(TimeSpan.Zero);
        var checkpoint = monitor.Capture(source);
        Check(checkpoint.Offsets.Count == files && checkpoint.Offsets.Values.All(offset => offset == bytes.Length),
            "Idle baseline did not capture all files.");

        return await RunSamplesAsync("LogMonitor_IdlePoll_50Files", 10, "poll", polls, _ =>
        {
            using var cancel = new CancellationTokenSource();
            var passes = 0;
            var observed = 0;
            // The exit callback follows each normal scan. Cancellation avoids the extra exit scan.
            bool AfterScan()
            {
                if (++passes == polls) cancel.Cancel();
                return false;
            }
            LogObservation Observe(string line)
            {
                observed++;
                return default;
            }
            Func<bool> afterScan = AfterScan;
            Func<string, LogObservation> observe = Observe;
            var measurement = Measurement.Start(processWide: false);
            var run = MonitorAsync(monitor, source, checkpoint, observe, afterScan, cancel.Token);
            var sample = measurement.Finish();
            Check(run.IsCanceled && passes == polls && observed == 0, "Expected 100 synchronous idle scans with no new lines.");
            return Task.FromResult(sample);
        }, "100 zero-delay polls. FilesScanned per sample: 5,000.");
    }

    private static async Task<Result> CompletionLatencyAsync()
    {
        const int samples = 12;
        using var area = TestArea.Create();
        var monitor = new LogMonitor();
        var source = new LogSource(area.Root, "gui.log");
        var path = area.File("gui.log");
        var marker = CompletionLines[1];
        var payload = Encoding.UTF8.GetBytes(marker + "\n");
        var observe = BindAdapter<Func<string, LogObservation>>(new MaaAdapter(), "CreateLogObserver")(new AppSettings());
        var offsets = Enumerable.Range(0, samples + 2).Select(index => 30 + index * 7 % 91).ToArray();

        return await RunSamplesAsync("LogMonitor_CompletionLatency", samples, "completion", 1, async index =>
        {
            File.WriteAllText(path, "");
            var checkpoint = monitor.Capture(source);
            using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var cancel = new CancellationTokenSource(MonitorTimeout);

            async Task<(RunResult Result, long Returned)> WaitForCompletionAsync()
            {
                var result = await MonitorAsync(monitor, source, checkpoint, observe, static () => false, cancel.Token);
                return (result, Stopwatch.GetTimestamp());
            }

            var measurement = Measurement.Start(processWide: true);
            var pending = WaitForCompletionAsync();
            try
            {
                await Task.Delay(offsets[index], cancel.Token);
                writer.Write(payload);
                writer.Flush();
                var flushed = Stopwatch.GetTimestamp();
                var (result, returned) = await pending;
                var sample = measurement.Finish(flushed, returned);
                Check(returned >= flushed && result.State == RunState.Succeeded
                    && result.LogExcerpt?.Contains(marker) == true, "The flushed marker did not complete the run.");
                return sample;
            }
            finally
            {
                if (!pending.IsCompleted)
                {
                    await cancel.CancelAsync();
                    try { await pending; }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                }
            }
        }, "Default 750 ms polling. Elapsed starts at flush. Allocation and GC cover the full trial.");
    }

    private static async Task<Result> BurstIngestionAsync()
    {
        const int linesPerTool = 33_333;
        using var area = TestArea.Create();
        var fixture = new (byte[] First, byte[] Last)[3];
        var random = new Random(FixtureSeed);
        for (var tool = 0; tool < fixture.Length; tool++)
        {
            using var first = new MemoryStream();
            using var last = new MemoryStream();
            for (var line = 0; line < linesPerTool - 1; line++)
            {
                var detail = $"frame={line:D6} match={random.Next(10_000):D4} elapsed={random.Next(500):D3}ms t=Daily";
                var text = (tool, line % 25 == 0) switch
                {
                    (_, true) => $"[2026-01-15 12:00:00.000] [DBG] capture retry deferred {detail}",
                    (0, _) => $"[12:00:00.000] [INF] [BetterGenshinImpact.GameTask.TaskRunner] {detail}",
                    (1, _) => $"[2026-01-15 12:00:00.000] [INF] [AsstProxy] SubTaskExtraInfo {detail}",
                    _ => $"[2026-01-15 12:00:00.000][INF][Px4321][Msg] Node.Recognition {detail}"
                };
                (line < linesPerTool / 2 ? first : last).Write(Encoding.UTF8.GetBytes(text + "\n"));
            }
            last.Write(Encoding.UTF8.GetBytes(CompletionLines[tool] + "\n"));
            fixture[tool] = (first.ToArray(), last.ToArray());
        }

        var settings = DummySettings(area);
        var adapters = CreateAdapters();
        var monitor = new LogMonitor(TimeSpan.Zero);
        var sources = adapters.Select(adapter => BindAdapter<LogSource>(adapter, "GetLogSource")(settings)).ToArray();
        var bytes = fixture.Sum(item => (long)item.First.Length + item.Last.Length);
        var result = await RunSamplesAsync("LogMonitor_BurstIngestion_10MB", 8, "burst", 1, async _ =>
        {
            using var sampleArea = TestArea.Create();
            var sampleSources = sources.Select((source, i) => source with { DirectoryPath = sampleArea.File($"tool-{i}") }).ToArray();
            var paths = new[]
            {
                Path.Combine(sampleSources[0].DirectoryPath, "better-genshin-impact-02.log"),
                Path.Combine(sampleSources[1].DirectoryPath, "gui.log"),
                Path.Combine(sampleSources[2].DirectoryPath, "maa.log")
            };
            var checkpoints = new LogCheckpoint[adapters.Length];
            var observers = new Func<string, LogObservation>[adapters.Length];
            var counts = new int[adapters.Length];
            var runs = new RunResult[adapters.Length];
            for (var i = 0; i < adapters.Length; i++)
            {
                Directory.CreateDirectory(sampleSources[i].DirectoryPath);
                File.WriteAllText(paths[i], "");
                checkpoints[i] = monitor.Capture(sampleSources[i]);
                var index = i;
                var observe = BindAdapter<Func<string, LogObservation>>(adapters[i], "CreateLogObserver")(settings);
                observers[i] = line =>
                {
                    counts[index]++;
                    return observe(line);
                };
            }

            var measurement = Measurement.Start(processWide: true);
            File.WriteAllBytes(Path.Combine(sampleSources[0].DirectoryPath, "better-genshin-impact-01.log"), fixture[0].First);
            File.WriteAllBytes(paths[0], fixture[0].Last);
            using (var log = File.OpenWrite(paths[1]))
            {
                log.Write(fixture[1].First);
                log.Write(fixture[1].Last);
            }
            File.WriteAllBytes(paths[2], fixture[2].First);
            File.Move(paths[2], Path.Combine(sampleSources[2].DirectoryPath, "maa.bak.1.log"));
            File.WriteAllBytes(paths[2], fixture[2].Last);
            for (var i = 0; i < adapters.Length; i++)
                runs[i] = await MonitorAsync(monitor, sampleSources[i], checkpoints[i], observers[i], static () => false);

            var sample = measurement.Finish();
            for (var i = 0; i < adapters.Length; i++)
                Check(counts[i] == linesPerTool && runs[i].State == RunState.Succeeded
                    && runs[i].LogExcerpt?.Contains(CompletionLines[i]) == true,
                    $"Log burst for {adapters[i].Id} lost lines or completion evidence (observed {counts[i]}).");
            return sample;
        }, "");
        var mib = bytes / (1024d * 1024);
        return result with
        {
            Notes = FormattableString.Invariant(
                $"BytesProcessed: {bytes:N0}, {linesPerTool * 3:N0} lines, {mib * 1000 / result.MeanMs:F2} MiB/s. Includes writes and rotation.")
        };
    }

    private static Task<RunResult> MonitorAsync(LogMonitor monitor, LogSource source, LogCheckpoint checkpoint,
        Func<string, LogObservation> observe, Func<bool> hasExited, CancellationToken cancellationToken = default) =>
        monitor.MonitorCoreAsync(hasExited, static () => null, DateTimeOffset.Now, source, checkpoint,
            observe, MonitorTimeout, MonitorTimeout, progress: null, cancellationToken);

    private static ProcessAutomationAdapter[] CreateAdapters() => [new BetterGiAdapter(), new MaaAdapter(), new MaaEndAdapter()];

    private static Func<AppSettings, T> BindAdapter<T>(ProcessAutomationAdapter adapter, string method) =>
        HiddenMethod(adapter.GetType(), method).CreateDelegate<Func<AppSettings, T>>(adapter);

    private static AppSettings DummySettings(TestArea area) => new()
    {
        BetterGiPath = area.File(Path.Combine("BetterGI", "OfflineBench-BetterGI.exe")),
        MaaPath = area.File(Path.Combine("MAA", "OfflineBench-MAA.exe")),
        MaaEndPath = area.File(Path.Combine("MaaEnd", "OfflineBench-MaaEnd.exe"))
    };

    private static async Task<Result> ProcessChecksAsync()
    {
        using var area = TestArea.Create();
        var settings = DummySettings(area);
        foreach (var path in new[] { settings.BetterGiPath, settings.MaaPath, settings.MaaEndPath })
            WriteText(path, "Offline fixture");
        var adapters = CreateAdapters();

        return await RunSamplesAsync("ProcessCheck_Batch3Tools", 30, "3-tool batch", 1, _ =>
        {
            var running = 0;
            var measurement = Measurement.Start(processWide: false);
            foreach (var adapter in adapters)
                if (adapter.IsProcessRunning(settings)) running++;
            var sample = measurement.Finish();
            Check(running == 0, "A configured or default tool process is running.");
            return Task.FromResult(sample);
        }, "One BetterGI, MAA and MaaEnd check per sample.");
    }

    private static async Task<Result> ConfigDiscoveryAsync()
    {
        using var area = TestArea.Create();
        var settings = DummySettings(area);
        settings.BetterGiMode = "ScriptGroups";
        settings.BetterGiProfile = "Daily;Weekly";
        settings.MaaProfile = "Profile00";
        settings.MaaEndInstance = "Daily";
        foreach (var path in new[] { settings.BetterGiPath, settings.MaaPath, settings.MaaEndPath })
            WriteText(path, "Offline fixture");

        WriteText(area.File("BetterGI/User/config.json"), """{"AutoUpdate":false,"CaptureMode":"WindowsGraphicsCapture"}""");
        WriteText(area.File("BetterGI/User/ScriptGroup/Daily.json"),
            """{"Name":"Daily","Projects":[{"Name":"Collect","Type":"Javascript","FolderName":"Collect","Enabled":true}]}""");
        WriteText(area.File("BetterGI/User/ScriptGroup/Weekly.json"),
            """{"Name":"Weekly","Projects":[{"Name":"Domain","Type":"Pathing","Enabled":true}]}""");
        WriteText(area.File("BetterGI/User/JsScript/Collect/manifest.json"), """{"name":"Collect","version":"1.0.0"}""");
        var profiles = Enumerable.Range(0, 6).ToDictionary(i => $"Profile{i:D2}", _ => new
        {
            Gui = new { StartUpSettings = new { RunDirectly = true }, PostActions = "ExitSelf" }
        });
        WriteText(area.File("MAA/config/gui.new.json"), JsonSerializer.Serialize(new { Configurations = profiles }));
        WriteText(area.File("MaaEnd/config/mxu-MaaEnd.json"), """
            {"instances":[{"name":"Daily","controllerName":"ADB","tasks":[
              {"taskName":"__MXU_KILLPROC__","enabled":true,
               "optionValues":{"__MXU_KILLPROC_SELF_OPTION__":{"value":true}}}
            ]},{"name":"Weekly","tasks":[]}]}
            """);
        var labels = new Dictionary<string, string>();
        for (var i = 0; i < 100; i++)
        {
            var id = $"Task{i:D3}";
            labels[id] = $"Localized task {i:D3}";
            WriteText(area.File($"MaaEnd/tasks/Task{i:D3}.json"),
                JsonSerializer.Serialize(new { task = new[] { new { entry = id, label = "$" + id } } }));
        }
        WriteText(area.File("MaaEnd/locales/interface/zh_cn.json"), JsonSerializer.Serialize(labels));

        var adapters = CreateAdapters();
        var create = adapters.Select(adapter => BindAdapter<Func<string, LogObservation>>(adapter, "CreateLogObserver")).ToArray();
        var policy = adapters.Select(adapter => BindAdapter<CompletionFinalizationPolicy>(adapter, "GetCompletionFinalizationPolicy")).ToArray();
        return await RunSamplesAsync("ConfigDiscovery_And_MaaEndObserverInit", 24, "3-tool cycle", 1, _ =>
        {
            var measurement = Measurement.Start(processWide: false);
            var betterGiValidation = adapters[0].Validate(settings);
            var maaValidation = adapters[1].Validate(settings);
            var maaEndValidation = adapters[2].Validate(settings);
            var betterGi = create[0](settings);
            var maa = create[1](settings);
            var maaEnd = create[2](settings);
            var betterGiPolicy = policy[0](settings);
            var maaPolicy = policy[1](settings);
            var maaEndPolicy = policy[2](settings);
            var groups = ToolDiscoveryService.DiscoverBetterGiProfiles(settings.BetterGiPath, settings.BetterGiMode);
            var configurations = ToolDiscoveryService.DiscoverMaaProfiles(settings.MaaPath);
            var instances = ToolDiscoveryService.DiscoverMaaEndInstances(settings.MaaEndPath);
            var sample = measurement.Finish();

            Check(betterGiValidation.IsValid, string.Join(", ", betterGiValidation.Issues));
            Check(maaValidation.IsValid, string.Join(", ", maaValidation.Issues));
            Check(maaEndValidation.IsValid, string.Join(", ", maaEndValidation.Issues));
            Check(groups is DiscoveryOutcome.Success { Candidates: ["Daily", "Weekly"] }
                && configurations is DiscoveryOutcome.Success { Candidates: { Count: 6 } names }
                && names.Contains(settings.MaaProfile)
                && instances is DiscoveryOutcome.Success { Candidates: ["Daily", "Weekly"] }, "Unexpected discovered profiles.");
            Check(betterGiPolicy == CompletionFinalizationPolicy.CompleteOnEvidence
                && maaPolicy == CompletionFinalizationPolicy.RequireProcessExit
                && maaEndPolicy == CompletionFinalizationPolicy.RequireProcessExit, "Unexpected finalization policies.");
            Check(!betterGi("配置组 Daily 执行结束").RunCompleted && betterGi("配置组 Weekly 执行结束").RunCompleted
                && maa(CompletionLines[1]).RunCompleted && maaEnd(CompletionLines[2]).RunCompleted
                && maaEnd("""[Px4321] [msg=Tasker.Task.Failed] [details={"task_id":99,"entry":"Task099"}]""")
                    .InternalErrorDetail == labels["Task099"], "Observers did not recognize completion or the localized task.");
            return Task.FromResult(sample);
        }, "2 BetterGI groups, 6 MAA profiles, 2 MaaEnd instances and 100 localized tasks.");
    }

    private static void WriteText(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    private static async Task<Result> ResourceUpdateAsync()
    {
        const int fileCount = 500;
        const string oldVersion = "2026-01-14 12:00:00.000";
        const string newVersion = "2026-01-15 12:00:00.000";
        const string commit = "0123456789abcdef0123456789abcdef01234567";
        string[] requiredFiles = ["battle_data.json", "infrast.json", "item_index.json", "recruitment.json", "stages.json"];
        var random = new Random(FixtureSeed);
        var files = new (string RelativePath, byte[] Target, byte[] Staged)[fileCount];
        for (var i = 0; i < requiredFiles.Length; i++)
        {
            var contents = JsonSerializer.SerializeToUtf8Bytes(new { fixture = requiredFiles[i], entries = Array.Empty<string>() });
            files[i] = (requiredFiles[i], contents, contents);
        }
        for (var i = requiredFiles.Length; i < fileCount - 1; i++)
        {
            var folders = Enumerable.Range(0, 1 + i % 6).Select(depth => $"section-{(i + depth) % 7}");
            var relative = string.Join('/', folders.Append($"asset-{i:D3}.bin"));
            var staged = new byte[random.Next(2048, 8193)];
            random.NextBytes(staged);
            var target = staged;
            if (i % 5 == 0)
            {
                target = (byte[])staged.Clone();
                target[0] ^= 1;
            }
            files[i] = (relative, target, staged);
        }
        files[^1] = ("version.json", VersionBytes(oldVersion), VersionBytes(newVersion));
        static byte[] VersionBytes(string value) => JsonSerializer.SerializeToUtf8Bytes(new { last_updated = value });

        var manifest = files.Select(file => new ResourceModule.ResourceManifestEntry(
            file.RelativePath, Convert.ToHexString(SHA256.HashData(file.Staged)), file.Staged.Length)).ToArray();
        var expectedChanges = files.Where(file => !ReferenceEquals(file.Target, file.Staged))
            .ToDictionary(file => file.RelativePath, file => Convert.ToHexString(SHA256.HashData(file.Target)));
        var resolve = HiddenMethod(typeof(ResourceModule), "ResolveLayout");
        var hashManifest = HiddenMethod(typeof(ResourceModule), "ComputeManifestHash");
        var findChanges = HiddenMethod(typeof(ResourceModule), "FindChangedResourceFilesAsync");
        var prepare = HiddenMethod(typeof(ResourceModule), "PrepareSnapshotAsync");
        var deploy = HiddenMethod(typeof(ResourceModule), "DeployAsync");
        var verify = HiddenMethod(typeof(ResourceModule), "VerifyTargetAsync");
        var loadSnapshot = HiddenMethod(typeof(ResourceModule), "LoadSnapshotAsync");
        var manifestHash = (string)hashManifest.Invoke(null, [commit, newVersion, manifest])!;

        return await RunSamplesAsync("MaaResource_DiffSnapshotVerify_500Files", 6, "resource cycle", 1, async _ =>
        {
            using var area = TestArea.Create();
            var module = new ResourceModule(appDataRoot: area.File("data"));
            var executable = area.File("installation/MAA.exe");
            WriteText(executable, "Offline fixture");
            var targetRoot = area.File("installation/resource");
            Directory.CreateDirectory(targetRoot);
            var layout = resolve.Invoke(module, [executable])!;
            var transactionId = Guid.NewGuid().ToString("N");
            var staging = Path.Combine(LayoutPath("StagingRoot"), transactionId);
            var payload = Path.Combine(staging, "payload");
            var rollback = LayoutPath("RollbackRoot");
            var candidate = Path.Combine(rollback, $"candidate-{transactionId}");
            var transaction = new ResourceModule.MaaResourceTransaction
            {
                TransactionId = transactionId,
                InstallationRoot = LayoutPath("InstallationRoot"),
                InstallationKey = LayoutPath("InstallationKey"),
                TargetCommit = commit,
                TargetVersion = newVersion,
                ManifestSha256 = manifestHash,
                TargetManifest = manifest,
                StagingRoot = staging,
                PayloadRoot = payload,
                CandidateSnapshotPath = candidate,
                RetiredSnapshotPath = Path.Combine(rollback, $"retired-{transactionId}"),
                SnapshotPath = candidate,
                StartedAt = FixtureTime
            };
            string LayoutPath(string property) => (string)layout.GetType().GetProperty(property)!.GetValue(layout)!;

            foreach (var file in files)
            {
                WriteResource(targetRoot, file.RelativePath, file.Target);
                WriteResource(payload, file.RelativePath, file.Staged);
            }
            using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            object?[] transactionArgs = [layout, transaction, cancel.Token];
            object?[] diffArgs = [layout, manifest, cancel.Token];
            var measurement = Measurement.Start(processWide: true);
            transaction.ChangedManifest = await (Task<IReadOnlyList<ResourceModule.ResourceManifestEntry>>)findChanges.Invoke(null, diffArgs)!;
            await (Task)prepare.Invoke(module, transactionArgs)!;
            var diffAndSnapshot = measurement.Finish();

            // Prepare the post-deployment target using the production, local-only writer.
            await (Task)deploy.Invoke(module, [layout, transaction])!;
            measurement = Measurement.Start(processWide: true);
            await (Task)verify.Invoke(module, transactionArgs)!;
            var verification = measurement.Finish();
            var snapshot = await (Task<ResourceModule.MaaResourceSnapshot>)loadSnapshot.Invoke(
                module, [candidate, cancel.Token])!;
            Check(transaction.Phase == ResourceModule.MaaResourceTransactionPhase.Prepared
                && snapshot.Entries.Count == expectedChanges.Count
                && snapshot.Entries.Select(entry => entry.RelativePath).ToHashSet().SetEquals(expectedChanges.Keys)
                && snapshot.Entries.All(entry => entry.Existed && entry.Sha256 == expectedChanges[entry.RelativePath]),
                "The production snapshot did not capture the expected changed files.");
            return diffAndSnapshot.Add(verification);
        }, $"500 manifest entries, {expectedChanges.Count} changed. Local deployment runs between the timed phases.");
    }

    private static void WriteResource(string root, string relative, byte[] bytes)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static async Task<Result> UnchangedUpdateAsync()
    {
        using var area = TestArea.Create();
        var executable = area.File("OfflineBench-Updater.exe");
        var payload = area.File("OfflineBench-Payload.bin");
        var version = area.File("version.txt");
        var bytes = new byte[10 * 1024 * 1024];
        var random = new Random(FixtureSeed);
        foreach (var path in new[] { executable, payload })
        {
            random.NextBytes(bytes);
            File.WriteAllBytes(path, bytes);
        }
        File.WriteAllText(version, "1.0.0");
        var settings = new AppSettings { MaaPath = executable };
        var parse = HiddenMethod(typeof(ToolUpdateProviderBase), "TryParseComparableVersion");
        object?[] versionArgs = ["2.0.0", null];
        Check((bool)parse.Invoke(null, versionArgs)!, "The target version could not be parsed.");
        var wait = HiddenMethod(typeof(ToolUpdateProviderBase), "WaitForTargetFingerprintAsync");

        return await RunSamplesAsync("ToolUpdateWait_UnchangedVersion", 12, "poll", 2, async _ =>
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var provider = new OfflineUpdateProvider(payload, version, cancel);
            object?[] parameters = [settings, versionArgs[1], DateTimeOffset.UtcNow, null, cancel.Token, null];
            var measurement = Measurement.Start(processWide: true);
            var polling = (Task<ToolVersionFingerprint?>)wait.Invoke(provider, parameters)!;
            try
            {
                await polling;
            }
            catch (OperationCanceledException) when (provider.EndedAfterSecondPoll)
            {
                // Cancellation is requested at the production loop's process check after poll two.
            }
            var sample = measurement.Finish();
            Check(polling.IsCanceled && provider.EndedAfterSecondPoll && provider.VersionReads == 2
                && provider.LastVersion == "1.0.0", "The unchanged-version loop did not complete two fingerprint polls.");
            return sample;
        }, "Two 20 MiB fingerprint polls per sample, including the real one-second delay.");
    }

    private static async Task<Result> PipeRoundtripAsync()
    {
        const int roundtrips = 50;
        var name = "GachaOps-OfflineBench-" + Guid.NewGuid().ToString("N");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var received = new ConcurrentQueue<ScheduledRequest>();
        var errors = new ConcurrentQueue<Exception>();
        var listener = ScheduledInstancePipe.ListenAsync(name, received.Enqueue, cancel.Token, errors.Enqueue);
        try
        {
            return await RunSamplesAsync("ScheduledPipe_Roundtrip", 12, "roundtrip", roundtrips, async index =>
            {
                var requests = Enumerable.Range(0, roundtrips).Select(i =>
                    new ScheduledRequest("08:17", false, FixtureTime.AddSeconds(index * roundtrips + i))).ToArray();
                var measurement = Measurement.Start(processWide: true);
                for (var i = 0; i < requests.Length; i++)
                {
                    if (!await ScheduledInstancePipe.ForwardAsync(name, requests[i], cancel.Token))
                    {
                        errors.TryPeek(out var listenerError);
                        throw new InvalidOperationException(
                            $"No pipe acknowledgement in trial {index + 1}, roundtrip {i + 1} ({received.Count} requests received).",
                            listenerError);
                    }
                }
                var sample = measurement.Finish();
                foreach (var request in requests)
                    Check(received.TryDequeue(out var actual) && actual == request, "Pipe request lost, changed or reordered.");
                Check(received.IsEmpty && errors.IsEmpty, "Unexpected pipe traffic or a listener error.");
                return sample;
            }, "50 serial forwards with payload and acknowledgement verified.");
        }
        finally
        {
            await cancel.CancelAsync();
            await listener;
        }
    }

    private static MethodInfo HiddenMethod(Type declaringType, string name) =>
        declaringType.GetMethod(name, Hidden) ?? throw new MissingMethodException(declaringType.FullName, name);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<Result> RunSamplesAsync(string name, int count, string unit, int operations,
        Func<int, Task<Sample>> run, string notes)
    {
        const int warmups = 2;
        for (var i = 0; i < warmups; i++)
            await run(i);
        var samples = new Sample[count];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = await run(i + warmups);
        var milliseconds = samples.Select(sample => sample.Milliseconds).Order().ToArray();
        var mean = milliseconds.Average();
        double Percentile(double fraction) => milliseconds[(int)Math.Ceiling(count * fraction) - 1];
        return new Result(name, count, unit, Percentile(0.50), Percentile(0.95), mean, operations * 1000d / mean,
            samples.Average(sample => sample.Allocated), samples.Sum(sample => sample.Gen0),
            samples.Sum(sample => sample.Gen1), samples.Sum(sample => sample.Gen2), notes);
    }

    private static void WriteReport(IReadOnlyList<Result> results, DateTimeOffset timestamp, string? output)
    {
        var width = Math.Max("Scenario".Length, results.Max(result => result.Name.Length));
        Console.WriteLine($"| {"Scenario".PadRight(width)} | Samples |   P50 (ms) |   P95 (ms) |  Mean (ms) |      Ops/s |   Alloc/Sample |    Gen0/1/2 | Notes |");
        Console.WriteLine($"| {new string('-', width)} | ------: | ---------: | ---------: | ---------: | ---------: | -------------: | ----------: | ----- |");
        foreach (var result in results)
        {
            var gc = $"{result.Gen0}/{result.Gen1}/{result.Gen2}";
            Console.WriteLine(FormattableString.Invariant(
                $"| {result.Name.PadRight(width)} | {result.Samples,7} | {result.P50Ms,10:F3} | {result.P95Ms,10:F3} | {result.MeanMs,10:F3} | {result.OpsPerSec,10:F2} | {result.AllocatedBytesPerSample,14:N0} | {gc,11} | {result.Notes} |"));
        }

        var version = typeof(HistoryStore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var revision = version?.Split('+').Last();
        var json = JsonSerializer.Serialize(new
        {
            Metadata = new
            {
                DotnetVersion = Environment.Version.ToString(),
                OS = RuntimeInformation.OSDescription,
                Timestamp = timestamp,
                Commit = revision is { Length: 40 } && revision.All(Uri.IsHexDigit) ? revision : null,
                PercentileMethod = "Nearest rank"
            },
            Results = results
        }, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine("=== PERF_JSON_START ===");
        Console.WriteLine(json);
        Console.WriteLine("=== PERF_JSON_END ===");
        if (output is not null) File.WriteAllText(output, json);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => FixtureTime;
    }

    private sealed class OfflineUpdateProvider(string payload, string version, CancellationTokenSource stop)
        : ToolUpdateProviderBase(new NoNetworkReleaseClient())
    {
        public override ToolId Id => ToolId.Maa;
        public override string DisplayName => "Offline benchmark fixture";
        protected override string Repository => throw new NotSupportedException();
        public int VersionReads { get; private set; }
        public string? LastVersion { get; private set; }
        public bool EndedAfterSecondPoll { get; private set; }

        protected override string GetExecutablePath(AppSettings settings) => settings.MaaPath;
        protected override IReadOnlyList<string> GetFingerprintPaths(AppSettings settings) => [settings.MaaPath, payload];
        protected override string ReadVersion(AppSettings settings)
        {
            VersionReads++;
            return LastVersion = File.ReadAllText(version);
        }

        protected override IReadOnlyList<string> GetRelatedProcessPaths(AppSettings settings)
        {
            if (VersionReads == 2)
            {
                EndedAfterSecondPoll = !stop.IsCancellationRequested;
                stop.Cancel();
            }
            return [settings.MaaPath];
        }

        public override ProcessStartInfo BuildUpdateStartInfo(AppSettings settings) => throw new NotSupportedException();
    }

    private sealed class NoNetworkReleaseClient : IGitHubReleaseClient
    {
        public Task<string> GetLatestVersionAsync(string repository, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private readonly record struct Measurement(bool ProcessWide, long Allocated, int Gen0, int Gen1, int Gen2, long Timestamp)
    {
        public static Measurement Start(bool processWide) =>
            new(processWide, AllocatedBytes(processWide), GC.CollectionCount(0), GC.CollectionCount(1),
                GC.CollectionCount(2), Stopwatch.GetTimestamp());

        public Sample Finish(long? started = null, long? ended = null)
        {
            var elapsed = Stopwatch.GetElapsedTime(started ?? Timestamp, ended ?? Stopwatch.GetTimestamp());
            return new Sample(elapsed.TotalMilliseconds, AllocatedBytes(ProcessWide) - Allocated,
                GC.CollectionCount(0) - Gen0, GC.CollectionCount(1) - Gen1, GC.CollectionCount(2) - Gen2);
        }

        private static long AllocatedBytes(bool processWide) =>
            processWide ? GC.GetTotalAllocatedBytes(precise: true) : GC.GetAllocatedBytesForCurrentThread();
    }

    private readonly record struct Sample(double Milliseconds, long Allocated, int Gen0, int Gen1, int Gen2)
    {
        public Sample Add(Sample other) =>
            new(Milliseconds + other.Milliseconds, Allocated + other.Allocated,
                Gen0 + other.Gen0, Gen1 + other.Gen1, Gen2 + other.Gen2);
    }

    private sealed record Result(string Name, int Samples, string UnitLabel, double P50Ms, double P95Ms, double MeanMs,
        double OpsPerSec, double AllocatedBytesPerSample, int Gen0, int Gen1, int Gen2, string Notes);
}
