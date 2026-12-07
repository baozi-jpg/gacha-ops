using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.Core.Adapters;

public sealed class MaaEndAdapter : ProcessAutomationAdapter
{
    private const string TaskEventPrefix = "msg=Tasker.Task.";
    private static readonly SearchValues<char> ChineseAnchorChars = SearchValues.Create("自连收");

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
        var executablePath = settings.MaaEndPath;
        var taskLabels = new Lazy<IReadOnlyDictionary<string, string>>(() => MaaEndTaskLabelResolver.Load(executablePath));
        return line => ObserveLogLine(line, taskLabels);
    }

    private static LogObservation ObserveLogLine(
        string line,
        Lazy<IReadOnlyDictionary<string, string>> taskLabels)
    {
        if (line.AsSpan().IndexOfAny(ChineseAnchorChars) < 0
            && !line.Contains(TaskEventPrefix, StringComparison.Ordinal)
            && !line.Contains("kind: tasks-", StringComparison.OrdinalIgnoreCase))
            return default;

        var completedWithErrors = line.Contains("kind: tasks-failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("kind: tasks-error", StringComparison.OrdinalIgnoreCase);
        var runCompleted = completedWithErrors
            || line.Contains("kind: tasks-completed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("自动执行任务完成，关闭自身", StringComparison.Ordinal)
            || IsCurrentSelfStopCompletion(line);
        // MaaEnd retries a timed-out connection before deciding whether the run can start.
        var blockingFailure = line.Contains("连接失败", StringComparison.Ordinal)
            && !(line.Contains("连接失败，第 ", StringComparison.Ordinal)
                && line.AsSpan().TrimEnd().EndsWith(" 次重试...", StringComparison.Ordinal));
        string? startedWorkItemId = null, succeededWorkItemId = null, failedWorkItemId = null, failedEntry = null;
        if (line.Contains(TaskEventPrefix, StringComparison.Ordinal))
        {
            startedWorkItemId = GetTaskEventId(line, TaskEventPrefix + "Starting", out _);
            succeededWorkItemId = GetTaskEventId(line, TaskEventPrefix + "Succeeded", out _);
            failedWorkItemId = GetTaskEventId(line, TaskEventPrefix + "Failed", out failedEntry);
        }
        var internalErrorDetail = failedWorkItemId is not null && failedEntry is not null
            && taskLabels.Value.TryGetValue(failedEntry, out var label) ? label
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
        var nextEvent = line.IndexOf(TaskEventPrefix, eventStart + eventMarker.Length, StringComparison.Ordinal);
        if (details < 0 || (nextEvent >= 0 && nextEvent < details)) return null;

        var json = line.AsSpan(details + marker.Length);
        var maximumBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        byte[]? rented = null;
        Span<byte> bytes = maximumBytes <= 1024 ? stackalloc byte[1024] : (rented = ArrayPool<byte>.Shared.Rent(maximumBytes));
        try
        {
            var payload = bytes[..Encoding.UTF8.GetBytes(json, bytes)];
            var reader = new Utf8JsonReader(payload);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;

            scoped ReadOnlySpan<byte> taskId = default;
            scoped Utf8JsonReader entryValue = default;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isTaskId = reader.ValueTextEquals("task_id"u8);
                var isEntry = reader.ValueTextEquals("entry"u8);
                if (!reader.Read()) return null;
                if (isTaskId) taskId = reader.TokenType == JsonTokenType.Number ? reader.ValueSpan : default;
                if (isEntry) entryValue = reader.TokenType == JsonTokenType.String ? reader : default;
                reader.Skip();
            }

            var suffix = ((ReadOnlySpan<byte>)payload)[(int)reader.BytesConsumed..].TrimStart(" \t"u8);
            if (reader.TokenType != JsonTokenType.EndObject || suffix.IsEmpty || suffix[0] != (byte)']'
                || taskId.IsEmpty || taskId.ContainsAnyExceptInRange((byte)'0', (byte)'9')) return null;
            entry = entryValue.TokenType == JsonTokenType.String ? entryValue.GetString() : null;
            return entry == "MaaTaskerPostStop" ? null
                : string.Concat("Px", line.AsSpan(processIdStart, processIdEnd - processIdStart), ":", Encoding.ASCII.GetString(taskId));
        }
        catch (JsonException) { return null; }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
