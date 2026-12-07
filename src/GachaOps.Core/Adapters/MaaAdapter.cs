using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.Core.Adapters;

public sealed class MaaAdapter : ProcessAutomationAdapter
{
    private const string TaskErrorMarker = "任务出错";
    private const string RetryLimitMarker = "代理失败次数已达上限，任务已停止";
    private static readonly SearchValues<char> ChineseAnchorChars = SearchValues.Create("任代");

    public MaaAdapter(LogMonitor? logMonitor = null)
        : base(logMonitor)
    {
    }

    public override ToolId Id => ToolId.Maa;

    public override string DisplayName => ToolCatalog.Get(Id).DisplayName;

    protected override string GetExecutablePath(AppSettings settings) => settings.MaaPath;

    protected override LogSource GetLogSource(AppSettings settings)
    {
        var root = Path.GetDirectoryName(settings.MaaPath) ?? string.Empty;
        return new LogSource(Path.Combine(root, "debug"), "gui.log");
    }

    protected override void AddArguments(ProcessStartInfo startInfo, AppSettings settings)
    {
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(settings.MaaProfile);
    }

    protected override Func<string, LogObservation> CreateLogObserver(AppSettings settings) => ObserveLogLine;

    private static LogObservation ObserveLogLine(string line)
    {
        if (line.AsSpan().IndexOfAny(ChineseAnchorChars) < 0
            && !line.Contains("AllTasks", StringComparison.Ordinal))
            return default;

        var runCompleted = line.Contains("任务已全部完成！", StringComparison.Ordinal)
            || line.Contains("AllTasksCompleted", StringComparison.Ordinal);
        var completedWithErrors = line.Contains("AllTasksFailed", StringComparison.Ordinal)
            || line.Contains("任务队列执行失败", StringComparison.Ordinal);
        var taskError = line.IndexOf(TaskErrorMarker, StringComparison.Ordinal);
        var internalErrorDetail = taskError >= 0 ? GetInternalErrorDetail(line.AsSpan(taskError + TaskErrorMarker.Length)) : null;
        return new LogObservation(
            runCompleted || completedWithErrors,
            completedWithErrors || taskError >= 0 || line.Contains(RetryLimitMarker, StringComparison.Ordinal),
            InternalErrorDetail: internalErrorDetail);
    }

    protected override CompletionFinalizationPolicy GetCompletionFinalizationPolicy(AppSettings settings) =>
        HasExitSelfPostAction(settings)
            ? CompletionFinalizationPolicy.RequireProcessExit
            : CompletionFinalizationPolicy.CompleteOnEvidence;

    protected override void ValidateAdditional(AppSettings settings, ICollection<string> issues)
    {
        if (string.IsNullOrWhiteSpace(settings.MaaProfile))
        {
            issues.Add("尚未选择 MAA 配置。");
            return;
        }

        var discovery = ToolDiscoveryService.DiscoverMaaProfiles(settings.MaaPath, out var config);
        if (discovery is DiscoveryOutcome.Failure failure)
        {
            issues.Add(failure.Error);
            return;
        }

        if (!config!.Profiles.TryGetValue(settings.MaaProfile, out var profile))
        {
            issues.Add($"MAA 配置不存在：{settings.MaaProfile}");
            return;
        }

        if (!profile.HasGui) issues.Add("MAA 配置缺少 Gui 设置。");
        else if (!profile.RunDirectly) issues.Add("请先在 MAA 中开启“启动后直接运行”。");
    }

    private static bool HasExitSelfPostAction(AppSettings settings)
    {
        var root = Path.GetDirectoryName(settings.MaaPath);
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(settings.MaaProfile))
        {
            return false;
        }

        try
        {
            return ToolDiscoveryService.ReadMaaProfile(root, settings.MaaProfile).ExitSelf;
        }
        catch (Exception exception) when (exception is JsonException or IOException
            or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? GetInternalErrorDetail(ReadOnlySpan<char> detail)
    {
        detail = detail.TrimStart();
        if (detail.Length == 0 || detail[0] is not (':' or '：'))
        {
            return null;
        }

        detail = detail[1..].Trim();
        return detail.IsEmpty ? null : detail.ToString();
    }
}
