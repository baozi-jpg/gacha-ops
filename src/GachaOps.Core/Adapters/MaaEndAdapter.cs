using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.Core.Adapters;

public sealed class MaaEndAdapter : ProcessAutomationAdapter
{
    public MaaEndAdapter(LogMonitor? logMonitor = null)
        : base(logMonitor)
    {
    }

    public override ToolId Id => ToolId.MaaEnd;

    public override string DisplayName => ToolCatalog.Get(Id).DisplayName;

    protected override string GetExecutablePath(AppSettings settings) => settings.MaaEndPath;

    protected override LogSource GetLogSource(AppSettings settings)
    {
        var root = Path.GetDirectoryName(settings.MaaEndPath) ?? string.Empty;
        return new LogSource(
            Path.Combine(root, "debug"),
            "*.log",
            IncludeSubdirectories: true,
            FollowRotatedFiles: true);
    }

    protected override void AddArguments(ProcessStartInfo startInfo, AppSettings settings)
    {
        startInfo.ArgumentList.Add("--autostart");
        startInfo.ArgumentList.Add("--instance");
        startInfo.ArgumentList.Add(settings.MaaEndInstance);
    }

    protected override Func<string, LogObservation> CreateLogObserver(AppSettings settings)
    {
        var taskLabels = MaaEndTaskLabelResolver.Load(settings.MaaEndPath);
        return line => ObserveLogLine(line, taskLabels);
    }

    private static LogObservation ObserveLogLine(
        string line,
        IReadOnlyDictionary<string, string> taskLabels)
    {
        var completedWithErrors = line.Contains("kind: tasks-failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("kind: tasks-error", StringComparison.OrdinalIgnoreCase);
        var runCompleted = completedWithErrors
            || line.Contains("kind: tasks-completed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("自动执行任务完成，关闭自身", StringComparison.Ordinal)
            || IsCurrentSelfStopCompletion(line);
        // MaaEnd retries a timed-out connection before deciding whether the run can start.
        var connectionRetry = line.Contains("连接失败，第 ", StringComparison.Ordinal)
            && line.TrimEnd().EndsWith(" 次重试...", StringComparison.Ordinal);
        var blockingFailure = line.Contains("连接失败", StringComparison.Ordinal) && !connectionRetry;
        var startedWorkItemId = GetTaskEventId(line, "msg=Tasker.Task.Starting", out _);
        var succeededWorkItemId = GetTaskEventId(line, "msg=Tasker.Task.Succeeded", out _);
        var failedWorkItemId = GetTaskEventId(line, "msg=Tasker.Task.Failed", out var failedEntry);
        var internalErrorDetail = failedWorkItemId is not null && failedEntry is not null
            && taskLabels.TryGetValue(failedEntry, out var label) ? label
            : null;
        return new LogObservation(
            runCompleted,
            completedWithErrors || failedWorkItemId is not null,
            blockingFailure,
            startedWorkItemId,
            succeededWorkItemId,
            failedWorkItemId,
            internalErrorDetail);
    }

    private static bool IsCurrentSelfStopCompletion(string line) =>
        line.Contains("[App] [self-stop#", StringComparison.Ordinal)
        && line.Contains("] 收到停止自身请求", StringComparison.Ordinal);

    protected override CompletionFinalizationPolicy GetCompletionFinalizationPolicy(AppSettings settings) =>
        ToolDiscoveryService.HasEnabledMaaEndSelfExitTask(settings.MaaEndPath, settings.MaaEndInstance)
            ? CompletionFinalizationPolicy.RequireProcessExit
            : CompletionFinalizationPolicy.CompleteOnEvidence;

    protected override void ValidateAdditional(AppSettings settings, ICollection<string> issues)
    {
        if (string.IsNullOrWhiteSpace(settings.MaaEndInstance))
        {
            issues.Add("尚未选择 MaaEnd 实例。");
            return;
        }

        var discovery = ToolDiscoveryService.DiscoverMaaEndInstances(settings.MaaEndPath);
        if (discovery is DiscoveryOutcome.Failure failure)
        {
            issues.Add(failure.Error);
            return;
        }

        var instances = ((DiscoveryOutcome.Success)discovery).Candidates;
        if (!instances.Contains(settings.MaaEndInstance, StringComparer.Ordinal))
        {
            issues.Add($"MaaEnd 实例不存在：{settings.MaaEndInstance}");
        }
    }

    private static string? GetTaskEventId(string line, string eventMarker, out string? entry)
    {
        entry = null;
        var eventStart = line.IndexOf(eventMarker, StringComparison.Ordinal);
        if (eventStart < 0)
        {
            return null;
        }

        const string processMarker = "[Px";
        var processStart = line.LastIndexOf(processMarker, eventStart, StringComparison.Ordinal);
        if (processStart < 0)
        {
            return null;
        }

        var processIdStart = processStart + processMarker.Length;
        var processIdEnd = processIdStart;
        while (processIdEnd < line.Length && char.IsDigit(line[processIdEnd]))
        {
            processIdEnd++;
        }

        if (processIdEnd == processIdStart
            || processIdEnd >= line.Length
            || line[processIdEnd] != ']')
        {
            return null;
        }

        const string marker = "[details=";
        var details = line.IndexOf(marker, eventStart + eventMarker.Length, StringComparison.Ordinal);
        var nextEvent = line.IndexOf("msg=Tasker.Task.", eventStart + eventMarker.Length, StringComparison.Ordinal);
        if (details < 0 || (nextEvent >= 0 && nextEvent < details)) return null;

        var bytes = Encoding.UTF8.GetBytes(line[(details + marker.Length)..]);
        var reader = new Utf8JsonReader(bytes);
        try
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var suffix = bytes.AsSpan((int)reader.BytesConsumed).TrimStart(" \t"u8);
            var root = document.RootElement;
            if (suffix.IsEmpty || suffix[0] != (byte)']' || root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("task_id", out var taskId) || taskId.ValueKind != JsonValueKind.Number) return null;
            var id = taskId.GetRawText();
            if (!id.All(char.IsAsciiDigit)) return null;
            if (root.TryGetProperty("entry", out var name) && name.ValueKind == JsonValueKind.String)
                entry = name.GetString();
            return entry == "MaaTaskerPostStop" ? null : $"Px{line[processIdStart..processIdEnd]}:{id}";
        }
        catch (JsonException) { return null; }
    }
}
