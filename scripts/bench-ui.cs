#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property OutputType=Exe
#:property AssemblyName=GachaOps.PageScroll.Tests
#:property PublishAot=false
#:property PublishTrimmed=false
#:property Nullable=enable
#:property ImplicitUsings=enable
#:property TreatWarningsAsErrors=true
#:property Deterministic=true
#:project ../src/GachaOps.App/GachaOps.App.csproj

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GachaOps.App;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

internal static class UiBenchmarks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    public static int Main(string[] args)
    {
        string? output = null;
        switch (args)
        {
            case []:
                break;
            case ["--out" or "--perf-out", var path] when !string.IsNullOrWhiteSpace(path)
                && !path.StartsWith("--", StringComparison.Ordinal):
                output = path;
                break;
            default:
                Console.Error.WriteLine("Usage: bench-ui.cs [--out <path> | --perf-out <path>]");
                return 2;
        }

        Console.OutputEncoding = Encoding.UTF8;
        var dispatcher = Dispatcher.CurrentDispatcher;
        DispatcherOperation? startup = null;
        DispatcherHookEventHandler captureStartup = (_, e) =>
        {
            if (e.Operation.Priority == DispatcherPriority.Send) startup = e.Operation;
        };
        dispatcher.Hooks.OperationPosted += captureStartup;
        App app;
        try { app = new App(); }
        finally { dispatcher.Hooks.OperationPosted -= captureStartup; }
        Check(startup is not null && startup.Abort(), "Unable to abort application startup before entering the dispatcher.");
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

        var timestamp = DateTimeOffset.UtcNow;
        var run = RunAsync();
        var frame = new DispatcherFrame();
        run.GetAwaiter().OnCompleted(() => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        try
        {
            WriteReport(run.GetAwaiter().GetResult(), timestamp, output);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task<Result[]> RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("GachaOpsUiBench-").FullName;
        var history = new HistoryStore(root);
        var historyDirectory = Path.GetDirectoryName(history.HistoryPath)!;
        var iconPath = Path.Combine(root, "BenchIcon.exe");
        try
        {
            var settings = new AppSettings
            {
                WorkflowTasks = Enum.GetValues<ToolId>().Select(tool => new WorkflowTaskSetting { ToolId = tool }).ToList()
            };
            var window = new MainWindow(settings, root, (_, _) => Task.CompletedTask,
                _ => throw new InvalidOperationException("The UI benchmark must never register scheduled tasks."));
            Field<DispatcherTimer>(window, "_durationTimer").Stop();
            var content = (Grid)window.Content;
            window.Content = null;
            using var host = new HwndSource(new HwndSourceParameters("GachaOps Offline UI Benchmarks")
            {
                WindowStyle = 0x800000,
                PositionX = -16000,
                PositionY = -16000,
                Width = 1140,
                Height = 650
            });
            host.RootVisual = content;
            await DrainAndLayoutAsync(window, content);

            return
            [
                await LiveLogAsync(window, content, expanded: false),
                await LiveLogAsync(window, content, expanded: true),
                await HistoryAsync(window, content, history),
                await StatusAsync(window, content),
                await IconsAsync(iconPath, Path.Combine(root, "Missing.exe"))
            ];
        }
        finally
        {
            if (File.Exists(iconPath)) File.Delete(iconPath);
            if (File.Exists(history.HistoryPath)) File.Delete(history.HistoryPath);
            if (Directory.Exists(historyDirectory)) Directory.Delete(historyDirectory);
            Directory.Delete(root);
        }
    }

    private static async Task<Result> LiveLogAsync(MainWindow window, Grid content, bool expanded)
    {
        var expander = Control<Expander>(window, "TechnicalLogExpander");
        var log = Control<TextBox>(window, "LiveLogTextBox");
        var queue = Bind<Action<ToolId, string>>(window, "QueueLogLine");
        var reset = Bind<Action>(window, "ResetLiveLog");
        var pending = Field<Queue<string>>(window, "_pendingLogLines");
        var displayed = Field<Queue<string>>(window, "_displayedLogLines");
        var lineCount = expanded ? 3000 : 20_000;
        var name = expanded ? "UI_LiveLog_Burst_Expanded" : "UI_LiveLog_Burst_Collapsed";
        var longDetail = new string('x', 1700);
        var lines = Enumerable.Range(0, lineCount).Select(i =>
            $"bench-line-{i:D5} Frame recognized {((expanded && i >= 1500) ? longDetail : "status=ok")}").ToArray();
        var last = $"bench-line-{lineCount - 1:D5}";
        expander.IsExpanded = expanded;
        await DrainAndLayoutAsync(window, content);
        if (expanded)
        {
            // The detached visual tree never raises MainWindow.Loaded. Settle the reveal before sampling.
            var site = (Border)expander.Template.FindName("ExpandSite", expander);
            site.MaxHeight = double.PositiveInfinity;
            site.Opacity = 1;
            site.RenderTransform = Transform.Identity;
            await DrainAndLayoutAsync(window, content);
            Check(log.ActualHeight > 0, "The expanded log did not receive layout.");
        }

        return await RunSamplesAsync(name, 6, "line", lineCount, async () =>
        {
            reset();
            await DrainAndLayoutAsync(window, content);
            Check(expander.IsExpanded == expanded && pending.Count == 0 && displayed.Count == 0, "Incorrect initial log state.");
            var batchSize = expanded ? 500 : lineCount;
            var shortLineTrimmed = !expanded;
            var measurement = Measurement.Start();
            for (var first = 0; first < lines.Length; first += batchSize)
            {
                for (var i = first; i < first + batchSize; i++)
                    queue(ToolId.Maa, lines[i]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (expanded && first + batchSize == 1500)
                    shortLineTrimmed = displayed.Count is > 0 and <= 500
                        && !displayed.Peek().Contains("bench-line-00000", StringComparison.Ordinal);
            }
            await DrainAndLayoutAsync(window, content);
            var sample = measurement.Finish();

            var text = log.Text;
            Check(pending.Count == 0 && displayed.Count is > 0 and <= 500 && shortLineTrimmed
                && text.Length <= 512 * 1024 && (!expanded || displayed.Count < 400)
                && text.Contains(last, StringComparison.Ordinal) && !text.Contains("bench-line-00000", StringComparison.Ordinal),
                "The live log did not drain and retain the newest lines within both display limits.");
            return sample;
        }, expanded ? "3,000 lines in 500-line batches. Exercises both line and character trimming."
            : "Single 20,000-line burst. Includes pending-queue overload and dispatcher drain.");
    }

    private static async Task<Result> HistoryAsync(MainWindow window, Grid content, HistoryStore store)
    {
        const int count = 500;
        var timestamp = DateTimeOffset.UtcNow.AddDays(-1);
        var records = Enumerable.Range(0, count).Select(i =>
        {
            var failed = i % 10 == 0;
            return new RunRecord
            {
                Id = new Guid(i + 1, 0, 0, new byte[8]),
                ToolId = ToolId.Maa,
                ToolName = "MAA",
                State = failed ? RunState.Failed : RunState.Succeeded,
                StartedAt = timestamp.AddMinutes(i),
                EndedAt = timestamp.AddMinutes(i).AddSeconds(12),
                Message = failed ? "Daily stage failed\nScreenshot template was unavailable\nRetry limit exceeded" : "任务已完成。",
                ExitCode = failed ? 1 : 0,
                LogExcerpt = failed ? ["Starting daily task", "Template unavailable", "Retry limit exceeded"] : []
            };
        }).ToArray();
        var expectedIds = records.Reverse().Select(record => record.Id).ToArray();
        var options = new JsonSerializerOptions();
        options.Converters.Add(new JsonStringEnumConverter());
        Directory.CreateDirectory(Path.GetDirectoryName(store.HistoryPath)!);
        File.WriteAllLines(store.HistoryPath, records.Select(record => JsonSerializer.Serialize(record, options)));

        var tabs = Control<TabControl>(window, "MainTabControl");
        var grid = Control<DataGrid>(window, "HistoryGrid");
        var refresh = Bind<Func<Task<bool>>>(window, "RefreshHistoryAsync");
        tabs.SelectedIndex = 1;
        await DrainAndLayoutAsync(window, content);

        return await RunSamplesAsync("UI_HistoryRefresh_500Rows", 12, "row", count, async () =>
        {
            var measurement = Measurement.Start();
            var refreshed = await refresh();
            await DrainAndLayoutAsync(window, content);
            var sample = measurement.Finish();

            Check(refreshed && grid.Items.Count == count, "The history grid did not show 500 rows.");
            var recordProperty = grid.Items[0].GetType().GetProperty("Record")!;
            var actual = grid.Items.Cast<object>().Select(row => (RunRecord)recordProperty.GetValue(row)!).ToArray();
            Check(actual.Select(record => record.Id).SequenceEqual(expectedIds)
                && actual.Count(record => record.State == RunState.Succeeded) == 450
                && actual.Count(record => record.State == RunState.Failed
                    && record.Message.Contains('\n') && record.LogExcerpt.Count == 3) == 50,
                "The history refresh lost record order, outcomes or failure details.");
            return sample;
        }, "500 rows. 450 succeeded and 50 failed with multiline details. Includes WPF layout.");
    }

    private static async Task<Result> StatusAsync(MainWindow window, Grid content)
    {
        const int iterations = 10_000;
        var tabs = Control<TabControl>(window, "MainTabControl");
        var activity = Control<ListBox>(window, "ActivityListBox");
        var footer = Control<TextBlock>(window, "FooterText");
        var row = Field<WorkflowTaskCoordinator>(window, "_workflow").Rows.Single(row => row.ToolId == ToolId.Maa);
        var addActivity = Bind<Action<ToolStatusUpdate>>(window, "AddActivity");
        var setFooter = Bind<Action<string, Color>>(window, "SetFooter");
        var now = DateTimeOffset.UtcNow;
        ToolStatusUpdate[] updates =
        [
            new(ToolId.Maa, RunState.Queued, "Waiting for MAA", Channel: 1),
            new(ToolId.Maa, RunState.Running, "MAA stage started", now, Channel: 1),
            new(ToolId.Maa, RunState.Succeeded, "MAA stage succeeded", Channel: 1),
            new(ToolId.Maa, RunState.Failed, "MAA stage failed", Channel: 1)
        ];
        var colors = updates.Select(update => RunStatePresentation.StateAccentColor(update.State)).ToArray();
        var last = updates[^1];
        tabs.SelectedIndex = 0;
        await DrainAndLayoutAsync(window, content);

        return await RunSamplesAsync("UI_StatusApply_10k", 12, "status update", iterations, async () =>
        {
            ((IList)activity.ItemsSource).Clear();
            row.ApplyStatus(new ToolStatusUpdate(ToolId.Maa, RunState.Idle, ""));
            await DrainAndLayoutAsync(window, content);
            var measurement = Measurement.Start();
            for (var i = 0; i < iterations; i++)
            {
                var index = i % updates.Length;
                var update = updates[index];
                row.ApplyStatus(update);
                addActivity(update);
                setFooter(update.Message, colors[index]);
            }
            await DrainAndLayoutAsync(window, content);
            var sample = measurement.Finish();

            Check(row.Status == RunStatePresentation.StateName(last) && !row.IsRunning && !row.IsQueued
                && footer.Text == last.Message && activity.Items.Count == 100, "Status, footer or bounded activity failed to update.");
            var latest = activity.Items[^1];
            Check(Equals(latest.GetType().GetProperty("Message")!.GetValue(latest), RunStatePresentation.ActivityMessage(last)),
                "The final activity item does not correspond to the last status.");
            return sample;
        }, "10,000 status, activity and footer updates with dispatcher drain and layout.");
    }

    private static Task<Result> IconsAsync(string existingPath, string missingPath)
    {
        const int lookups = 1000;
        File.WriteAllBytes(existingPath, File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        var paths = Enumerable.Range(0, lookups).Select(i => i % 2 == 0 ? existingPath : missingPath).ToArray();
        var images = new ImageSource?[lookups];

        return RunSamplesAsync("UI_ToolIconLoader_1k", 20, "lookup", lookups, () =>
        {
            var measurement = Measurement.Start();
            for (var i = 0; i < paths.Length; i++)
                images[i] = ToolIconLoader.Load(paths[i]);
            var sample = measurement.Finish();

            for (var i = 0; i < images.Length; i += 2)
                Check(images[i] is { IsFrozen: true } && images[i + 1] is null,
                    "PE icon extraction failed or the missing file returned an icon.");
            return Task.FromResult(sample);
        }, "500 warm existing-file lookups and 500 missing-file lookups per sample.");
    }

    private static async Task DrainAndLayoutAsync(MainWindow window, Grid content)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        content.UpdateLayout();
    }

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidOperationException($"Missing control {name}.");

    private static T Field<T>(MainWindow window, string name) =>
        (T)(typeof(MainWindow).GetField(name, PrivateInstance)?.GetValue(window)
            ?? throw new MissingFieldException(typeof(MainWindow).FullName, name));

    private static T Bind<T>(MainWindow window, string name) where T : Delegate =>
        (typeof(MainWindow).GetMethod(name, PrivateInstance)
            ?? throw new MissingMethodException(typeof(MainWindow).FullName, name)).CreateDelegate<T>(window);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<Result> RunSamplesAsync(string name, int count, string unit, int operations,
        Func<Task<Sample>> run, string notes)
    {
        try
        {
            for (var i = 0; i < 2; i++)
                await run();
            var samples = new Sample[count];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = await run();
            var milliseconds = samples.Select(sample => sample.Milliseconds).Order().ToArray();
            var mean = milliseconds.Average();
            double Percentile(double fraction) => milliseconds[(int)Math.Ceiling(count * fraction) - 1];
            return new Result(name, count, unit, Percentile(0.50), Percentile(0.95), mean, operations * 1000d / mean,
                samples.Average(sample => sample.Allocated), samples.Sum(sample => sample.Gen0),
                samples.Sum(sample => sample.Gen1), samples.Sum(sample => sample.Gen2), notes);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"Benchmark {name} failed.", error);
        }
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

        var version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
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

    private readonly record struct Measurement(long Allocated, int Gen0, int Gen1, int Gen2, long Timestamp)
    {
        public static Measurement Start() =>
            new(GC.GetTotalAllocatedBytes(precise: true), GC.CollectionCount(0), GC.CollectionCount(1),
                GC.CollectionCount(2), Stopwatch.GetTimestamp());

        public Sample Finish() =>
            new(Stopwatch.GetElapsedTime(Timestamp).TotalMilliseconds, GC.GetTotalAllocatedBytes(precise: true) - Allocated,
                GC.CollectionCount(0) - Gen0, GC.CollectionCount(1) - Gen1, GC.CollectionCount(2) - Gen2);
    }

    private readonly record struct Sample(double Milliseconds, long Allocated, int Gen0, int Gen1, int Gen2);

    private sealed record Result(string Name, int Samples, string UnitLabel, double P50Ms, double P95Ms, double MeanMs,
        double OpsPerSec, double AllocatedBytesPerSample, int Gen0, int Gen1, int Gen2, string Notes);
}
