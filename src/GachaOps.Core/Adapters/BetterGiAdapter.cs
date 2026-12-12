using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.Core.Adapters;

public sealed class BetterGiAdapter : ProcessAutomationAdapter
{
    private const string ErrorHeaderMarker = "] [ERR] [";
    private static readonly string[] InternalErrorMarkers = ["脚本执行异常", "配置组执行失败"];
    private static readonly SearchValues<char> ChineseAnchorChars = SearchValues.Create("一执任脚配树");
    private static readonly SearchValues<string> LogEntryHeaders = SearchValues.Create(
        ["] [INF] [", "] [WRN] [", ErrorHeaderMarker, "] [DBG] [", "] [FTL] [", "] [VRB] ["],
        StringComparison.Ordinal);

    // Preserve BetterGI's support for comments and trailing commas in every profile read.
    private static readonly ConfigFileCache<ProfileConfig> ProfileConfigs = new(40, ParseProfile,
        new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip },
        canCache: profile => profile.Valid);

    private readonly record struct ProfileConfig(bool Valid, bool ExitSelf);

    private static ProfileConfig ParseProfile(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return default;
        var exitSelf = root.TryGetProperty("CompletionAction", out var action) && action.ValueKind == JsonValueKind.String
            && action.GetString()?.Trim() is "关闭软件" or "关闭游戏和软件";
        return new ProfileConfig(true, exitSelf);
    }

    public BetterGiAdapter(LogMonitor? logMonitor = null)
        : base(logMonitor)
    {
    }

    public override ToolId Id => ToolId.BetterGi;

    public override string DisplayName => ToolCatalog.Get(Id).DisplayName;

    protected override string GetExecutablePath(AppSettings settings) => settings.BetterGiPath;

    protected override LogSource GetLogSource(AppSettings settings)
    {
        var root = Path.GetDirectoryName(settings.BetterGiPath) ?? string.Empty;
        return new LogSource(Path.Combine(root, "log"), "better-genshin-impact*.log");
    }

    protected override void AddArguments(ProcessStartInfo startInfo, AppSettings settings)
    {
        if (string.Equals(settings.BetterGiMode, "ScriptGroups", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add("--startGroups");
            foreach (var group in ResolveGroups(settings))
            {
                startInfo.ArgumentList.Add(group);
            }

            return;
        }

        startInfo.ArgumentList.Add("--startOneDragon");
        startInfo.ArgumentList.Add(settings.BetterGiProfile.Trim());
    }

    protected override Func<string, LogObservation> CreateRunLogObserver(AppSettings settings, Process process) =>
        process.StartInfo.ArgumentList is ["--startGroups", ..] arguments
            ? CreateObserver(arguments.Skip(1))
            : CreateLogObserver(settings);

    protected override Func<string, LogObservation> CreateLogObserver(AppSettings settings) =>
        CreateObserver(string.Equals(settings.BetterGiMode, "ScriptGroups", StringComparison.OrdinalIgnoreCase)
            ? ResolveGroups(settings)
            : null);

    private static Func<string, LogObservation> CreateObserver(IEnumerable<string>? groups)
    {
        Dictionary<string, int>? pendingGroupCounts = null;
        if (groups is not null)
        {
            pendingGroupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                pendingGroupCounts[group] = pendingGroupCounts.TryGetValue(group, out var count)
                    ? count + 1
                    : 1;
            }
        }
        var taskRunnerErrorPending = false;
        return line =>
        {
            var hasErrorHeader = line.Contains(ErrorHeaderMarker, StringComparison.Ordinal);
            if (!taskRunnerErrorPending && !hasErrorHeader && line.AsSpan().IndexOfAny(ChineseAnchorChars) < 0)
                return default;

            var runCompleted = false;
            if (pendingGroupCounts is not null)
            {
                if (pendingGroupCounts.Count > 0
                    && GetCompletedScriptGroupName(line) is { } completedGroup
                    && pendingGroupCounts.TryGetValue(completedGroup, out var remaining))
                {
                    if (remaining <= 1)
                    {
                        pendingGroupCounts.Remove(completedGroup);
                    }
                    else
                    {
                        pendingGroupCounts[completedGroup] = remaining - 1;
                    }

                    runCompleted = pendingGroupCounts.Count == 0;
                }
            }
            else
            {
                runCompleted = line.Contains("一条龙和配置组任务结束", StringComparison.Ordinal)
                    || line.Contains("一条龙任务结束", StringComparison.Ordinal);
            }

            var terminalTaskError = false;
            if (hasErrorHeader
                && line.AsSpan().TrimEnd().EndsWith("BetterGenshinImpact.GameTask.TaskRunner", StringComparison.Ordinal))
            {
                taskRunnerErrorPending = true;
            }
            else if (taskRunnerErrorPending && !string.IsNullOrWhiteSpace(line))
            {
                taskRunnerErrorPending = false;
                if (!IsLogEntryHeader(line))
                {
                    terminalTaskError = true;
                }
            }

            return CreateObservation(line, runCompleted, terminalTaskError);
        };
    }

    private static LogObservation CreateObservation(
        string line,
        bool runCompleted,
        bool terminalTaskError = false)
    {
        var reportTerminalTaskError = terminalTaskError
            && !line.Contains("树脂耗尽，任务结束", StringComparison.Ordinal);
        var internalErrorDetail = GetInternalErrorDetail(line, out var containsInternalErrorMarker)
            ?? (reportTerminalTaskError ? GetTerminalTaskErrorDetail(line) : null);
        var internalError = reportTerminalTaskError || containsInternalErrorMarker;
        var blockingFailure = line.Contains("任务启动失败", StringComparison.Ordinal);
        return new LogObservation(
            runCompleted,
            internalError,
            blockingFailure,
            InternalErrorDetail: internalErrorDetail);
    }

    private static bool IsLogEntryHeader(string line) => line.AsSpan().ContainsAny(LogEntryHeaders);

    private static string? GetTerminalTaskErrorDetail(string line)
    {
        var detail = line.Trim();
        var reasonStart = detail.IndexOfAny([':', '：']);
        if (reasonStart >= 0)
        {
            detail = detail[..reasonStart].Trim();
        }

        const string failureMarker = "执行失败";
        if (detail.EndsWith(failureMarker, StringComparison.Ordinal))
        {
            detail = detail[..^failureMarker.Length].Trim();
        }

        return detail.Length > 0 ? detail : null;
    }

    protected override CompletionFinalizationPolicy GetCompletionFinalizationPolicy(AppSettings settings) =>
        HasSelfExitCompletionAction(settings)
            ? CompletionFinalizationPolicy.RequireProcessExit
            : CompletionFinalizationPolicy.CompleteOnEvidence;

    protected override void ValidateAdditional(AppSettings settings, ICollection<string> issues)
    {
        if (string.IsNullOrWhiteSpace(settings.BetterGiProfile))
        {
            issues.Add("尚未选择 BetterGI 配置。");
            return;
        }

        var root = Path.GetDirectoryName(settings.BetterGiPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            issues.Add("无法确定 BetterGI 安装目录，请重新选择程序文件。");
            return;
        }

        if (string.Equals(settings.BetterGiMode, "ScriptGroups", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<string> groups;
            try
            {
                groups = ResolveGroups(settings);
            }
            catch (InvalidOperationException exception)
            {
                issues.Add(exception.Message);
                return;
            }

            if (groups.Count == 0)
            {
                issues.Add("尚未选择 BetterGI 配置。");
                return;
            }

            foreach (var group in groups)
            {
                if (!IsSafeProfileName(group))
                {
                    issues.Add($"BetterGI 配置组名称无效：{group}");
                    continue;
                }

                var path = Path.Combine(root, "User", "ScriptGroup", $"{group}.json");
                ValidateProfileConfiguration(path, group, "配置组", issues);
            }

            return;
        }

        var profileName = settings.BetterGiProfile.Trim();
        if (!IsSafeProfileName(profileName))
        {
            issues.Add($"BetterGI 一条龙配置名称无效：{profileName}");
            return;
        }

        var profilePath = Path.Combine(root, "User", "OneDragon", $"{profileName}.json");
        ValidateProfileConfiguration(profilePath, profileName, "一条龙配置", issues);
    }

    private static void ValidateProfileConfiguration(string path, string name, string kind, ICollection<string> issues)
    {
        var label = $"BetterGI {kind}";
        try
        {
            if (!ProfileConfigs.Read(path).Valid)
                issues.Add($"{label}文件结构无效：{name}");
        }
        catch (FileNotFoundException) { issues.Add($"{label}不存在：{name}"); }
        catch (DirectoryNotFoundException) { issues.Add($"{label}不存在：{name}"); }
        catch (JsonException) { issues.Add($"{label}文件已损坏：{name}"); }
        catch (IOException) { issues.Add($"{label}文件无法读取：{name}"); }
        catch (UnauthorizedAccessException) { issues.Add($"{label}文件无法访问：{name}"); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            issues.Add($"{label}路径无效：{name}");
        }
    }

    private static bool IsSafeProfileName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name is not ("." or "..")
        && !name.Contains(Path.DirectorySeparatorChar)
        && !name.Contains(Path.AltDirectorySeparatorChar)
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static IReadOnlyList<string> ResolveGroups(AppSettings settings)
    {
        var name = settings.BetterGiProfile.Trim();
        var groups = name.Split([';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!name.Contains(';') || !IsSafeProfileName(name) || groups.Length == 0
            || string.IsNullOrWhiteSpace(settings.BetterGiPath))
        {
            return groups;
        }

        // A semicolon is both a valid filename character and a legacy group separator.
        var discovery = ToolDiscoveryService.DiscoverBetterGiProfiles(settings.BetterGiPath, "ScriptGroups");
        if (discovery is DiscoveryOutcome.Failure failure)
            throw new InvalidOperationException(failure.Error);

        var names = ((DiscoveryOutcome.Success)discovery).Candidates;
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) return groups;
        if (groups.All(group => names.Contains(group, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"BetterGI 无法区分配置组“{name}”和用分号分隔的多个配置组。请重命名含分号的配置组后重新选择。");

        return [name];
    }

    private static bool HasSelfExitCompletionAction(AppSettings settings)
    {
        if (!string.Equals(settings.BetterGiMode, "OneDragon", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(settings.BetterGiPath)
            || string.IsNullOrWhiteSpace(settings.BetterGiProfile))
        {
            return false;
        }

        var root = Path.GetDirectoryName(settings.BetterGiPath);
        var profileName = settings.BetterGiProfile.Trim();
        if (string.IsNullOrWhiteSpace(root) || !IsSafeProfileName(profileName))
        {
            return false;
        }

        var profilePath = Path.Combine(root, "User", "OneDragon", $"{profileName}.json");
        try
        {
            return ProfileConfigs.Read(profilePath).ExitSelf;
        }
        catch (Exception exception) when (exception is JsonException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? GetCompletedScriptGroupName(string line)
    {
        const string groupMarker = "配置组";
        const string completionMarker = "执行结束";
        var groupStart = line.IndexOf(groupMarker, StringComparison.Ordinal);
        if (groupStart < 0)
        {
            return null;
        }

        var nameStart = groupStart + groupMarker.Length;
        var completionStart = line.IndexOf(completionMarker, nameStart, StringComparison.Ordinal);
        if (completionStart < 0)
        {
            return null;
        }

        var name = line[nameStart..completionStart].Trim();
        if (name.Length >= 2 && HasMatchingQuotes(name[0], name[^1]))
        {
            name = name[1..^1].Trim();
        }

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static bool HasMatchingQuotes(char opening, char closing) => (opening, closing) is
        ('"', '"')
        or ('\'', '\'')
        or ('“', '”')
        or ('‘', '’')
        or ('「', '」')
        or ('『', '』');

    private static string? GetInternalErrorDetail(string line, out bool containsMarker)
    {
        foreach (var marker in InternalErrorMarkers)
        {
            var markerIndex = line.IndexOf(marker, StringComparison.Ordinal);
            if (markerIndex >= 0)
            {
                containsMarker = true;
                var detail = line.AsSpan(markerIndex + marker.Length).TrimStart();
                if (detail.Length == 0 || detail[0] is not (':' or '：'))
                {
                    return null;
                }

                detail = detail[1..].Trim();
                return detail.IsEmpty ? null : detail.ToString();
            }
        }

        containsMarker = false;
        return null;
    }
}
